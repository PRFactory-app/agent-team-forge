using System.Net;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Features.Sessions;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;
using static AgentTeamForge.Tests.PRFactory.ChainHarness;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>The approved mockup is downloaded before the lead starts, against a test server that follows the worker contract.</summary>
public sealed class ApprovedMockupTests
{
    const string Line = "PRFACTORY_MOCKUP_PATH=";
    const string Marker = "MOCKUP-MARKER-7f3a";
    const string Notice = "The agent started without the approved mockup: ";

    // Non-ASCII, and no final newline: the tests compare bytes.
    static readonly byte[] Html = Encoding.UTF8.GetBytes($"<!doctype html><div data-region=\"å\">{Marker}</div>");

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static PRFactoryWorkItem Item(bool team = true) => new()
    {
        Id = Guid.NewGuid(),
        TicketKey = "PRF-42",
        Type = "Implementation",
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Work",
        TicketArtefactFolder = "docs/tickets/PRF-42",
        TeamPlan = team ? new PRFactoryTeamPlan
        {
            RecipeName = "pair",
            MaxConcurrentChildren = 1,
            Members =
            [
                new PRFactoryTeamMember { Name = "lead", IsLead = true },
                new PRFactoryTeamMember { Name = "writer", Role = "Write", Order = 1 }
            ]
        } : null
    };

    static Func<Guid, CancellationToken, Task<HttpResponseMessage>> Serves(byte[] body, string type = "text/html; charset=utf-8") =>
        (_, _) => Task.FromResult(ChainServer.Html(body, type));

    static Func<Guid, CancellationToken, Task<HttpResponseMessage>> Answers(HttpStatusCode status) =>
        (_, _) => Task.FromResult(status == HttpStatusCode.NotFound ? ChainServer.NotAvailable() : new HttpResponseMessage(status));

    static ChainHarness Harness(PRFactoryWorkItem? item = null, int? version = 3)
    {
        var h = new ChainHarness(item ?? Item());
        h.Server.ClaimMockupVersion = version;
        h.Server.Mockup = Serves(Html);
        return h;
    }

    static string Root(ChainHarness h, Guid? id = null) => h.Workspaces.Get($"{ChainServer.Url}|{id ?? h.Server.Item.Id:D}")!.Root;

    static string Mockup(ChainHarness h, Guid? id = null) => Path.Combine(Root(h, id), "approved-mockup.html");

    static JobRecord? Job(ChainHarness h, string member = "lead", Guid? id = null) =>
        h.Teams.MemberJob(ChainServer.Url, id ?? h.Server.Item.Id, member, 0) is { } job ? h.Store.GetJob(job) : null;

    static string? PathIn(string instruction) =>
        instruction.Split('\n').SingleOrDefault(l => l.StartsWith(Line, StringComparison.Ordinal))?[Line.Length..];

    static bool HasTmp(ChainHarness h) => Directory.EnumerateFiles(h.WorkspaceRoot, "*.tmp", SearchOption.AllDirectories).Any();

    static List<string> NoticeLines(ChainHarness h) =>
        [.. h.Server.Lines.Where(l => l.RecordKind == "approved-mockup").Select(l => l.Text)];

    static async Task Tick(ChainHarness h, int times = 1, Func<PRFactoryWorkItems>? adapter = null)
    {
        for (var i = 0; i < times; i++) { await (adapter?.Invoke() ?? h.Adapter()).TickAsync(h.MachineId, Ct); }
    }

    static void Restart(ChainHarness h) => PRFactoryWorkItems.ForgetTransportFailures(ChainServer.Url, h.Server.Item.Id);

    // T01
    [Fact]
    public async Task Lead_and_member_read_the_served_html_on_a_new_machine()
    {
        using var h = Harness();
        await h.TickThroughDownloadAsync();
        var read = new List<byte[]>();

        h.RunQueued(job =>
        {
            var path = PathIn(job.Instruction);
            Assert.True(path is not null, "no mockup line in the instruction");
            read.Add(File.ReadAllBytes(path));
            Assert.Single(h.Server.MockupRequests);
        });

        Assert.Equal(2, read.Count);
        Assert.All(read, bytes => Assert.Equal(Html, bytes));
        Assert.Single(h.Server.MockupRequests);
    }

    // T02
    [Fact]
    public async Task The_complete_file_is_in_the_workspace_root_before_the_lead_is_submitted()
    {
        using var h = Harness();
        var rest = new TaskCompletionSource();
        h.Server.Mockup = (_, _) =>
        {
            var content = new HeldContent(Html, rest.Task);
            content.Headers.TryAddWithoutValidation("Content-Type", "text/html; charset=utf-8");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        };
        var seen = new List<(byte[]? File, bool Tmp)>();
        Func<PRFactoryWorkItems> adapter = () => h.Adapter(submit: request =>
        {
            var path = Mockup(h);
            seen.Add((File.Exists(path) ? File.ReadAllBytes(path) : null, HasTmp(h)));
            return h.Accept.Execute(request);
        });

        await Tick(h, 2, adapter);
        Assert.Empty(seen);
        rest.SetResult();
        await h.DownloadsAsync();
        await Tick(h, 1, adapter);

        var first = seen[0];
        Assert.Equal(Html, first.File);
        Assert.False(first.Tmp);
        Assert.Equal(Root(h), Path.GetDirectoryName(Mockup(h)));
        var workspace = h.Workspaces.Get($"{ChainServer.Url}|{h.Server.Item.Id:D}")!;
        Assert.DoesNotContain(workspace.Members.Select(m => m.Path).Append(workspace.LeadPath),
            checkout => Mockup(h).StartsWith(checkout + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    // T03
    [Theory]
    [InlineData("single")]
    [InlineData("multi")]
    [InlineData("repoLess")]
    public async Task Lead_and_members_get_the_line_after_the_primary_path(string kind)
    {
        var item = Item();
        if (kind == "repoLess") { item.RepositoryId = null; }
        using var h = Harness(item);
        h.AllowRepoLess = kind == "repoLess";
        if (kind == "multi") { h.AddSecondary(Guid.NewGuid()); }

        await h.TickThroughDownloadAsync();

        foreach (var member in new[] { "lead", "writer" })
        {
            var job = Job(h, member);
            Assert.True(job is not null, string.Join('\n', h.Logs.Concat(h.Server.Failures)));
            var lines = job.Instruction.Split('\n').ToList();
            var primary = lines.FindIndex(l => l.StartsWith("PRFACTORY_PRIMARY_REPO_PATH=", StringComparison.Ordinal));
            Assert.Equal(Line + Mockup(h), lines[primary + 1]);
            Assert.Single(lines, l => l.StartsWith(Line, StringComparison.Ordinal));
        }
    }

    // T04
    [Theory]
    [InlineData("claim", true)]
    [InlineData("post", true)]
    [InlineData("pollOnly", false)]
    [InlineData("lateGet", false)]
    public async Task A_version_in_the_claim_or_the_acceptance_applies_and_a_poll_version_does_not(string source, bool applies)
    {
        using var h = Harness(version: null);
        h.Server.ClaimMockupVersion = source == "claim" ? 3 : null;
        h.Server.AcceptPostMockupVersion = source == "post" ? 3 : null;
        h.Server.PollMockupVersion = source == "pollOnly" ? 3 : null;
        h.Server.AcceptGetMockupVersion = source == "lateGet" ? 3 : null;
        h.Server.SandboxSupported = source == "post";

        // The connector learns the server capabilities before its first claim.
        var client = h.Server.Client();
        await client.SupportsMultiRepoAsync(Ct);
        Func<PRFactoryWorkItems> adapter = () => h.Adapter(client: client);

        await h.TickThroughDownloadAsync(adapter);
        await Tick(h, 2, adapter);

        var job = Job(h)!;
        Assert.Equal(applies ? 1 : 0, h.Server.MockupRequests.Count);
        Assert.Equal(applies, PathIn(job.Instruction) is not null);
        Assert.Equal(applies, File.Exists(Mockup(h)));
        if (source == "post")
        {
            Assert.Contains("\"atfReportedSafetyMode\":\"", h.Teams.Get(ChainServer.Url, h.Server.Item.Id)!.ClaimedJson);
        }
    }

    // T05
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Without_a_version_there_is_no_request_no_line_and_no_read_permission(bool explicitNull, bool filePresent)
    {
        using var h = Harness(version: null);
        h.Server.ExplicitNullMockup = explicitNull;
        await h.TickThroughDownloadAsync();
        var job = Job(h)!;
        if (filePresent) { File.WriteAllText(Mockup(h), "not from ATF"); }
        await Tick(h, 2);

        using var settings = new TempStateDir();
        var path = new ApprovedMockupOfJob(h.Authorities, h.Teams, new PRFactoryWorkspaceStore(h.Database)).Find(job.JobId);
        var launch = SandboxLaunch.Create(job.Cwd!, BackendCatalog.Claude, settings.File("sandbox"), "job", approvedMockup: path);
        using var json = JsonDocument.Parse(File.ReadAllText(launch.ClaudeSettingsPath!));

        Assert.Empty(h.Server.MockupRequests);
        Assert.Null(PathIn(job.Instruction));
        Assert.Equal(["Edit(./**)", "Read(./**)", "mcp__agentteamforge"],
            json.RootElement.GetProperty("permissions").GetProperty("allow").EnumerateArray().Select(e => e.GetString()));
        if (filePresent) { Assert.Equal("not from ATF", File.ReadAllText(Mockup(h))); }

        using var control = Harness();
        await control.TickThroughDownloadAsync();
        Assert.Single(control.Server.MockupRequests);
    }

    // T09
    [Fact]
    public async Task A_full_access_agent_reads_the_file()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var h = Harness(Item(team: false));
        await h.TickThroughDownloadAsync();
        using var scripts = new TempStateDir();
        var script = scripts.File("codex");
        FakeExecutable.Write(script, """
            #!/usr/bin/env bash
            path=$(sed -n 's/^PRFACTORY_MOCKUP_PATH=//p' | head -n 1)
            data=$(base64 -w0 "$path")
            echo '{"type":"thread.started","thread_id":"0199a213-81c0-7800-8aa1-bbab2a035a53"}'
            echo '{"type":"turn.started"}'
            echo "{\"type\":\"item.completed\",\"item\":{\"id\":\"item_0\",\"type\":\"agent_message\",\"text\":\"$data\"}}"
            echo '{"type":"turn.completed","usage":{}}'

            """);
        using var dispatcher = new DispatchJob(h.Store, new BackendCatalog().Register("codex", () => new CodexExecBackend(script)),
            new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), h.Logs.Add);
        var lead = Job(h)!;

        await dispatcher.RunAttemptAsync(h.Store.BeginNextAttempt()!, Ct);

        var done = h.Store.GetJob(lead.JobId)!;
        Assert.False(JobSafety.Read(done.Options).EffectiveSandboxed);
        Assert.True(done.ResultText is not null, string.Join('\n', h.Logs.Append(done.Status + " " + done.ReasonCode)));
        Assert.Equal(Html, Convert.FromBase64String(done.ResultText));
    }

    // T10
    [Theory]
    [InlineData("401", "HTTP 401")]
    [InlineData("404", "HTTP 404")]
    [InlineData("500", "HTTP 500")]
    [InlineData("connection", "connection refused")]
    [InlineData("timeout", "time limit")]
    [InlineData("empty", "empty")]
    [InlineData("json", "not text/html")]
    [InlineData("interrupted", "")]
    public async Task Two_failed_downloads_give_one_notice_with_the_logged_reason(string kind, string reason)
    {
        using var h = Harness();
        var clock = new ManualTimeProvider();
        h.Server.Mockup = kind switch
        {
            "connection" => (_, _) => throw new HttpRequestException("connection refused"),
            "timeout" => async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); }
            ,
            "empty" => Serves([]),
            "json" => Serves(Html, "application/json"),
            "interrupted" => (_, _) =>
            {
                var content = new HeldContent(Html, Task.FromException(new IOException("reset")));
                content.Headers.TryAddWithoutValidation("Content-Type", "text/html");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            ,
            _ => Answers((HttpStatusCode)int.Parse(kind, System.Globalization.CultureInfo.InvariantCulture)),
        };
        Func<PRFactoryWorkItems> adapter = () => h.Adapter(clock: clock);

        await Tick(h, 1, adapter);
        if (kind == "timeout")
        {
            await Bounded.Until(() => h.Server.MockupRequests.Count == 1, "the first request");
            clock.Advance(TimeSpan.FromSeconds(30));
            await Bounded.Until(() => h.Server.MockupRequests.Count == 2, "the second request");
            clock.Advance(TimeSpan.FromSeconds(30));
        }
        await h.DownloadsAsync();
        await Tick(h, 4, adapter);

        Assert.Equal(2, h.Server.MockupRequests.Count);
        var batch = Assert.Single(h.Server.MockupNotices);
        Assert.StartsWith($"approved-mockup:{h.Server.Item.Id:N}:", batch.GetProperty("batchId").GetString());
        // No member event: the notice must not add an agent to the team, and it must not change the lead state.
        Assert.Empty(batch.GetProperty("events").EnumerateArray());
        var line = Assert.Single(batch.GetProperty("lines").EnumerateArray());
        Assert.Equal("lead", line.GetProperty("agentName").GetString());
        // PRFactory keeps one line per agent and number: the output of the lead must not use the number of the notice.
        var numbers = h.Server.Lines.Where(l => l.AgentName == "lead").Select(l => l.Seq).ToList();
        Assert.Equal(numbers.Distinct(), numbers);
        Assert.True(numbers.Count > 1);
        Assert.All(h.Server.Batches.SelectMany(b => b.GetProperty("events").EnumerateArray()),
            e => Assert.Contains(e.GetProperty("state").GetString(), ChainServer.AgentLifecycleStates));
        var text = line.GetProperty("text").GetString()!;
        Assert.StartsWith(Notice, text);
        Assert.Contains(reason, text);
        Assert.EndsWith(text[Notice.Length..], h.Logs.Last(l => l.Contains("approved mockup", StringComparison.Ordinal)));
        Assert.False(File.Exists(Mockup(h)));
        Assert.False(HasTmp(h));
        Assert.NotNull(Job(h));
    }

    // T11
    [Fact]
    public async Task Two_failed_downloads_do_not_stop_the_team()
    {
        using var h = Harness();
        h.Server.Mockup = Answers(HttpStatusCode.NotFound);
        await h.TickThroughDownloadAsync();

        var ran = h.RunQueued(job => Commit(job.Cwd!, job.TargetAgent + ".txt", "work"));
        await Tick(h);
        h.RunQueued(job => Commit(job.Cwd!, "final.txt", "reviewed"));
        await Tick(h);

        Assert.Equal(2, ran.Count);
        Assert.All(ran, job => Assert.Equal(Mockup(h), PathIn(job.Instruction)));
        Assert.All(ran, job => Assert.Equal(JobStatus.Completed, h.Store.GetJob(job.JobId)!.Status));
        Assert.Single(h.Server.Completions);
        Assert.Empty(h.Server.Failures);
        Assert.Equal("completed", h.Teams.Get(ChainServer.Url, h.Server.Item.Id)!.State);
        Assert.DoesNotContain(h.Logs, l => l.Contains("reconciliation", StringComparison.Ordinal) || l.Contains("held", StringComparison.Ordinal));
    }

    // T12
    [Fact]
    public async Task A_good_second_attempt_gives_the_file_and_no_notice()
    {
        using var h = Harness();
        var calls = 0;
        h.Server.Mockup = (_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : ChainServer.Html(Html, "Text/HTML; charset=utf-8"));

        await h.TickThroughDownloadAsync();
        await Tick(h, 2);

        Assert.Equal(2, h.Server.MockupRequests.Count);
        Assert.Equal(Html, File.ReadAllBytes(Mockup(h)));
        Assert.Contains("HTTP 503", Assert.Single(h.Logs, l => l.Contains("approved mockup", StringComparison.Ordinal)));
        Assert.Empty(h.Server.MockupNotices);
    }

    // T13
    [Fact]
    public async Task A_silent_server_delays_only_its_own_item_for_60_seconds()
    {
        var slow = Item(team: false);
        var fast = Item(team: false);
        fast.RepositoryId = slow.RepositoryId;
        using var h = Harness(slow);
        h.Server.Second = fast;
        h.Server.Mockup = async (id, ct) =>
        {
            if (id == slow.Id) { await Task.Delay(Timeout.Infinite, ct); }
            return ChainServer.Html(Html);
        };
        var clock = new ManualTimeProvider();
        Func<PRFactoryWorkItems> adapter = () => h.Adapter(clock: clock);
        int Requests() => h.Server.MockupRequests.Count(r => r.ItemId == slow.Id);

        await Tick(h, 1, adapter);
        await Bounded.Until(() => Requests() == 1, "the first request");
        await (h.Adapter().MockupDownload(fast.Id) ?? Task.CompletedTask).WaitAsync(Bounded.ScenarioDeadline, Ct);
        await Tick(h, 1, adapter);
        Assert.NotNull(Job(h, id: fast.Id));
        Assert.Null(Job(h, id: slow.Id));

        clock.Advance(TimeSpan.FromSeconds(30));
        await Bounded.Until(() => Requests() == 2, "the second request");
        clock.Advance(TimeSpan.FromSeconds(29));
        await Tick(h, 1, adapter);
        Assert.Null(Job(h, id: slow.Id));
        clock.Advance(TimeSpan.FromSeconds(1));
        await h.Adapter().MockupDownload(slow.Id)!.WaitAsync(Bounded.ScenarioDeadline, Ct);
        await Tick(h, 1, adapter);

        Assert.NotNull(Job(h, id: slow.Id));
        Assert.False(File.Exists(Mockup(h, slow.Id)));
        Assert.Equal(2, Requests());
    }

    // T14
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task An_undelivered_notice_does_not_stop_the_agent_and_both_reasons_are_logged(HttpStatusCode refusal)
    {
        using var h = Harness();
        h.Server.Mockup = Answers(HttpStatusCode.NotFound);
        HttpStatusCode? answer = refusal;
        h.Server.RefuseMockupNotice = () => answer;

        await h.TickThroughDownloadAsync();
        await Tick(h, 2);

        Assert.NotNull(Job(h));
        Assert.NotNull(Job(h, "writer"));
        Assert.Contains(h.Logs, l => l.Contains("approved mockup", StringComparison.Ordinal) && l.Contains("HTTP 404", StringComparison.Ordinal));
        Assert.Contains(h.Logs, l => l.Contains("notice not delivered", StringComparison.Ordinal));
        if (refusal != HttpStatusCode.ServiceUnavailable)
        {
            Assert.Single(h.Server.MockupNotices);
            return;
        }
        var attempts = h.Server.MockupNotices.Count;
        Assert.True(attempts > 1);
        answer = null;
        await Tick(h, 3);
        Assert.Equal(attempts + 1, h.Server.MockupNotices.Count);
        static string Identity(JsonElement batch) => batch.GetProperty("batchId").GetString() + "|"
            + batch.GetProperty("lines")[0].GetProperty("seq").GetInt64() + "|" + batch.GetProperty("lines")[0].GetProperty("text").GetString();
        Assert.Single(h.Server.MockupNotices.Select(Identity).Distinct());
    }

    // T15
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_restart_before_the_submission_downloads_again_and_starts_the_lead_once(bool duringBody, bool succeeds)
    {
        using var h = Harness(Item(team: false));
        if (duringBody) { h.Server.Mockup = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new(); }; }

        await Tick(h);
        if (duringBody) { await Bounded.Until(() => h.Server.MockupRequests.Count == 1, "the request"); }
        else { await h.DownloadsAsync(); }
        Restart(h);
        var fresh = Encoding.UTF8.GetBytes("<p>new</p>");
        h.Server.Mockup = succeeds ? Serves(fresh) : Answers(HttpStatusCode.NotFound);
        await h.TickThroughDownloadAsync();
        await Tick(h);

        Assert.Single(h.Teams.MemberJobs(ChainServer.Url, h.Server.Item.Id));
        if (succeeds) { Assert.Equal(fresh, File.ReadAllBytes(Mockup(h))); }
        else { Assert.False(File.Exists(Mockup(h))); }
        Assert.Equal(succeeds ? 0 : 1, h.Server.MockupNotices.Count);
    }

    // T16
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_repeated_submission_with_another_download_result_is_the_same_job(bool firstSucceeds)
    {
        using var h = Harness(Item(team: false));
        h.Server.Mockup = firstSucceeds ? Serves(Html) : Answers(HttpStatusCode.NotFound);
        var requests = new List<SubmitJobRequest>();
        var full = true;
        Func<PRFactoryWorkItems> adapter = () => h.Adapter(submit: request =>
        {
            requests.Add(request);
            return full ? JobResult.Fail(JobErrors.QueueFull) : h.Accept.Execute(request);
        });

        await h.TickThroughDownloadAsync(adapter);
        await Tick(h, 2, adapter);
        Assert.Equal(firstSucceeds ? 1 : 2, h.Server.MockupRequests.Count);
        var first = requests[0];
        Restart(h);
        h.Server.Mockup = firstSucceeds ? Answers(HttpStatusCode.NotFound) : Serves(Html);
        full = false;
        await h.TickThroughDownloadAsync(adapter);

        var second = requests[^1];
        Assert.Equal(first.IdempotencyKey, second.IdempotencyKey);
        Assert.Equal(first.Instruction, second.Instruction);
        Assert.Equal(Mockup(h), PathIn(second.Instruction!));
        Assert.Single(h.Teams.MemberJobs(ChainServer.Url, h.Server.Item.Id));
    }

    // T19
    [Fact]
    public async Task The_mockup_is_in_no_commit_artefact_or_attachment()
    {
        using var h = Harness();
        h.Server.BlobsSupported = true;
        await h.TickThroughDownloadAsync();

        h.RunQueued(job =>
        {
            Assert.True(File.Exists(Mockup(h)));
            Commit(job.Cwd!, job.TargetAgent + ".txt", "work");
            var folder = Directory.CreateDirectory(Path.Combine(job.Cwd!, "docs/tickets/PRF-42/attachments")).FullName;
            File.WriteAllText(Path.Combine(folder, "..", job.TargetAgent + ".md"), "notes");
            File.WriteAllBytes(Path.Combine(folder, "screen.png"), [137, 80, 78, 71, 13, 10, 26, 10]);
        });
        await Tick(h);
        h.RunQueued(job => Commit(job.Cwd!, "final.txt", "reviewed"));
        await Tick(h);

        var completion = Assert.Single(h.Server.Completions);
        var head = completion.GetProperty("resultCommitSha").GetString()!;
        var workspace = h.Workspaces.Get($"{ChainServer.Url}|{h.Server.Item.Id:D}")!;
        var files = Git(workspace.LeadPath, "log", "--name-only", "--pretty=format:", h.BaseSha + ".." + head);
        Assert.NotEmpty(files);
        Assert.DoesNotContain("approved-mockup", files);
        Assert.DoesNotContain(Marker, Git(workspace.LeadPath, "log", "-p", h.BaseSha + ".." + head));
        Assert.NotEmpty(h.Server.Artefacts);
        Assert.All(h.Server.Artefacts, body => Assert.DoesNotContain("approved-mockup", body));
        Assert.All(h.Server.Artefacts, body => Assert.DoesNotContain(Marker, body));
        Assert.NotEmpty(h.Server.Blobs);
        Assert.All(h.Server.Blobs, blob => Assert.DoesNotContain("approved-mockup", blob.Fields["FileName"]));
        Assert.All(h.Server.Blobs, blob => Assert.DoesNotContain(Marker, Encoding.UTF8.GetString(blob.File)));
    }

    // T20
    [Theory]
    [InlineData("success")]
    [InlineData("tokenInError")]
    [InlineData("htmlError")]
    public async Task Log_and_notice_have_no_token_and_no_html(string kind)
    {
        using var h = Harness();
        h.Server.Mockup = kind switch
        {
            "tokenInError" => (_, _) => throw new HttpRequestException("refused for fake-token"),
            "htmlError" => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent($"<p>{Marker}</p>", Encoding.UTF8, "text/html")
            }),
            _ => Serves(Html),
        };

        await h.TickThroughDownloadAsync();
        await Tick(h);

        if (kind == "success") { Assert.Equal(Html, File.ReadAllBytes(Mockup(h))); }
        else
        {
            var reason = kind == "htmlError" ? "HTTP 500" : "refused for ***";
            Assert.Contains(h.Logs, l => l.Contains(reason, StringComparison.Ordinal));
            Assert.Contains(reason, Assert.Single(NoticeLines(h)));
        }
        var written = h.Logs.Concat(h.Server.Batches.Concat(h.Server.MockupNotices).Select(b => b.GetRawText())).ToList();
        Assert.All(written, text => Assert.DoesNotContain("fake-token", text));
        Assert.All(written, text => Assert.DoesNotContain(Marker, text));
    }

    // T25
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lost_member_record_causes_no_second_download(bool leadSession)
    {
        using var h = Harness(Item(team: false));
        var sessions = new LeadSessionStore(h.Database);
        Func<string, string?>? sessionFor = leadSession ? cwd => sessions.Start(cwd, "prfactory:" + ChainServer.Url).SessionId : null;
        var lose = true;
        var accepted = new List<string>();
        Func<PRFactoryWorkItems> adapter = () => h.Adapter(leadSessionFor: sessionFor, submit: request =>
        {
            var result = h.Accept.Execute(request);
            accepted.Add(result.Job!.JobId);
            return lose ? throw new InvalidOperationException("answer lost") : result;
        });
        await h.TickThroughDownloadAsync(adapter);
        Assert.Null(Job(h));
        var bytes = File.ReadAllBytes(Mockup(h));

        Restart(h);
        lose = false;
        h.Server.Mockup = Answers(HttpStatusCode.NotFound);
        await h.TickThroughDownloadAsync(adapter);

        Assert.Single(h.Server.MockupRequests);
        Assert.Equal(bytes, File.ReadAllBytes(Mockup(h)));
        Assert.Single(accepted.Distinct());
        Assert.Equal(accepted[0], h.Teams.MemberJob(ChainServer.Url, h.Server.Item.Id, "lead", 0));
    }

    // T29
    [Fact]
    public async Task The_download_request_follows_the_contract()
    {
        using var h = Harness();

        await h.TickThroughDownloadAsync();

        var request = Assert.Single(h.Server.MockupRequests);
        Assert.Equal(("GET", $"/api/worker/work-items/{h.Server.Item.Id:D}/approved-mockup", "", "Bearer fake-token", false),
            (request.Method, request.Path, request.Query, request.Authorization, request.HasBody));
        Assert.Contains("\"approvedMockupVersion\":3", h.Teams.Get(ChainServer.Url, h.Server.Item.Id)!.ClaimedJson);
    }

    // T30
    [Fact]
    public async Task Two_work_items_get_only_their_own_mockup()
    {
        var first = Item(team: false);
        var second = Item(team: false);
        second.RepositoryId = first.RepositoryId;
        using var h = Harness(first);
        h.Server.Second = second;
        h.Server.Mockup = (id, _) => Task.FromResult(id == first.Id
            ? ChainServer.Html(Encoding.UTF8.GetBytes("<p>first</p>")) : ChainServer.NotAvailable());

        await h.TickThroughDownloadAsync();
        await Tick(h);

        var lookup = new ApprovedMockupOfJob(h.Authorities, h.Teams, new PRFactoryWorkspaceStore(h.Database));
        Assert.Equal(Mockup(h, first.Id), lookup.Find(Job(h, id: first.Id)!.JobId));
        Assert.Equal(Mockup(h, second.Id), lookup.Find(Job(h, id: second.Id)!.JobId));
        Assert.Equal("<p>first</p>", File.ReadAllText(Mockup(h, first.Id)));
        Assert.False(File.Exists(Mockup(h, second.Id)));
        Assert.Contains(second.Id.ToString("N"), Assert.Single(h.Server.MockupNotices).GetProperty("batchId").GetString());
    }

    // T31
    [Fact]
    public async Task A_cancelled_item_stops_its_download_without_a_notice()
    {
        using var h = Harness(Item(team: false));
        var cancelled = false;
        h.Server.Mockup = async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { cancelled = true; throw; }
            return new();
        };

        await Tick(h);
        await Bounded.Until(() => h.Server.MockupRequests.Count == 1, "the request");
        h.Server.Status = 5;
        await Tick(h);
        await Bounded.Until(() => cancelled, "the cancelled request");
        await Tick(h, 2);

        Assert.False(File.Exists(Mockup(h)));
        Assert.False(HasTmp(h));
        Assert.Null(Job(h));
        Assert.Single(h.Server.MockupRequests);
        Assert.Empty(h.Server.MockupNotices);
        Assert.DoesNotContain(h.Logs, l => l.Contains("approved mockup", StringComparison.Ordinal));
    }

    /// <summary>Sends half of the body, waits, and sends the rest; a failed wait is an interrupted body.</summary>
    sealed class HeldContent(byte[] body, Task rest) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(body.AsMemory(0, body.Length / 2));
            await rest;
            await stream.WriteAsync(body.AsMemory(body.Length / 2));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
