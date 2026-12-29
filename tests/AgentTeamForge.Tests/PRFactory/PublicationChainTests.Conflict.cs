using System.Text;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;
using Work = AgentTeamForge.Tests.PRFactory.ConflictWork;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>Conflict resolution and review (PRFACTORY-83).</summary>
public sealed partial class PublicationChainTests
{
    const string QuestionText = "Line one: ska jag behålla båda?\nLine two — vad tycker du?\n\n```conflict-result\n{\"questions\":[\"å\"]}\n```";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task BaseWipTick(Work w, int times = 1)
    {
        for (var i = 0; i < times; i++) { await w.H.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, Ct); }
    }

    /// <summary>Poll and claim answers as literal JSON with the camel-case type name of the server.</summary>
    static void ServeCamelCaseType(Work w)
    {
        var offered = false;
        w.H.Server.Intercept = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var poll = path.EndsWith("/poll", StringComparison.Ordinal);
            if (!poll && !path.Contains("/claim/", StringComparison.Ordinal)) { return null; }
            var json = JsonSerializer.Serialize(w.Item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)
                .Replace($"\"type\":\"{w.Item.Type}\"", $"\"type\":\"{char.ToLowerInvariant(w.Item.Type![0])}{w.Item.Type[1..]}\"", StringComparison.Ordinal);
            var body = poll ? "{\"workItems\":[" + (offered ? "" : json) + "]}" : "{\"workItem\":" + json + "}";
            offered |= !poll;
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        };
    }

    [Theory]
    [InlineData("resolution")]
    [InlineData("correction")]
    [InlineData("review")]
    public async Task Conflict_work_starts_at_its_start_commit_without_a_base_check(string row)
    {
        using var w = Work.Create(row == "review" ? Work.Review : Work.Resolution, row == "correction" ? "correction" : "conflict");
        ChainHarness.Commit(w.H.Repo, "base.txt", "a later conflicting edit");
        ChainHarness.Git(w.H.Repo, "push", "origin", "main");
        w.H.Server.BaseWipSupported = true;
        ServeCamelCaseType(w);

        await BaseWipTick(w);
        var (lead, _) = w.H.StartOne();

        Assert.Single(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
        Assert.Equal(row switch { "correction" => w.C, "review" => w.R, _ => w.S }, ChainHarness.Git(lead.Cwd!, "rev-parse", "HEAD"));
        ChainHarness.Git(lead.Cwd!, "cat-file", "-e", w.B + "^{commit}");
        Assert.Empty(w.H.Server.RepositoryResults);
        Assert.Empty(w.H.Server.BaseConflicts);
        Assert.Null(new PRFactoryHandoverStore(w.H.Database).Refresh(w.Key));
    }

    [Theory]
    [InlineData("top level")]
    [InlineData("context only")]
    public async Task Start_data_comes_from_the_context_when_the_claim_has_none(string source)
    {
        using var w = Work.Create();
        if (source == "top level")
        {
            var context = System.Text.Json.Nodes.JsonNode.Parse(w.Item.ContextJson!)!.AsObject();
            context.Remove("workspaceContinuity");
            w.Item.ContextJson = context.ToJsonString();
        }
        else { (w.Item.Continuation, w.Item.BaseSnapshot) = (null, null); }

        await w.Ticks();
        var (lead, _) = w.H.StartOne();

        Assert.Equal(w.S, ChainHarness.Git(lead.Cwd!, "rev-parse", "HEAD"));
        Assert.Equal(w.B, w.H.Workspaces.Get(w.Key)!.BaseSha);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("candidate")]
    [InlineData("resolved")]
    [InlineData("base")]
    public async Task A_commit_that_cannot_be_fetched_is_named_and_no_agent_starts(string name)
    {
        using var w = Work.Create(name == "resolved" ? Work.Review : Work.Resolution, name == "candidate" ? "correction" : "conflict");
        var commit = name switch { "start" => w.S, "candidate" => w.C, "resolved" => w.R, _ => w.B };
        w.Item.ContextJson = w.Item.ContextJson!.Replace(commit, Work.Missing, StringComparison.Ordinal);
        if (w.Item.Continuation!.CommitSha == commit) { w.Item.Continuation = w.Item.Continuation with { CommitSha = Work.Missing }; }
        var refs = w.RemoteRefs();

        await w.Ticks(2);

        Assert.Contains($"{name} commit {Work.Missing}", w.ErrorOfTheOneFailure());
        Assert.Empty(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
        Assert.Equal(refs, w.RemoteRefs());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("not JSON")]
    [InlineData("wrong kind")]
    [InlineData("wrong version")]
    [InlineData("missing SHA")]
    [InlineData("wrong repository")]
    [InlineData("different continuation")]
    public async Task An_invalid_conflict_task_fails_with_a_reason(string row)
    {
        using var w = Work.Create();
        var context = w.Item.ContextJson!;
        w.Item.ContextJson = row switch
        {
            "missing" => null,
            "not JSON" => "{",
            "wrong kind" => context.Replace("conflict-resolution", "conflict-review", StringComparison.Ordinal),
            "wrong version" => context.Replace("\"version\": 1", "\"version\": 2", StringComparison.Ordinal),
            "missing SHA" => context.Replace("\"baseCommitSha\"", "\"otherSha\"", StringComparison.Ordinal),
            "wrong repository" => context.Replace(w.Item.RepositoryId.ToString()!, Guid.NewGuid().ToString(), StringComparison.Ordinal),
            _ => context,
        };
        if (row == "different continuation") { w.Item.Continuation = new("prfactory/candidate", w.C); }

        await w.Ticks(2);

        Assert.Contains("The conflict task is not valid", w.ErrorOfTheOneFailure());
        Assert.Empty(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("merge for project-init")]
    [InlineData("rebase")]
    [InlineData("amended candidate")]
    public async Task A_resolution_that_contains_the_base_is_published_only_on_its_own_branch(string row)
    {
        using var w = Work.Create(purpose: row == "amended candidate" ? "correction" : "conflict");
        if (row == "merge for project-init")
        {
            w.Item.TicketSource = "ProjectInit";
            w.Item.PublishBranch = null;
        }
        var refs = w.RemoteRefs();
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        var cwd = lead.Cwd!;
        string head;
        if (row == "rebase")
        {
            Work.TryGit(cwd, "rebase", w.B);
            await w.Ticks();
            Assert.Empty(w.H.Server.Failures);
            Assert.True(Directory.Exists(ChainHarness.Git(cwd, "rev-parse", "--path-format=absolute", "--git-path", "rebase-merge")));
            File.WriteAllText(Path.Combine(cwd, "base.txt"), "resolved");
            ChainHarness.Git(cwd, "add", "base.txt");
            Work.GitIdentity(cwd, "rebase", "--continue");
            head = ChainHarness.Git(cwd, "rev-parse", "HEAD");
            Assert.DoesNotContain(w.S, ChainHarness.Git(cwd, "rev-list", head));
            await w.Ticks();
        }
        else if (row == "amended candidate")
        {
            Work.GitIdentity(cwd, "commit", "--amend", "-m", "amended");
            head = ChainHarness.Git(cwd, "rev-parse", "HEAD");
            Assert.DoesNotContain(w.C, ChainHarness.Git(cwd, "rev-list", head));
            await w.Ticks();
        }
        else { head = w.Merge(cwd); }
        Assert.True(w.H.Store.Complete(run, QuestionText));
        await w.Ticks();

        Assert.Equal(head, w.H.RemoteHead(w.Publish));
        Assert.Equal(refs, string.Join('\n', w.RemoteRefs().Split('\n').Where(l => !l.EndsWith(w.Publish, StringComparison.Ordinal))));
        Assert.Null(w.H.RemoteHead("init/PRF-42"));
        var completion = Assert.Single(w.H.Server.Completions);
        Assert.Equal(w.Publish, completion.GetProperty("resultBranch").GetString());
        Assert.Equal(head, completion.GetProperty("resultCommitSha").GetString());
        Assert.True(completion.GetProperty("publication").GetProperty("verified").GetBoolean());
        Assert.Equal(QuestionText, completion.GetProperty("resultMarkdown").GetString());
        Assert.Empty(w.H.Server.Artefacts);
        Assert.Empty(w.H.Server.Failures);
    }

    static void AssertCompletedWithoutPublication(Work w, string text, string refs)
    {
        var completion = Assert.Single(w.H.Server.Completions);
        Assert.Equal(text, completion.GetProperty("resultMarkdown").GetString());
        Assert.Equal(JsonValueKind.Null, completion.GetProperty("resultBranch").ValueKind);
        Assert.Equal(JsonValueKind.Null, completion.GetProperty("resultCommitSha").ValueKind);
        Assert.Equal(JsonValueKind.Null, completion.GetProperty("publication").ValueKind);
        Assert.Equal(refs, w.RemoteRefs());
        Assert.Empty(w.H.Server.Failures);
    }

    [Theory]
    [InlineData("{\"questions\":[\"å\"]}")]
    [InlineData("{\"questions\":[")]
    public async Task A_question_completes_with_the_full_text_and_publishes_nothing(string block)
    {
        using var w = Work.Create();
        var text = $"Jag har en fråga.\nSecond line.\n\n```conflict-result\n{block}\n```";
        var refs = w.RemoteRefs();
        await w.Ticks();
        var (_, run) = w.H.StartOne();
        Assert.True(w.H.Store.Complete(run, text));
        await w.Ticks();

        AssertCompletedWithoutPublication(w, text, refs);
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("correction")]
    public async Task Conflict_work_without_a_new_commit_completes_with_uncommitted_files(string purpose)
    {
        using var w = Work.Create(purpose: purpose);
        var refs = w.RemoteRefs();
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        if (purpose == "conflict") { Work.TryGit(lead.Cwd!, "merge", w.B); }
        File.WriteAllText(Path.Combine(lead.Cwd!, "base.txt"), "half done");
        File.WriteAllText(Path.Combine(lead.Cwd!, "new.cs"), "new");
        Assert.True(w.H.Store.Complete(run, "stopped here"));
        await w.Ticks(2);

        AssertCompletedWithoutPublication(w, "stopped here", refs);
        Assert.DoesNotContain(w.H.Server.Batches, b => b.GetProperty("batchId").GetString()!.StartsWith("uncommitted:", StringComparison.Ordinal));
        Assert.Single(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
        Assert.Equal("half done", File.ReadAllText(Path.Combine(lead.Cwd!, "base.txt")));
        Assert.True(File.Exists(Path.Combine(lead.Cwd!, "new.cs")));
    }

    [Fact]
    public async Task A_resolution_without_the_base_commit_fails_and_publishes_nothing()
    {
        using var w = Work.Create();
        var refs = w.RemoteRefs();
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        var head = ChainHarness.Commit(lead.Cwd!, "work.txt", "without the base");
        Assert.True(w.H.Store.Complete(run, "done"));
        await w.Ticks(2);

        var error = w.ErrorOfTheOneFailure();
        Assert.Contains("does not contain the base commit", error);
        Assert.Contains(head, error);
        Assert.Contains(w.B, error);
        Assert.Empty(w.H.Server.Completions);
        Assert.Equal(refs, w.RemoteRefs());
        Assert.Null(new PRFactoryPublicationStore(w.H.Database).Get($"{w.Key}|{w.Item.RepositoryId:D}"));
    }

    [Fact]
    public async Task A_resolution_that_leaves_a_rebase_open_fails_and_publishes_nothing()
    {
        using var w = Work.Create();
        var refs = w.RemoteRefs();
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        Work.TryGit(lead.Cwd!, "rebase", w.B);
        Assert.True(w.H.Store.Complete(run, "done"));
        await w.Ticks(2);

        w.ErrorOfTheOneFailure();
        Assert.Equal(refs, w.RemoteRefs());
    }

    [Fact]
    public async Task A_resolution_with_uncommitted_source_files_fails_and_names_them()
    {
        using var w = Work.Create();
        var refs = w.RemoteRefs();
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        w.Merge(lead.Cwd!);
        Directory.CreateDirectory(Path.Combine(lead.Cwd!, "src"));
        File.WriteAllText(Path.Combine(lead.Cwd!, "src/left.cs"), "left");
        File.WriteAllText(Path.Combine(lead.Cwd!, "src/other.cs"), "other");
        Assert.True(w.H.Store.Complete(run, "done"));
        await w.Ticks(2);

        var error = w.ErrorOfTheOneFailure();
        Assert.Contains("src/left.cs", error);
        Assert.Contains("src/other.cs", error);
        Assert.Empty(w.H.Server.Completions);
        Assert.Equal(refs, w.RemoteRefs());
        Assert.Single(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_review_publishes_nothing_and_sends_the_full_text(bool projectInit)
    {
        using var w = Work.Create(Work.Review);
        if (projectInit) { w.Item.TicketSource = "ProjectInit"; }
        var refs = w.RemoteRefs();
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        ChainHarness.Commit(lead.Cwd!, "docs/PRF-42/review.md", "# Review");
        File.WriteAllText(Path.Combine(lead.Cwd!, "docs/PRF-42/notes.md"), "# Notes");
        Assert.True(w.H.Store.Complete(run, QuestionText));
        await w.Ticks();

        AssertCompletedWithoutPublication(w, QuestionText, refs);
        Assert.Empty(w.H.Server.Artefacts);
    }

    [Theory]
    [InlineData("headless limit", Work.Resolution)]
    [InlineData("headless limit", Work.Review)]
    [InlineData("codex_error limit", Work.Resolution)]
    [InlineData("codex_error limit", Work.Review)]
    [InlineData("live limit", Work.Resolution)]
    [InlineData("live limit", Work.Review)]
    [InlineData("dead agent", Work.Resolution)]
    [InlineData("dead agent", Work.Review)]
    [InlineData("pi crash", Work.Resolution)]
    [InlineData("pi crash", Work.Review)]
    [InlineData("daemon restart", Work.Resolution)]
    [InlineData("daemon restart", Work.Review)]
    public async Task A_crash_or_a_limit_fails_conflict_work_one_time(string row, string type)
    {
        using var w = Work.Create(type);
        var accounts = w.UseAccounts();
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        const string Limit = "usage limit reached";
        void Record(string code) => PRFactoryWorkItems.RecordLimit(accounts, w.H.Teams, w.H.Authorities.OwnerOf(lead.JobId),
            w.H.Store.GetJob(lead.JobId)!, code, Limit, w.H.Logs.Add);
        switch (row)
        {
            case "headless limit":
                Assert.True(w.H.Store.EndUnsuccessfully(run, JobStatus.Failed, "agent_rate_limited", Limit));
                Record("agent_rate_limited");
                break;
            case "codex_error limit":
                Assert.True(w.H.Store.EndUnsuccessfully(run, JobStatus.Failed, "codex_error", Limit));
                Record("codex_error");
                break;
            case "live limit":
                Assert.True(w.H.Store.RecordAccountLimit(run, Limit));
                Record("agent_rate_limited");
                break;
            case "dead agent":
            case "pi crash":
                // A headless Pi that exits before agent_settled reports pi_not_settled, not backend_eof.
                var reason = row == "pi crash" ? "pi_not_settled" : "interactive_agent_exited";
                Assert.True(w.H.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, reason));
                await w.Ticks();
                Assert.Empty(w.H.Server.Failures);
                w.H.Reconcile = ReconcileStop.NoRecord;
                break;
            default:
                w.H.Store.QuarantineUncertainAttempts();
                w.H.Store.FailUnattached(lead.JobId);
                break;
        }

        await w.Ticks(2);
        if (!accounts.CanStart("codex", PRFactoryWorkItems.DefaultAccount, DateTimeOffset.UtcNow))
        {
            accounts.PermitAccountRecovery("codex", PRFactoryWorkItems.DefaultAccount, DateTimeOffset.UtcNow);
        }
        await w.Ticks();

        var error = w.ErrorOfTheOneFailure();
        Assert.NotEmpty(error);
        Assert.DoesNotContain("agent_", error);
        Assert.DoesNotContain("daemon_", error);
        Assert.Single(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
        Assert.Null(accounts.Park(lead.JobId));
        Assert.Empty(w.H.Server.Releases);
        Assert.Empty(w.H.Server.Completions);
        Assert.NotEqual(JobStatus.Running, w.H.Store.GetJob(lead.JobId)!.Status);
    }

    [Theory]
    [InlineData("usage limit", Work.Resolution)]
    [InlineData("usage limit", Work.Review)]
    [InlineData("not installed", Work.Resolution)]
    [InlineData("not installed", Work.Review)]
    public async Task A_blocked_or_unavailable_AI_is_claimed_and_fails_without_an_agent(string row, string type)
    {
        using var w = Work.Create(type);
        var accounts = w.UseAccounts();
        var limited = row == "usage limit";
        if (limited)
        {
            Assert.True(accounts.BlockIfLimited("codex", PRFactoryWorkItems.DefaultAccount, "agent_rate_limited", "usage limit reached",
                DateTimeOffset.UtcNow));
            w.H.Server.Second = new PRFactoryWorkItem
            {
                Id = Guid.NewGuid(),
                Type = "Planning",
                RepositoryId = w.Item.RepositoryId,
                LeaseToken = Guid.NewGuid(),
                ReadOnly = true,
                AgentType = PRFactoryAgentType.Codex,
                Prompt = "Plan",
            };
        }
        else { w.Item.AgentType = PRFactoryAgentType.PiAgent; }

        await w.Ticks(2);

        Assert.DoesNotContain("_", w.ErrorOfTheOneFailure());
        Assert.Single(w.H.Server.ClaimBodies);
        Assert.Null(w.H.Store.BeginNextAttempt());
    }

    [Fact]
    public async Task A_refused_push_fails_the_resolution_with_the_push_reason()
    {
        using var w = Work.Create();
        FakeExecutable.Write(Path.Combine(w.H.Remote, "hooks", "pre-receive"), "#!/bin/sh\necho hook-says-no https://host/org/repo >&2\nexit 1\n");
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        w.Merge(lead.Cwd!);
        Assert.True(w.H.Store.Complete(run, "done"));
        await w.Ticks(2);

        var error = w.ErrorOfTheOneFailure();
        Assert.Contains("Git push failed", error);
        Assert.Contains("hook-says-no", error);
        Assert.Contains("https://host/org/repo", error);
        Assert.Empty(w.H.Server.Completions);
        Assert.Null(w.H.RemoteHead(w.Publish));
        Assert.Single(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
    }

    [Theory]
    [InlineData("publication.after-intent")]
    [InlineData("publication.after-push")]
    public async Task A_restart_finishes_the_publication_of_the_same_commit_one_time(string checkpoint)
    {
        using var w = Work.Create();
        using var scratch = new TempStateDir();
        var pushes = scratch.File("pushes");
        FakeExecutable.Write(Path.Combine(w.H.Remote, "hooks", "post-receive"), $"#!/bin/sh\necho push >> '{pushes}'\n");
        var hit = false;
        w.H.Checkpoints = new DurabilityCheckpoints(point =>
        {
            if (point != checkpoint) { return; }
            hit = true;
            throw new IOException("injected");
        });
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        var head = w.Merge(lead.Cwd!);
        Assert.True(w.H.Store.Complete(run, "done"));
        await w.Ticks();
        Assert.True(hit);
        Assert.Empty(w.H.Server.Completions);
        Assert.Empty(w.H.Server.Failures);
        var publications = new PRFactoryPublicationStore(w.H.Database);
        var intent = publications.Get($"{w.Key}|{w.Item.RepositoryId:D}")!.Intent;

        w.H.Checkpoints = null;
        await w.Ticks(2);

        Assert.Single(File.ReadAllLines(pushes));
        Assert.Equal(head, Assert.Single(w.H.Server.Completions).GetProperty("resultCommitSha").GetString());
        Assert.Single(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
        var after = publications.Get($"{w.Key}|{w.Item.RepositoryId:D}")!.Intent;
        Assert.Equal((intent.PublicationId, intent.HeadSha), (after.PublicationId, after.HeadSha));
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task Conflict_work_never_has_a_WIP_branch(string end)
    {
        using var w = Work.Create();
        w.Item.TicketSource = "ProjectInit";
        w.H.Server.BaseWipSupported = true;
        w.H.Server.HandoverRequested = true;
        var refs = w.RemoteRefs();
        await BaseWipTick(w);
        var (lead, run) = w.H.StartOne();
        w.Merge(lead.Cwd!);
        await BaseWipTick(w);
        switch (end)
        {
            case "completed": Assert.True(w.H.Store.Complete(run, "done")); break;
            case "failed": Assert.True(w.H.Store.EndUnsuccessfully(run, JobStatus.Failed, "codex_error", "boom")); break;
            default: w.H.Server.Status = 5; break;
        }
        await BaseWipTick(w, 2);

        Assert.Empty(w.H.Server.WipReports);
        Assert.Empty(w.H.Server.Releases);
        var remaining = w.RemoteRefs().Split('\n').Where(l => end != "completed" || !l.EndsWith(w.Publish, StringComparison.Ordinal));
        Assert.Equal(refs, string.Join('\n', remaining));
        Assert.Equal(end == "completed", w.H.RemoteHead(w.Publish) is not null);
        Assert.NotEqual(JobStatus.Running, w.H.Store.GetJob(lead.JobId)!.Status);
    }

    [Fact]
    public async Task A_failure_that_PRFactory_did_not_receive_is_sent_again_and_no_agent_starts()
    {
        using var w = Work.Create();
        var accounts = w.UseAccounts();
        Assert.True(accounts.BlockIfLimited("codex", PRFactoryWorkItems.DefaultAccount, "agent_rate_limited", "usage limit reached",
            DateTimeOffset.UtcNow));
        string? lost = null;
        w.H.Server.Intercept = request =>
        {
            if (lost is not null || !request.RequestUri!.AbsolutePath.Contains("/fail/", StringComparison.Ordinal)) { return null; }
            lost = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new(System.Net.HttpStatusCode.ServiceUnavailable);
        };

        await w.Ticks();
        accounts.PermitAccountRecovery("codex", PRFactoryWorkItems.DefaultAccount, DateTimeOffset.UtcNow);
        await w.Ticks(3);

        var first = JsonElement.Parse(lost!).GetProperty("errorMessage").GetString();
        Assert.Equal(first, w.ErrorOfTheOneFailure());
        Assert.Empty(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
    }

    /// <summary>A repository with rerere on, which already holds a resolution of the conflict of <c>base.txt</c>.</summary>
    static string StoreResolution(Work w)
    {
        var repo = w.H.Repo;
        ChainHarness.Git(repo, "config", "rerere.enabled", "true");
        ChainHarness.Git(repo, "config", "rerere.autoupdate", "true");
        ChainHarness.Git(repo, "checkout", "-b", "scratch", "prfactory/start");
        Work.TryGit(repo, "rebase", "main");
        File.WriteAllText(Path.Combine(repo, "base.txt"), "never reviewed");
        ChainHarness.Git(repo, "add", "base.txt");
        Work.GitIdentity(repo, "rebase", "--continue");
        ChainHarness.Git(repo, "checkout", "main");
        ChainHarness.Git(repo, "branch", "-D", "scratch");
        return RerereCache(w);
    }

    static string RerereCache(Work w) => string.Join('\n', Directory
        .EnumerateFiles(Path.Combine(w.H.Repo, ".git", "rr-cache"), "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(file => file + "=" + File.ReadAllText(file)));

    /// <summary>The claim of an implementation whose base check starts at <paramref name="branch"/>.</summary>
    static void DescribeStoppedPhase(Work w, string branch, string commit)
    {
        w.H.Server.BaseWipSupported = true;
        (w.Item.Type, w.Item.ContextJson, w.Item.Continuation) = ("Implementation", null, new(branch, commit));
    }

    [Fact]
    public async Task A_stored_resolution_is_not_used_and_the_base_check_reports_the_conflict()
    {
        using var w = Work.Create();
        var cache = StoreResolution(w);
        DescribeStoppedPhase(w, "prfactory/start", w.S);

        await BaseWipTick(w, 3);

        Assert.Single(w.H.Server.BaseConflicts);
        Assert.DoesNotContain(w.H.Logs, line => line.Contains("deferred", StringComparison.Ordinal));
        Assert.Equal(cache, RerereCache(w));
    }

    [Fact]
    public void Git_reads_the_job_settings_together_with_an_inherited_configuration_list()
    {
        using var w = Work.Create();
        var environment = new Dictionary<string, string?> { [GitLongPaths.Variable] = GitLongPaths.Entry };
        UnattendedGit.Apply(environment, UnattendedGit.Option);

        string Read(string key)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = w.H.Repo, RedirectStandardOutput = true };
            foreach (var (name, value) in environment) { start.Environment[name] = value; }
            foreach (var arg in (string[])["config", "--get", key]) { start.ArgumentList.Add(arg); }
            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return output;
        }

        Assert.Equal("true", Read("core.longpaths"));
        Assert.Equal("false", Read("rerere.enabled"));
        Assert.Equal("false", Read("rerere.autoupdate"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rebase_that_stops_without_an_unmerged_file_is_reported_as_a_conflict(bool reverted)
    {
        using var w = Work.Create();
        ChainHarness.Git(w.H.Repo, "checkout", "-b", "prfactory/other", w.H.BaseSha);
        var other = ChainHarness.Commit(w.H.Repo, "other.txt", "no conflict");
        if (reverted)
        {
            // The branch has commits but no difference to the base.
            Work.GitIdentity(w.H.Repo, "revert", "--no-edit", "HEAD");
            other = ChainHarness.Git(w.H.Repo, "rev-parse", "HEAD");
        }
        ChainHarness.Git(w.H.Repo, "push", "origin", "prfactory/other");
        ChainHarness.Git(w.H.Repo, "checkout", "main");
        FakeExecutable.Write(Path.Combine(w.H.Repo, ".git", "hooks", "prepare-commit-msg"), "#!/bin/sh\nexit 1\n");
        DescribeStoppedPhase(w, "prfactory/other", other);

        await BaseWipTick(w, 3);

        Assert.Single(w.H.Server.BaseConflicts);
        Assert.DoesNotContain(w.H.Logs, line => line.Contains("deferred", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_agent_finishes_its_rebase_with_the_job_environment_and_stores_no_resolution()
    {
        using var w = Work.Create();
        var cache = StoreResolution(w);
        await w.Ticks();
        var (lead, _) = w.H.StartOne();
        var environment = new Dictionary<string, string?>();
        UnattendedGit.Apply(environment, lead.Options);
        Assert.Equal("true", environment["GIT_EDITOR"]);
        Assert.Equal("true", environment["GIT_SEQUENCE_EDITOR"]);

        Git(["rebase", w.B]);
        Assert.Equal("base.txt", ChainHarness.Git(lead.Cwd!, "diff", "--name-only", "--diff-filter=U"));
        File.WriteAllText(Path.Combine(lead.Cwd!, "base.txt"), "resolved by the agent");
        ChainHarness.Git(lead.Cwd!, "add", "base.txt");
        Git(["rebase", "--continue"]);

        Assert.False(Directory.Exists(ChainHarness.Git(lead.Cwd!, "rev-parse", "--path-format=absolute", "--git-path", "rebase-merge")));
        Assert.Equal(cache, RerereCache(w));

        // Git as the agent runs it: only the job environment says which editor and which rerere.
        void Git(string[] args)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = lead.Cwd!, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var (name, value) in environment) { start.Environment[name] = value; }
            (start.Environment["GIT_COMMITTER_NAME"], start.Environment["GIT_COMMITTER_EMAIL"]) = ("Test", "test@localhost");
            foreach (var arg in args) { start.ArgumentList.Add(arg); }
            using var process = System.Diagnostics.Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
        }
    }

    [Fact]
    public async Task A_resolution_that_its_agent_calls_failed_is_not_published_and_keeps_the_reason()
    {
        using var w = Work.Create();
        const string Text = "I stopped.\n\n```conflict-result\n{\"outcome\": \"failed\", \"reason\": \"The rule is not clear.\"}\n```";
        var refs = w.RemoteRefs();
        await w.Ticks();
        var (lead, run) = w.H.StartOne();
        Work.TryGit(lead.Cwd!, "rebase", w.B);
        Assert.True(w.H.Store.Complete(run, Text));
        await w.Ticks(2);

        AssertCompletedWithoutPublication(w, Text, refs);
    }

    const string Draft = "prfactory/draft";

    /// <summary>The claim and the context of the publish task, with a draft branch at <paramref name="draftHead"/>.</summary>
    static void DescribePublish(Work w, string draftHead)
    {
        ChainHarness.Git(w.H.Repo, "push", "origin", draftHead + ":refs/heads/" + Draft);
        w.Item.PublishBranch = Draft;
        w.Item.Continuation = new("prfactory/resolved", w.R);
        w.Item.BaseSnapshot = new("main", w.B);
        w.Item.ContextJson = $$"""
            {
              "kind": "conflict-publish", "version": 1, "stoppedWorkItemId": "{{Guid.NewGuid()}}",
              "repositoryId": "{{w.Item.RepositoryId}}", "round": 1, "baseBranch": "main", "baseCommitSha": "{{w.B}}",
              "startCommitSha": "{{w.S}}", "resolvedBranch": "prfactory/resolved", "resolvedCommitSha": "{{w.R}}",
              "publishBranch": "{{Draft}}",
              "workspaceContinuity": {
                "continuation": { "branch": "prfactory/resolved", "commitSha": "{{w.R}}" },
                "baseSnapshot": { "branch": "main", "commitSha": "{{w.B}}" }
              }
            }
            """;
    }

    static void AssertPublished(Work w)
    {
        Assert.Equal(w.R, w.H.RemoteHead(Draft));
        var completion = Assert.Single(w.H.Server.Completions);
        Assert.Equal(Draft, completion.GetProperty("resultBranch").GetString());
        Assert.Equal(w.R, completion.GetProperty("resultCommitSha").GetString());
        Assert.True(completion.GetProperty("publication").GetProperty("verified").GetBoolean());
        Assert.Empty(w.H.Server.Failures);
        Assert.Empty(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("behind start")]
    public async Task A_publish_task_moves_the_draft_branch_to_the_resolved_commit_without_an_agent(string head)
    {
        using var w = Work.Create();
        DescribePublish(w, head == "start" ? w.S : w.H.BaseSha);

        await w.Ticks(2);

        AssertPublished(w);
    }

    [Fact]
    public async Task A_publish_task_leaves_a_changed_draft_branch_and_fails_one_time()
    {
        using var w = Work.Create();
        DescribePublish(w, w.C);
        var refs = w.RemoteRefs();

        await w.Ticks(3);

        w.ErrorOfTheOneFailure();
        Assert.Equal(refs, w.RemoteRefs());
        Assert.Empty(w.H.Server.Completions);
        Assert.Empty(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
    }

    [Fact]
    public async Task A_restart_after_the_publish_push_completes_without_a_second_push()
    {
        using var w = Work.Create();
        DescribePublish(w, w.S);
        using var scratch = new TempStateDir();
        var pushes = scratch.File("pushes");
        FakeExecutable.Write(Path.Combine(w.H.Remote, "hooks", "post-receive"), $"#!/bin/sh\necho push >> '{pushes}'\n");
        w.H.Checkpoints = new DurabilityCheckpoints(point =>
        {
            if (point == "publication.after-push") { throw new IOException("injected"); }
        });
        await w.Ticks();
        Assert.Equal(w.R, w.H.RemoteHead(Draft));
        Assert.Empty(w.H.Server.Completions);

        w.H.Checkpoints = null;
        await w.Ticks(2);

        Assert.Single(File.ReadAllLines(pushes));
        AssertPublished(w);
    }

    [Fact]
    public async Task An_approved_resolution_restarts_the_phase_from_the_resolved_commit_without_a_conflict()
    {
        using var w = Work.Create();
        var item = w.Item;
        w.H.Server.BaseWipSupported = true;
        item.Type = "Implementation";
        item.ContextJson = null;
        item.BaseSnapshot = new("main", w.H.BaseSha);
        await BaseWipTick(w);
        Assert.Single(w.H.Server.BaseConflicts);
        w.H.Server.Status = 5;
        await BaseWipTick(w, 2);

        Offer(Work.Resolution);
        await BaseWipTick(w);
        var (lead, run) = w.H.StartOne();
        var head = w.Merge(lead.Cwd!);
        var resolvedBranch = w.Publish;
        Assert.True(w.H.Store.Complete(run, "resolved"));
        await BaseWipTick(w);
        Assert.Equal(head, w.H.RemoteHead(resolvedBranch));

        Offer(Work.Review);
        item.Continuation = new(resolvedBranch, head);
        item.ContextJson = item.ContextJson!.Replace(w.R, head, StringComparison.Ordinal).Replace("prfactory/resolved", resolvedBranch, StringComparison.Ordinal);
        await BaseWipTick(w);
        var (review, reviewRun) = w.H.StartOne();
        Assert.Equal(head, ChainHarness.Git(review.Cwd!, "rev-parse", "HEAD"));
        Assert.True(w.H.Store.Complete(reviewRun, "approved"));
        await BaseWipTick(w);

        Offer(Work.Resolution);
        (item.Type, item.ContextJson, item.Continuation, item.BaseSnapshot) = ("Implementation", null, new(resolvedBranch, head), new("main", w.B));
        await BaseWipTick(w);
        var (restarted, _) = w.H.StartOne();

        Assert.Equal(head, ChainHarness.Git(restarted.Cwd!, "rev-parse", "HEAD"));
        Assert.NotEqual(3, w.H.Server.RepositoryResults.Last().GetProperty("refreshAction").GetInt32());
        Assert.Single(w.H.Server.BaseConflicts);

        // A new work item on the same connection.
        void Offer(string type)
        {
            item.Id = Guid.NewGuid();
            item.LeaseToken = Guid.NewGuid();
            item.PublishBranch = "prfactory/" + item.Id;
            w.Describe(type);
            w.H.Server.Requeue();
        }
    }
}
