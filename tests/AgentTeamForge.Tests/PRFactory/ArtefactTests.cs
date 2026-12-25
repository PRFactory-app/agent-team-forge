using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class ArtefactTests
{
    // Wire names/types from WorkerWorkItemDto and WorkItemService's claim response, PRFactory PR #254.
    // Built-ins intentionally have null expectedOutput; repositories/default base are context fields.
    const string Id = "11111111-1111-1111-1111-111111111111";
    const string Repo = "22222222-2222-2222-2222-222222222222";
    static string Claim(string type, string? expected = null, string context = "{}") => $$"""
        {"id":"{{Id}}","ticketId":"33333333-3333-3333-3333-333333333333","ticketKey":"PRF-42",
        "ticketSource":"Manual","repositoryId":"{{Repo}}","type":"{{char.ToLowerInvariant(type[0]) + type[1..]}}","agentType":"Codex",
        "status":"Claimed","prompt":"Write the phase deliverable in docs/tickets/PRF-42",
        "ticketArtefactFolder":"docs/tickets/PRF-42","expectedOutput":{{JsonSerializer.Serialize(expected, PRFactoryWorkItemJson.Default.String)}},
        "stepKey":null,"readOnly":true,"startFromBranch":"handover/PRF-42","publishBranch":"ticket/PRF-42",
        "expiresAt":"2026-10-01T12:00:00Z","leaseToken":"44444444-4444-4444-4444-444444444444",
        "contextJson":{{JsonSerializer.Serialize(context, PRFactoryWorkItemJson.Default.String)}},"repositoryResults":[{"repositoryId":"{{Repo}}",
        "baseCommitSha":"abc","baseBranchName":"main","pushState":"NotAttempted"}],"teamPlan":null}
        """;

    [Theory]
    [InlineData("TicketRefinement", "qa.md", "qa-po")]
    [InlineData("ClarifyingQuestions", "questions.html", "qa-dev")]
    [InlineData("Planning", "plan.md", "plan")]
    [InlineData("PlanReview", "plan-review-2.md", "plan-review")]
    [InlineData("TestPlan", "testplan.md", "testplan")]
    [InlineData("CodeReview", "code-review-1.html", "code-review")]
    [InlineData("VisualQa", "visual-qa.md", "visual-qa")]
    [InlineData("Decomposition", "decomposition-proposal.json", "decomposition-proposal")]
    [InlineData("Discovery", "idea.md", "idea")]
    [InlineData("CustomStep", "plan.md", "custom-step")]
    [InlineData("Implementation", null, null)]
    [InlineData("HostingNeedsDerivation", null, null)]
    [InlineData("HostingResearch", null, null)]
    public async Task Real_phase_claim_uploads_expected_files_and_kinds(string type, string? file, string? kind)
    {
        using var run = new Run(Claim(type, type == "CustomStep" ? file : null));
        if (file is not null) { run.Write(file, file.EndsWith(".json", StringComparison.Ordinal) ? "{\"slices\":[]}" : "Phase output"); }
        if (file is not null) { run.Write("notes.html", "Supplemental"); }
        run.Write("scratch.json", "{}");
        await run.Tick();
        Assert.Equal(1, run.Completed);
        Assert.Equal(type == "CustomStep" ? "Phase output" : type is "Implementation" or "HostingNeedsDerivation" or "HostingResearch" ? "Done" : null, run.ResultMarkdown);
        Assert.Empty(run.Failures);
        using var upload = JsonDocument.Parse(Assert.Single(run.Payloads));
        var artefacts = upload.RootElement.GetProperty("artefacts").EnumerateArray().ToArray();
        if (file is not null)
        {
            Assert.Contains(artefacts, a => a.GetProperty("fileName").GetString() == file && a.GetProperty("kind").GetString() == kind);
            Assert.Equal(type != "CustomStep", artefacts.Any(a => a.GetProperty("fileName").GetString() == "notes.html"));
        }
        Assert.Equal(type == "Decomposition", artefacts.Any(a => a.GetProperty("fileName").GetString() == "scratch.json"));
        if (type == "Planning")
        {
            var basis = Assert.Single(artefacts, a => a.GetProperty("kind").GetString() == "plan-basis");
            using var manifest = JsonDocument.Parse(basis.GetProperty("content").GetString()!);
            var repository = Assert.Single(manifest.RootElement.GetProperty("repositories").EnumerateArray());
            Assert.Equal(Repo, repository.GetProperty("repositoryId").GetString());
            Assert.Equal("main", repository.GetProperty("branch").GetString());
            Assert.Equal(40, repository.GetProperty("headSha").GetString()!.Length);
            Assert.Contains(repository.GetProperty("paths").EnumerateArray(), p => p.GetString() == "source.txt");
        }
        var saved = JsonSerializer.Deserialize(run.Teams.Get("https://example.test", Guid.Parse(Id))!.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)!;
        Assert.Equal(type, saved.Type);
        Assert.Equal("handover/PRF-42", saved.StartFromBranch);
        Assert.Equal("ticket/PRF-42", saved.PublishBranch);
        Assert.NotNull(saved.ExpiresAt);
        Assert.Equal("main", saved.RepositoryResults!.Value[0].GetProperty("baseBranchName").GetString());
    }

    [Theory]
    [InlineData("ClarifyingQuestions", "{}")]
    [InlineData("Planning", "{}")]
    [InlineData("Decomposition", "{}")]
    [InlineData("CustomStep", "{}")]
    [InlineData("TicketRefinement", "{\"step\":\"classify\"}")]
    [InlineData("Discovery", "{\"step\":\"Research\"}")]
    public async Task Missing_phase_output_fails_without_an_upload(string type, string context)
    {
        using var run = new Run(Claim(type, type == "CustomStep" ? "expected.md" : null, context)) { ResultText = type == "Discovery" ? "" : "Done" };
        run.Write("idea.md", "Old intake output");
        await run.Tick();
        Assert.Empty(run.Payloads);
        Assert.Equal(0, run.Completed);
        Assert.Contains("requires", Assert.Single(run.Failures));
        await run.Tick();
        Assert.Single(run.Failures);
    }

    [Fact]
    public async Task Failed_job_reports_failure_without_uploading()
    {
        using var run = new Run(Claim("Planning")) { Status = JobStatus.Failed };
        await run.Tick();
        Assert.Empty(run.Payloads);
        Assert.Single(run.Failures);
    }

    [Fact]
    public async Task Missing_output_failure_survives_a_lost_failure_response_and_late_file()
    {
        using var run = new Run(Claim("Planning")) { LoseFailureResponse = true };
        await run.Tick();
        Assert.Single(run.Failures);
        run.Write("plan.md", "Arrived after failure was frozen");
        run.LoseFailureResponse = false;
        await run.Tick();
        Assert.Equal(2, run.Failures.Count);
        Assert.Equal(run.Failures[0], run.Failures[1]);
        Assert.Empty(run.Payloads);
        Assert.Equal(0, run.Completed);
    }

    [Theory]
    [InlineData(0)] // Server committed the upload, then its response was lost.
    [InlineData(429)]
    [InlineData(503)]
    public async Task Restart_retries_frozen_bytes_even_after_files_change(int response)
    {
        using var run = new Run(Claim("Planning")) { UploadResponse = response };
        run.Write("plan.md", "Original");
        await run.Tick();
        Assert.Single(run.Payloads);
        Assert.Equal(0, run.Completed);
        run.Write("plan.md", "Changed after server committed");
        run.Write("new.md", "New");
        run.UploadResponse = 200;
        await run.Tick(); // New adapter and new SQLite store each time.
        Assert.Equal(2, run.Payloads.Count);
        Assert.Equal(run.Payloads[0], run.Payloads[1]);
        Assert.Equal(1, run.Completed);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(413)]
    [InlineData(422)]
    public async Task Terminal_upload_rejection_reports_fail(int status)
    {
        using var run = new Run(Claim("ClarifyingQuestions")) { UploadResponse = status };
        run.Write("qa.md", "Question");
        await run.Tick();
        Assert.Contains($"HTTP {status}", Assert.Single(run.Failures));
        await run.Tick();
        Assert.Single(run.Payloads);
    }

    [Fact]
    public async Task Oversized_artefacts_fail_before_freezing_or_upload()
    {
        using var run = new Run(Claim("Planning"));
        run.Write("plan.md", "Plan");
        run.Write("mockup.html", "");
        using (var big = File.OpenWrite(Path.Combine(run.RepoPath, "docs/tickets/PRF-42/mockup.html")))
        { big.SetLength(PRFactoryArtefacts.MaxUploadBytes); }
        await run.Tick();
        Assert.Empty(run.Payloads);
        Assert.Contains("exceed", Assert.Single(run.Failures));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("/tmp")]
    [InlineData("linked/nested")]
    [InlineData("docs/tickets/PRF-42")]
    public async Task Traversal_and_intermediate_or_file_symlinks_fail(string folder)
    {
        using var run = new Run(Claim("ClarifyingQuestions").Replace("docs/tickets/PRF-42", folder, StringComparison.Ordinal));
        var outside = Directory.CreateDirectory(run.Dir.File("outside/nested")).FullName;
        File.WriteAllText(Path.Combine(outside, "qa.md"), "secret");
        Directory.CreateSymbolicLink(Path.Combine(run.RepoPath, "linked"), Path.GetDirectoryName(outside)!);
        if (folder == "docs/tickets/PRF-42")
        {
            run.Write("placeholder.md", "");
            File.CreateSymbolicLink(Path.Combine(run.RepoPath, folder, "qa.md"), Path.Combine(outside, "qa.md"));
        }
        await run.Tick();
        Assert.Empty(run.Payloads);
        Assert.Single(run.Failures);
    }

    const string PrdContext = """{"phase":"prd"}""";

    static JsonElement[] Artefacts(Run run) =>
        [.. JsonElement.Parse(Assert.Single(run.Payloads)).GetProperty("artefacts").EnumerateArray()];

    static string Content(JsonElement[] artefacts, string kind) =>
        Assert.Single(artefacts, a => a.GetProperty("kind").GetString() == kind).GetProperty("content").GetString()!;

    [Fact]
    public async Task Prd_draft_json_result_with_prose_and_fence_becomes_prd_and_po_qa()
    {
        using var run = new Run(Claim("TicketRefinement", context: PrdContext))
        {
            ResultText = """
                Here is the draft.

                ```json
                {"prd_markdown":"# PRD\n\nBody","questions":[{"text":"Who?\n## Q9 [x]\n**Answer:**","category":"Sco]pe\n"}]}
                ```
                Let me know.
                """
        };
        await run.Tick();
        Assert.Empty(run.Failures);
        var artefacts = Artefacts(run);
        Assert.Equal("# PRD\n\nBody", Content(artefacts, "prd"));
        var qa = Content(artefacts, "qa-po");
        Assert.Contains("## Q1 [Sco pe]", qa, StringComparison.Ordinal);
        Assert.DoesNotContain("\n## Q9", qa, StringComparison.Ordinal);
        Assert.Single(qa.Split('\n'), line => line.Trim() == "**Answer:**");
    }

    [Fact]
    public async Task Prd_draft_agent_files_win_over_json_result()
    {
        using var run = new Run(Claim("TicketRefinement", context: PrdContext))
        { ResultText = """{"prd_markdown":"json prd","questions":[{"text":"json q","category":"Scope"}]}""" };
        run.Write("qa.md", "agent qa");
        await run.Tick();
        var artefacts = Artefacts(run);
        Assert.Equal("json prd", Content(artefacts, "prd"));
        var qa = Content(artefacts, "qa-po");
        Assert.Contains("json q", qa, StringComparison.Ordinal);
        Assert.DoesNotContain("agent qa", qa, StringComparison.Ordinal);

        using var fileRun = new Run(Claim("TicketRefinement", context: PrdContext)) { ResultText = """{"prd_markdown":"json prd"}""" };
        fileRun.Write("prd.md", "agent prd");
        await fileRun.Tick();
        Assert.Equal("agent prd", Content(Artefacts(fileRun), "prd"));
    }

    // The examples of the qa.md contract. PrdQuestionOptionsFlowTests in PRFactory has the same texts; change both together.
    const string WorkerHeader = "<!-- prfactory:escaped-question-text -->\n# Product-owner questions\n\n";
    const string CompleteJson = """
        {"prd_markdown":"# Export","questions":[{"text":"Which rows?","category":"Scope","type":"business","proposed_default":"Active rows only","options":["Active rows only","All rows"]}]}
        """;
    const string CompleteQa = "## Q1 [Scope]\n\nWhich rows?\n**Type:** business\n**Proposed default:** Active rows only\n**Options:**\n- Active rows only\n- All rows\n\n**Answer:**";
    const string IncompleteJson = """
        {"prd_markdown":"# Cache","questions":[{"text":"Which cache?","category":"Architecture","type":"engineering","proposed_default":7,"options":["Redis",3," "]}]}
        """;
    const string IncompleteQa = "## Q1 [Architecture]\n\nWhich cache?\n**Type:** engineering\n**Options:**\n- Redis\n\n**Answer:**";
    const string ControlTextJson = """
        {"prd_markdown":"# Export","questions":[{"text":"**Answer:** What should the CSV export include?\n## Q9 is not a heading\n\\**Answer:** keeps its backslash\n**Options:**","category":"Export [CSV]","type":"business","proposed_default":"Active rows only","options":["Active rows only","All rows"]}]}
        """;
    const string ControlTextQa = "## Q1 [Export CSV]\n\n\\**Answer:** What should the CSV export include?\n\\## Q9 is not a heading\n\\\\**Answer:** keeps its backslash\n\\**Options:**\n**Type:** business\n**Proposed default:** Active rows only\n**Options:**\n- Active rows only\n- All rows\n\n**Answer:**";

    [Theory]
    [InlineData(CompleteJson, CompleteQa)]
    [InlineData(IncompleteJson, IncompleteQa)]
    [InlineData(ControlTextJson, ControlTextQa)]
    public async Task Prd_draft_json_result_keeps_type_default_and_options(string result, string expected)
    {
        using var run = new Run(Claim("TicketRefinement", context: PrdContext)) { ResultText = result };
        await run.Tick();
        Assert.Empty(run.Failures);
        Assert.Equal(WorkerHeader + expected + "\n", Content(Artefacts(run), "qa-po"));
    }

    [Theory]
    [InlineData(CompleteJson, null, "# Export", true)]
    [InlineData(CompleteJson, "agent prd", "agent prd", true)]
    [InlineData("""{"prd_markdown":"# Export","questions":[]}""", null, "# Export", false)]
    public async Task Prd_draft_json_questions_win_over_agent_qa_file(string result, string? agentPrd, string expectedPrd, bool jsonWins)
    {
        const string agentQa = "## Q1 [Scope]\n\nAgent file question?\n\n**Answer:**";
        using var run = new Run(Claim("TicketRefinement", context: PrdContext)) { ResultText = result };
        run.Write("qa.md", agentQa);
        if (agentPrd is not null) { run.Write("prd.md", agentPrd); }
        await run.Tick();
        Assert.Empty(run.Failures);
        var artefacts = Artefacts(run);
        Assert.Equal(jsonWins ? WorkerHeader + CompleteQa + "\n" : agentQa, Content(artefacts, "qa-po"));
        Assert.Equal(expectedPrd, Content(artefacts, "prd"));
    }

    [Theory]
    [InlineData("""{"prd_markdown": "unterminated""")]
    [InlineData("""{"prd_markdown":"ok","questions":[{"text":"no category"}]}""")]
    [InlineData("I could not draft the PRD.")]
    public async Task Prd_draft_unusable_result_fails_with_reason_without_upload(string result)
    {
        using var run = new Run(Claim("TicketRefinement", context: PrdContext)) { ResultText = result };
        await run.Tick();
        Assert.Empty(run.Payloads);
        Assert.Contains("agent result:", Assert.Single(run.Failures), StringComparison.Ordinal);
    }

    const string MockupHtml = "<!-- PRF-42, kit v1 -->\n<!DOCTYPE html>\n<html><body><section data-region=\"main\">Portal</section></body></html>\n";
    const string MockupReply = "```html\n" + MockupHtml + "```\n\n## Regions\n| main | Portal | AC-1 |\n";

    // PRFactory: DiscoveryStepCatalog.Get (kind and file per step). WorkItemService.ExpectedArtefactKinds requires that kind,
    // and WorkflowLiveLifecycle opens the review only for that kind under that exact file name.
    [Theory]
    [InlineData("Intake", "idea.md", "idea", "{ \"problem\": \"p\" }\n", "{ \"problem\": \"p\" }\n")]
    [InlineData("Research", "research.md", "research", "# Research\n", "# Research\n")]
    [InlineData("BusinessCase", "business-case.md", "business-case", "# Case\n", "# Case\n")]
    [InlineData("RequirementDefinition", "ticket.md", "ticket", "# Requirements\n", "# Requirements\n")]
    [InlineData("Mockup", "mockup.html", "discovery-mockup", MockupReply, MockupHtml)]
    [InlineData("TechnicalRefinement", "tech-refinement.md", "tech-refinement", "# Technical\n", "# Technical\n")]
    public async Task Discovery_reply_becomes_the_file_of_the_step_unless_the_agent_wrote_it(
        string step, string file, string kind, string reply, string content)
    {
        var claim = Claim("Discovery", context: $$"""{"phase":"discovery","step":"{{step}}"}""");
        using var run = new Run(claim) { ResultText = reply };
        run.Write("plan.md", "Leftover of another step");
        await run.Tick();
        Assert.Empty(run.Failures);
        Assert.Equal(1, run.Completed);
        var made = Assert.Single(Artefacts(run), a => a.GetProperty("kind").GetString() == kind);
        Assert.Equal((file, content), (made.GetProperty("fileName").GetString(), made.GetProperty("content").GetString()));

        using var fileRun = new Run(claim) { ResultText = reply };
        fileRun.Write(file, "Agent file");
        await fileRun.Tick();
        Assert.Equal("Agent file", Content(Artefacts(fileRun), kind));

        using var empty = new Run(claim) { ResultText = " \n" };
        await empty.Tick();
        Assert.Empty(empty.Payloads);
        Assert.Contains($"Discovery requires {kind} output in docs/tickets/PRF-42; found: . Lead job", Assert.Single(empty.Failures), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("discovery")]
    [InlineData("epic-mockup")]
    public async Task Mockup_reply_without_html_fails_and_says_so_despite_an_old_idea(string phase)
    {
        using var run = new Run(Claim("Discovery", context: $$"""{"phase":"{{phase}}","step":"Mockup"}""")) { ResultText = "I drew the mockup." };
        run.Write("idea.md", "Old intake output");
        await run.Tick();
        Assert.Empty(run.Payloads);
        Assert.Equal(0, run.Completed);
        Assert.Contains("no HTML", Assert.Single(run.Failures), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Epic_mockup_html_goes_inline_in_the_completion_with_an_empty_upload()
    {
        using var run = new Run(Claim("Discovery", context: """{"phase":"epic-mockup","step":"Mockup","round":1}""")) { ResultText = MockupReply };
        run.Write("idea.md", "Old intake output");
        await run.Tick();
        Assert.Empty(run.Failures);
        Assert.Empty(Artefacts(run));
        Assert.Equal(MockupHtml, run.ResultMarkdown);
    }

    sealed class Run : IDisposable
    {
        public TempStateDir Dir { get; } = new();
        public string RepoPath { get; }
        public PRFactoryTeamStore Teams => new(JobDatabase.Open(Dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        readonly string claim;
        public List<string> Payloads { get; } = [];
        public List<string> Failures { get; } = [];
        public int Completed { get; private set; }
        public string? ResultMarkdown { get; private set; }
        public int UploadResponse { get; set; } = 200;
        public bool LoseFailureResponse { get; set; }
        public string Status { get; set; } = JobStatus.Completed;
        public string ResultText { get; set; } = "Done";
        public Run(string claim)
        {
            this.claim = claim;
            JobDatabase.Create(Dir.File("jobs.db"), TimeSpan.FromSeconds(2));
            RepoPath = Directory.CreateDirectory(Dir.File("lead-worktree")).FullName;
            Git("init", "-b", "main");
            File.WriteAllText(Path.Combine(RepoPath, "source.txt"), "tracked source");
            Git("add", "source.txt");
            Git("-c", "user.name=ATF Test", "-c", "user.email=test@example.test", "commit", "-m", "initial");
        }
        void Git(params string[] args)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = RepoPath, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) { info.ArgumentList.Add(arg); }
            using var process = Process.Start(info)!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        public void Write(string file, string content)
        {
            var folder = Directory.CreateDirectory(Path.Combine(RepoPath, "docs/tickets/PRF-42")).FullName;
            File.WriteAllText(Path.Combine(folder, file), content);
        }
        public async Task Tick()
        {
            using var http = PRFactoryClient.CreateHttpClient("https://example.test", "token", new Handler(Reply));
            var job = new JobRecord("lead-job", "prfactory", "connector", "lead", "key", "prompt", "", Status,
                null, null, 0, "codex", null, null, null) with
            { Cwd = Dir.Path, WorktreePath = RepoPath, ResultText = ResultText };
            var adapter = new PRFactoryWorkItems("https://example.test", [new(Guid.Parse(Repo), Dir.Path)], Teams,
                new PRFactoryClient(http), _ => JobResult.Ok(new JobView("lead-job", Status, null, null, 0), "accepted"), _ => job, () => { });
            await adapter.TickAsync(null, CancellationToken.None);
        }
        HttpResponseMessage Reply(HttpRequestMessage request)
        {
            if (ManagedWire.Reply(request) is { } managed) { return managed; }
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/poll", StringComparison.Ordinal)) { return Json("{\"workItems\":[" + claim + "]}"); }
            if (path.Contains("/claim/", StringComparison.Ordinal)) { return Json("{\"workItem\":" + claim + "}"); }
            if (path.Contains("/artefacts/", StringComparison.Ordinal))
            {
                Payloads.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                if (UploadResponse == 0) { throw new HttpRequestException("Response lost"); }
                return Json("{\"accepted\":true}", UploadResponse);
            }
            if (path.Contains("/complete/", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                ResultMarkdown = body.RootElement.GetProperty("resultMarkdown").GetString();
                Completed++;
                return Json("{\"accepted\":true}");
            }
            if (path.Contains("/fail/", StringComparison.Ordinal))
            {
                Failures.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                if (LoseFailureResponse) { throw new HttpRequestException("Failure response lost"); }
                return Json("{\"acknowledged\":true}");
            }
            throw new InvalidOperationException(path);
        }
        static HttpResponseMessage Json(string content, int status = 200) => new((HttpStatusCode)status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        public void Dispose() => Dir.Dispose();
    }
    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(reply(request));
    }
}
