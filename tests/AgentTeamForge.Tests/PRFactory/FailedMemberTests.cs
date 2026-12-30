using System.Net;
using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>A failed member does not decide a step: the result of the lead does, and it names the member.</summary>
public sealed class FailedMemberTests
{
    const string Folder = "ticket";
    const string Report = "# Visual QA\n\nSTATUS: PASS\n\n## Checks\n\nAll good.\n";
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static string Git(string cwd, params string[] args) => ChainHarness.Git(cwd, args);

    static PRFactoryWorkItem Item(string type = "VisualQa", bool readOnly = true, params string[] members) => new()
    {
        Id = Guid.NewGuid(),
        Type = type,
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Do the step",
        TicketArtefactFolder = Folder,
        ReadOnly = readOnly,
        TeamPlan = new PRFactoryTeamPlan
        {
            MaxConcurrentChildren = 3,
            Members =
            [
                new PRFactoryTeamMember { Name = "lead", IsLead = true },
                .. (members.Length == 0 ? ["qa"] : members).Select((name, i) =>
                    new PRFactoryTeamMember { Name = name, Role = "role-" + name, Order = i + 1 }),
            ],
        },
    };

    static string Name(JobRecord job) => job.Instruction.StartsWith("You are team member ", StringComparison.Ordinal)
        ? job.Instruction["You are team member ".Length..].Split([' ', ',', '.', ':', '(', '\n'])[0] : "lead";

    /// <summary>Runs each queued turn; a member that the action returns a reason for ends as failed.</summary>
    static List<JobRecord> Turns(ChainHarness h, Func<string, JobRecord, string?>? fails = null,
        Action<string, JobRecord>? work = null, Func<string, string>? reply = null)
    {
        var ran = new List<JobRecord>();
        while (h.Store.BeginNextAttempt() is { } claim)
        {
            var job = h.Store.GetJob(claim.Job.JobId)!;
            var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
            h.Store.RecordSession(run, "session-" + job.JobId);
            var name = Name(job);
            work?.Invoke(name, job);
            if (fails?.Invoke(name, job) is { } reason) { h.Store.EndUnsuccessfully(run, JobStatus.Failed, "launch_failed", reason, true); }
            else { h.Store.Complete(run, reply?.Invoke(name) ?? "done " + name); }
            ran.Add(job);
        }
        return ran;
    }

    static void Write(JobRecord job, string file, string text)
    {
        var path = Path.Combine(job.Cwd!, Folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    static void LeadWritesReport(string name, JobRecord job)
    {
        if (name == "lead") { Write(job, "visual-qa.md", Report); }
    }

    static string Uploaded(ChainHarness h, string file = "visual-qa.md") => JsonElement.Parse(Assert.Single(h.Server.Artefacts))
        .GetProperty("artefacts").EnumerateArray().Single(a => a.GetProperty("fileName").GetString() == file)
        .GetProperty("content").GetString()!;

    static string Stream(ChainHarness h) => string.Concat(h.Server.Lines.Where(l => l.RecordKind == "failed-members").Select(l => l.Text));

    static string Error(ChainHarness h) => JsonElement.Parse(Assert.Single(h.Server.Failures)).GetProperty("errorMessage").GetString()!;

    static void AssertCompleted(ChainHarness h)
    {
        Assert.Empty(h.Server.Failures);
        Assert.Single(h.Server.Completions);
    }

    static async Task<ChainHarness> Run(PRFactoryWorkItem item, Func<string, JobRecord, string?>? fails = null,
        Action<string, JobRecord>? work = null, Func<string, string>? reply = null)
    {
        var h = new ChainHarness(item);
        await h.TickAsync();
        Turns(h, fails, work ?? LeadWritesReport, reply);
        await h.TickAsync();
        return h;
    }

    [Fact]
    public async Task Report_of_the_lead_is_delivered_and_names_the_member_without_secrets()
    {
        var item = Item();
        using var h = await Run(item, (n, _) => n == "qa" ? $"model not supported, Authorization: Bearer abc123secret {item.LeaseToken}" : null);

        AssertCompleted(h);
        var report = Uploaded(h);
        Assert.StartsWith("# Visual QA\n\n> **Failed team members**", report, StringComparison.Ordinal);
        Assert.Contains("`qa` (role `role-qa`) failed: `launch_failed: model not supported", report, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123secret", report, StringComparison.Ordinal);
        Assert.DoesNotContain(item.LeaseToken.ToString()!, report, StringComparison.Ordinal);
        Assert.Equal(Report, FailedMembersBlock.Remove(report));
        Assert.Contains("`qa`", Stream(h), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_lead_decides_the_error_when_a_member_also_failed(bool leadFails)
    {
        // Without a failure of its own, the lead writes no document.
        using var h = await Run(Item(), (n, _) => n == "qa" ? "member broke" : leadFails ? "lead broke" : null, (_, _) => { });

        Assert.Empty(h.Server.Completions);
        Assert.Contains(leadFails ? "lead broke" : "visual-qa", Error(h), StringComparison.Ordinal);
        Assert.DoesNotContain("member broke", Error(h), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lead_with_a_blank_final_message_fails_a_step_without_a_document()
    {
        using var h = await Run(Item("Implementation"), (n, _) => n == "qa" ? "member broke" : null, (_, _) => { }, _ => " ");

        Assert.StartsWith("lead_no_result:", Error(h), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completed_team_has_no_text_about_failed_members()
    {
        using var h = await Run(Item());

        AssertCompleted(h);
        Assert.Equal(Report, Uploaded(h));
        Assert.Equal("", Stream(h));
    }

    [Fact]
    public async Task Each_failed_member_has_its_own_reason()
    {
        using var h = await Run(Item(members: ["qa", "writer"]), (n, _) => n == "lead" ? null : "reason of " + n);

        AssertCompleted(h);
        Assert.Contains("`launch_failed: reason of qa`", Uploaded(h), StringComparison.Ordinal);
        Assert.Contains("`launch_failed: reason of writer`", Uploaded(h), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_json_document_stays_unchanged_and_the_stream_names_the_member()
    {
        const string json = "{\"slices\":[]}";
        using var h = await Run(Item("Decomposition"), (n, _) => n == "qa" ? "member broke" : null,
            (n, job) => { if (n == "lead") { Write(job, "decomposition-proposal.json", json); } });

        AssertCompleted(h);
        Assert.Equal(json, Uploaded(h, "decomposition-proposal.json"));
        Assert.Contains("member broke", Stream(h), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Running_member_holds_the_step_and_a_cancelled_item_stays_cancelled()
    {
        using var h = new ChainHarness(Item(members: ["qa", "writer"]));
        await h.TickAsync();
        for (var i = 0; i < 3; i++)
        {
            var (job, run) = h.StartOne();
            if (Name(job) == "qa") { h.Store.EndUnsuccessfully(run, JobStatus.Failed, "launch_failed", "broke", true); }
            else if (Name(job) == "lead") { Write(job, "visual-qa.md", Report); h.Store.Complete(run, "done"); }
        }

        await h.TickAsync();
        Assert.Empty(h.Server.Completions);
        Assert.Empty(h.Server.Failures);

        h.Server.Status = 5;
        await h.TickAsync();
        await h.TickAsync();
        Assert.Empty(h.Server.Completions);
        Assert.Empty(h.Server.Artefacts);
        Assert.Equal("", Stream(h));
    }

    [Fact]
    public async Task Gone_member_is_resumed_once_and_then_fails_the_step()
    {
        using var h = new ChainHarness(Item()) { Reconcile = ReconcileStop.NoRecord };
        await h.TickAsync();
        for (var i = 0; i < 2; i++)
        {
            var (job, run) = h.StartOne();
            if (Name(job) == "lead") { Write(job, "visual-qa.md", Report); h.Store.Complete(run, "done"); }
            else
            {
                Assert.Contains(job.JobId, h.Store.QuarantineUncertainAttempts());
                Assert.True(h.Store.FailUnattached(job.JobId));
            }
        }
        await h.TickAsync();
        // Windows cannot prove that an agent is gone, so the resume is refused there and the step fails as before.
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(h.Server.Completions);
            Assert.StartsWith("daemon_restart_agent_gone", Error(h), StringComparison.Ordinal);
            return;
        }
        var (revived, revivedRun) = h.StartOne();
        Assert.StartsWith("prf-revive:", revived.IdempotencyKey, StringComparison.Ordinal);
        h.Store.EndUnsuccessfully(revivedRun, JobStatus.Failed, "launch_failed", "cannot resume", true);
        await h.TickAsync();

        Assert.Empty(h.Server.Completions);
        Assert.Contains("cannot resume", Error(h), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_member_with_ended_processes_continues_in_its_session()
    {
        using var agents = new WindowsAgents();
        using var h = new ChainHarness(Item());
        await h.TickAsync();
        string? member = null;
        for (var i = 0; i < 2; i++)
        {
            var (job, run) = h.StartOne();
            h.Store.RecordSession(run, "session-" + job.JobId);
            if (Name(job) == "lead") { h.Store.Complete(run, "done"); continue; }
            var (agent, _) = agents.Headless(run.Correlation);
            agent.StandardInput.Close();
            await agent.WaitForExitAsync(Ct);
            h.Store.EndUnsuccessfully(run, JobStatus.Failed, "launch_failed", "broke", true);
            member = job.JobId;
        }
        h.Server.Commands.Add(new(Guid.NewGuid(), "SendMessage", "qa", "Go on"));
        await h.TickAsync();

        var backend = new ScriptedBackend(r => [new BackendEvidence.Result(r.Correlation, "done")]);
        using var dispatcher = new DispatchJob(h.Store, new BackendCatalog().Register("codex", () => backend), new SpikeLimits(),
            DurabilityCheckpoints.None, new AdmissionGate(), h.Logs.Add);
        var claim = h.Store.BeginNextAttempt()!;
        Assert.Equal(member, claim.Job.ParentJobId);
        await dispatcher.RunAttemptAsync(claim, Ct);
        Assert.Equal("session-" + member, Assert.Single(backend.Started).ResumeSessionId);
        Assert.Null(h.Store.BeginNextAttempt());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Work_of_a_failed_member_is_kept_and_named_but_not_merged(bool twoRepositories)
    {
        using var h = new ChainHarness(Item("Implementation", false, "writer", "qa"));
        if (twoRepositories) { h.AddSecondary(Guid.NewGuid()); }
        await h.TickAsync();
        var key = $"{ChainServer.Url}|{h.Server.Item.Id:D}";
        var lead = h.Workspaces.Get(key)!;
        var repositories = twoRepositories
            ? new PRFactoryRepositorySetStore(h.Database).Get(key)!.Members.Select(e => h.Workspaces.Get(e.WorkspaceKey)!).ToArray()
            : [lead];
        Turns(h, (n, _) => n == "writer" ? "broke" : null, (n, _) =>
        {
            if (n == "lead") { return; }
            foreach (var repository in repositories)
            {
                var path = repository.Members.Single(m => m.Name == n).Path;
                ChainHarness.Commit(path, n + ".txt", "work");
                if (n == "writer") { File.WriteAllText(Path.Combine(path, "draft.txt"), "draft"); }
            }
        });

        await h.TickAsync();
        var final = Assert.Single(Turns(h));
        Assert.StartsWith("Not all team members completed. Failed: writer (role role-writer): launch_failed: broke.", final.Instruction, StringComparison.Ordinal);
        Assert.Contains("integrated into your branch: qa.", final.Instruction, StringComparison.Ordinal);
        Assert.DoesNotContain("All team members finished", final.Instruction, StringComparison.Ordinal);
        Assert.DoesNotContain("done writer", final.Instruction, StringComparison.Ordinal);
        await h.TickAsync();

        AssertCompleted(h);
        var result = Assert.Single(h.Server.Completions).GetProperty("resultMarkdown").GetString()!;
        foreach (var repository in repositories)
        {
            Assert.True(File.Exists(Path.Combine(repository.LeadPath, "qa.txt")));
            Assert.False(File.Exists(Path.Combine(repository.LeadPath, "writer.txt")));
            var checkout = repository.Members.Single(m => m.Name == "writer");
            Assert.True(File.Exists(Path.Combine(checkout.Path, "draft.txt")));
            Assert.Contains($"`{checkout.Path}`, branch `{checkout.Branch}`: 1 commit, uncommitted changes.", result, StringComparison.Ordinal);
        }
        await Prune(h);
        Assert.All(repositories, r => Assert.True(File.Exists(Path.Combine(r.Members.Single(m => m.Name == "writer").Path, "draft.txt"))));
    }

    [Fact]
    public async Task Final_turn_runs_when_all_members_failed_and_a_recovered_member_gets_the_merge_turn()
    {
        using var h = new ChainHarness(Item("Implementation", false, "writer"));
        await h.TickAsync();
        var workspace = h.Workspaces.Get($"{ChainServer.Url}|{h.Server.Item.Id:D}")!;
        var first = Turns(h, (n, _) => n == "writer" ? "broke" : null);
        await h.TickAsync();
        var final = Assert.Single(Turns(h));
        Assert.Contains("No commits of team members were integrated", final.Instruction, StringComparison.Ordinal);

        // A later turn of the failed member completes and commits. It resumes a completed session here, because not every
        // platform can prove that a failed session is idle.
        var lead = first.Single(j => Name(j) == "lead");
        var next = h.FollowUp.Execute(new FollowUpRequest(lead.JobId, "Try again", "again"));
        Assert.True(next.Error is null, next.Error);
        h.Teams.RecordMember(ChainServer.Url, h.Server.Item.Id, "writer", 1, next.Job!.JobId);
        Turns(h, work: (_, _) => ChainHarness.Commit(workspace.Members[0].Path, "late.txt", "late"));
        await h.TickAsync();

        var merge = Assert.Single(Turns(h, work: (_, _) =>
            Git(workspace.LeadPath, "merge", Git(workspace.Members[0].Path, "rev-parse", "HEAD"))));
        Assert.Contains("git merge", merge.Instruction, StringComparison.Ordinal);
        await h.TickAsync();
        AssertCompleted(h);
    }

    [Fact]
    public async Task Refused_line_does_not_fail_the_step_and_a_network_error_keeps_the_batch_id()
    {
        using var h = new ChainHarness(Item());
        await h.TickAsync();
        Turns(h, (n, _) => n == "qa" ? "broke" : null, LeadWritesReport);
        var batches = new List<string>();
        var offline = true;
        h.Server.Intercept = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/agent-stream", StringComparison.Ordinal)) { return null; }
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            var id = JsonElement.Parse(body).GetProperty("batchId").GetString()!;
            if (!id.StartsWith("failed-members:", StringComparison.Ordinal)) { return null; }
            batches.Add(id);
            return new HttpResponseMessage(offline ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadRequest);
        };

        try { await h.TickAsync(); }
        catch (HttpRequestException) { }
        Assert.Empty(h.Server.Completions);
        offline = false;
        PRFactoryWorkItems.ForgetTransportFailures(ChainServer.Url, h.Server.Item.Id);
        await h.TickAsync();

        AssertCompleted(h);
        Assert.Single(batches.Distinct());
        Assert.True(batches.Count >= 2);
    }

    sealed class Later : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(2);
    }

    static async Task<List<WorktreeCleanupResult>> Prune(ChainHarness h)
    {
        var results = new List<WorktreeCleanupResult>();
        await new PhaseWorkspacePrune(h.Cleanup(new Later())).RunAsync(false, results.Add, Ct);
        return results;
    }

    [Fact]
    public async Task Uploaded_report_with_a_block_does_not_keep_the_workspace()
    {
        using var h = await Run(Item(), (n, _) => n == "qa" ? "broke" : null);
        AssertCompleted(h);
        var lead = h.Workspaces.Get($"{ChainServer.Url}|{h.Server.Item.Id:D}")!.LeadPath;

        var results = await Prune(h);

        Assert.True(!Directory.Exists(lead), string.Join(" | ", results));
    }

    [Theory]
    [InlineData("CustomStep")]
    [InlineData("Discovery")]
    public async Task An_html_document_stays_unchanged_and_the_stream_names_the_member(string type)
    {
        const string html = "<!doctype html>\n<html><body>x</body></html>";
        var item = Item(type);
        var mockup = type == "Discovery";
        if (mockup) { item.ContextJson = """{"phase":"epic-mockup"}"""; }
        else { item.ExpectedOutput = "out.html"; }

        using var h = await Run(item, (n, _) => n == "qa" ? "member broke" : null,
            (n, job) => { if (n == "lead" && !mockup) { Write(job, "out.html", html); } },
            _ => mockup ? "```html\n" + html + "\n```" : "done");

        AssertCompleted(h);
        var result = Assert.Single(h.Server.Completions).GetProperty("resultMarkdown").GetString()!;
        Assert.Equal(html, result.Trim());
        Assert.Contains("member broke", Stream(h), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publish_retry_keeps_the_text_about_the_failed_member()
    {
        using var h = new ChainHarness(Item("Implementation", false));
        var hook = Path.Combine(h.Remote, "hooks", "pre-receive");
        FakeExecutable.Write(hook, "#!/bin/sh\nexit 1\n");
        await h.TickAsync();
        var lead = h.Workspaces.Get($"{ChainServer.Url}|{h.Server.Item.Id:D}")!.LeadPath;
        var source = h.Server.Item.LeaseToken!.Value;
        Turns(h, (n, _) => n == "qa" ? $"broke\n{source:D}\n{source:N}" : null, (n, _) =>
        {
            if (n == "lead") { ChainHarness.Commit(lead, "feature.txt", "work"); }
        });
        await h.TickAsync();
        await h.TickAsync();
        Turns(h);
        await h.TickAsync();
        Assert.Single(h.Server.Failures);

        File.Delete(hook);
        var item = h.Server.Item;
        (item.Id, item.LeaseToken, item.PublishFromWorkItemId) = (Guid.NewGuid(), Guid.NewGuid(), item.Id);
        h.Server.Requeue();
        h.Server.Lines.Clear();
        // A restarted daemon: its client never saw the lease of the source item.
        await h.Adapter(client: h.Server.Client()).TickAsync(h.MachineId, Ct);

        var result = Assert.Single(h.Server.Completions).GetProperty("resultMarkdown").GetString()!;
        Assert.Equal(2, result.Split(FailedMembersBlock.Header).Length);
        foreach (var text in new[] { result, Stream(h) })
        {
            Assert.Contains("broke", text, StringComparison.Ordinal);
            Assert.Contains("`qa`", text, StringComparison.Ordinal);
            Assert.DoesNotContain(source.ToString("D"), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(source.ToString("N"), text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("# T\n\n## S\n\nx\n", "# T\n\n> B\n\n## S\n\nx\n")]
    [InlineData("intro\n\n## S\n", "intro\n\n> B\n\n## S\n")]
    [InlineData("one\n\ntwo\n", "one\n\n> B\n\ntwo\n")]
    [InlineData("---\na: 1\n---\n# T\ntext\n", "---\na: 1\n---\n# T\n> B\n\ntext\n")]
    [InlineData("<!-- m -->\n# Q\n\n## Q1\n", "<!-- m -->\n# Q\n\n> B\n\n## Q1\n")]
    [InlineData("intro\n\n```\n## no\n```\n\n## S\n", "intro\n\n```\n## no\n```\n\n> B\n\n## S\n")]
    [InlineData("## Q1\n\ntext\n", "## Q1\n\ntext\n")]
    [InlineData("only\n", "only\n")]
    public void Block_position_keeps_the_text(string document, string expected) =>
        Assert.Equal(expected, FailedMembersBlock.Insert(document, "> B"));

    [Fact]
    public void Block_can_be_removed_and_is_not_appended_to_json()
    {
        var block = FailedMembersBlock.Header + "\n>\n> - `qa` failed: `x`";
        const string document = "# T\r\n\r\n## S\r\nx";
        var inserted = FailedMembersBlock.Insert(document, block);
        Assert.NotEqual(document, inserted);
        Assert.Equal(document, FailedMembersBlock.Remove(inserted));
        Assert.Equal("{\"a\":1}", FailedMembersBlock.Append("{\"a\":1}", block));
        Assert.Equal("```json\n[1]\n```", FailedMembersBlock.Append("```json\n[1]\n```", block));
        Assert.Equal("Done\n\n" + block, FailedMembersBlock.Append("Done", block));
    }
}
