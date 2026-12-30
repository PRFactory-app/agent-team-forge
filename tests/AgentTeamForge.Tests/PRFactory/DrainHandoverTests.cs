using System.Net;
using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Features.Sessions;
using AgentTeamForge.Host.Features.Drain;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary><c>atf drain</c> over the real stores, Git with a bare remote and the connector adapter.</summary>
public sealed class DrainHandoverTests
{
    static readonly BoundPrincipal Operator = new("operator", "local", "operator-lead");
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The daemon side of a drain over the stores of a harness, and the command connected to it.</summary>
    sealed class Rig : IAsyncDisposable
    {
        readonly TempStateDir dir = new();
        readonly ChainHarness h;

        public Rig(ChainHarness h, TimeSpan? totalLimit = null, TimeProvider? clock = null)
        {
            this.h = h;
            State = StateDirectory.Open(dir.Path);
            var backends = new BackendCatalog().Register("codex", () => new ScriptedBackend(_ => []));
            var connector = new StopAgent(h.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), backends, executionStopped: Stopped);
            var local = new StopAgent(h.Store, Operator, backends, executionStopped: Stopped);
            Drain = new MachineDrain(new MachineWork(h.Database), h.Teams, h.HumanWaits, h.Store.GetJob,
                () => PRFactoryConnection.IntakeIsOff(State), () => new Pause(), () => { },
                job =>
                {
                    StopCalls.Add((job.JobId, h.Teams.StoppedByDrain(job.JobId)));
                    return (job.Principal == "prfactory" ? connector : local).CancelAndClose(job.JobId);
                },
                Stopped, () => new DrainConnection(ChainServer.Url, () => h.Adapter(baseWip: true)),
                () => ChainServer.Url, h.Authority.MayLaunch, Log, totalLimit, clock);
        }

        public StateDirectory State { get; }
        public MachineDrain Drain { get; }
        public List<(string Job, bool Marked)> StopCalls { get; } = [];
        public List<string> Messages { get; } = [];
        public int DaemonStops { get; private set; }
        public int Handovers { get; private set; }
        bool running = true;

        bool Stopped(string id) => h.Store.GetJob(id)?.Status is not (JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation);
        void Log(string line) { lock (Messages) { Messages.Add(line); } }

        public Task TickAsync() => Drain.TickAsync(
            (intake, ct) => h.Adapter(baseWip: true).TickAsync(h.MachineId, ct, intake), true, Ct);

        public async Task<(int Exit, string Out, string Err)> CommandAsync(int? seconds, TimeProvider? clock = null)
        {
            var options = new Dictionary<string, string> { ["state-dir"] = State.Path };
            if (seconds is { } limit) { options["timeout-seconds"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture); }
            var output = new StringWriter();
            var error = new StringWriter();
            var exit = await DrainCommand.RunAsync(options, (_, _) => new DrainPorts(
                (request, _) =>
                {
                    if (request.Op == IpcProtocol.DrainHandover) { Handovers++; }
                    return Task.FromResult(Drain.Handle(request));
                },
                () => running,
                _ => { DaemonStops++; running = false; return 0; },
                (_, _) => Task.FromResult(new DrainInspection(0, new DrainState(DrainState.Waiting, null, true,
                    [.. MachineDrain.Snapshot(new MachineWork(h.Database), h.Teams, h.HumanWaits, h.Store.GetJob, ChainServer.Url, null)
                        .Select(e => e.Work)]))),
                (_, ct) => Task.Delay(20, ct), clock ?? TimeProvider.System), output, error, Ct);
            return (exit, output.ToString(), error.ToString());
        }

        /// <summary>Takes the intake file as the command does, and runs one handover to phase done.</summary>
        public async Task<DrainState> HandOverAsync()
        {
            PRFactoryConnection.TurnIntakeOff(State);
            var run = Guid.NewGuid().ToString("D");
            Drain.Handover(run);
            return await Bounded.Until(async () =>
            {
                await Task.Yield();
                var state = Drain.Status(run);
                return state.Phase == DrainState.Done ? state : null;
            }, "the drain run to end: " + string.Join('\n', Messages));
        }

        public async ValueTask DisposeAsync()
        {
            await Drain.StopAsync();
            Drain.Dispose();
            dir.Dispose();
        }

        sealed class Pause : IDisposable { public void Dispose() { } }
    }

    static PRFactoryWorkItem Item(string type = "Implementation", bool team = false) => new()
    {
        Id = Guid.NewGuid(),
        TicketKey = "PRF-42",
        Type = type,
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        AttemptCount = 1,
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Work",
        TeamPlan = team ? new PRFactoryTeamPlan
        {
            MaxConcurrentChildren = 1,
            Members = [new PRFactoryTeamMember { Name = "worker", Role = "Implementer", Order = 1 }]
        } : null
    };

    /// <summary>A second ticket of the same repository mapping.</summary>
    static PRFactoryWorkItem Offer(ChainHarness h)
    {
        var item = Item();
        // A key of its own: the WIP branch has the ticket key in its name.
        item.TicketKey = "PRF-43";
        item.RepositoryId = h.Server.Item.RepositoryId;
        return h.Server.Second = item;
    }

    static ChainHarness Harness(PRFactoryWorkItem? item = null)
    {
        var h = new ChainHarness(item ?? Item());
        h.Server.BaseWipSupported = true;
        h.Server.ReleaseRequeues = true;
        return h;
    }

    static Task Tick(ChainHarness h) => h.Adapter(baseWip: true).TickAsync(h.MachineId, Ct);
    static WorkspaceSnapshot Workspace(ChainHarness h) => h.Workspaces.Get($"{ChainServer.Url}|{h.Server.Item.Id:D}")!;
    static string Status(ChainHarness h, string jobId) => h.Store.GetJob(jobId)!.Status;

    static async Task<(JobRecord Job, RunRef Run)> RunningTurn(ChainHarness h)
    {
        await Tick(h);
        return h.StartOne();
    }

    static string Show(ChainHarness h, string commit, string file) => ChainHarness.Git(h.Remote, "show", commit + ":" + file);
    static string Wip(ChainHarness h) => Wip(Assert.Single(h.Server.Releases));
    static string Wip(JsonElement release) => release.GetProperty("verifiedWipSha").GetString()!;

    [Fact]
    public async Task Drain_claims_nothing_while_the_running_ticket_completes_and_returns_0()
    {
        using var h = Harness();
        h.Server.ReleaseRequeues = false;
        var (_, run) = await RunningTurn(h);
        Offer(h);
        await using var rig = new Rig(h);

        var command = rig.CommandAsync(null);
        await Bounded.Until(() => PRFactoryConnection.IntakeIsOff(rig.State), "the intake to go off");
        await rig.TickAsync();
        Assert.False(command.IsCompleted);
        ChainHarness.Commit(Workspace(h).LeadPath, "work.txt", "done");
        Assert.True(h.Store.Complete(run, "done"));
        await Bounded.Until<object>(async () =>
        {
            await rig.TickAsync();
            return command.IsCompleted ? command : null;
        }, "the command to end");

        var (exit, _, error) = await command;
        Assert.True(exit == 0, error);
        Assert.Single(h.Server.ClaimBodies);
        Assert.Null(h.Server.SecondAcceptedJobId);
        Assert.Single(h.Server.Completions);
        Assert.Empty(h.Server.Releases);
        Assert.Empty(h.Server.Failures);
        Assert.Equal(1, rig.DaemonStops);
    }

    [Fact]
    public async Task Ticket_at_the_limit_is_released_and_a_second_machine_claims_it_at_once()
    {
        using var h = Harness();
        var (lead, _) = await RunningTurn(h);
        ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");
        using var b = new ChainHarness(h);
        var clock = new ManualTimeProvider();
        await using var rig = new Rig(h);

        var command = rig.CommandAsync(60, clock);
        await Bounded.Until(() => PRFactoryConnection.IntakeIsOff(rig.State), "the intake to go off");
        await Task.Delay(200, Ct);
        Assert.Empty(h.Server.Releases);
        Assert.Equal(0, rig.Handovers);
        clock.Advance(TimeSpan.FromSeconds(60));
        var (exit, _, error) = await command.WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.True(exit == 0, error + string.Join('\n', rig.Messages));
        var release = Assert.Single(h.Server.Releases);
        Assert.Equal("machine-drain", release.GetProperty("reason").GetString());
        Assert.Equal(h.MachineId, release.GetProperty("machineId").GetGuid());
        // The first report is the one of the claim; the drain adds one.
        var report = Assert.Single(h.Server.WipReports,
            r => r.GetProperty("publicationId").GetString()!.EndsWith(":atf-drain", StringComparison.Ordinal));
        var head = report.GetProperty("headSha").GetString()!;
        Assert.Equal($"{h.Server.Item.Id:D}:{head}:atf-drain", report.GetProperty("publicationId").GetString());
        Assert.Equal(head, release.GetProperty("verifiedWipSha").GetString());
        await Tick(b);
        Assert.Equal(b.MachineId, h.Server.Owner);
    }

    [Fact]
    public async Task After_atf_start_the_drained_machine_claims_the_ticket_again_from_the_WIP_commit()
    {
        using var h = Harness();
        var (lead, _) = await RunningTurn(h);
        File.WriteAllText(Path.Combine(lead.Cwd!, "work.txt"), "unfinished");
        var oldWorkspace = Workspace(h).Root;
        await using (var rig = new Rig(h))
        {
            var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);
            Assert.True(exit == 0, error + string.Join('\n', rig.Messages));
        }

        await Tick(h);

        Assert.Equal(h.MachineId, h.Server.Owner);
        var workspace = Workspace(h);
        Assert.NotEqual(oldWorkspace, workspace.Root);
        Assert.Equal(Wip(h), workspace.StartingSha);
        Assert.Equal("unfinished", File.ReadAllText(Path.Combine(workspace.LeadPath, "work.txt")));
        var (job, _) = h.StartOne();
        Assert.NotEqual(lead.JobId, job.JobId);
    }

    [Fact]
    public async Task A_second_drain_of_a_reclaimed_ticket_releases_it_again()
    {
        using var h = Harness();
        await RunningTurn(h);
        await using (var rig = new Rig(h))
        {
            var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);
            Assert.True(exit == 0, error + string.Join('\n', rig.Messages));
        }
        var first = Workspace(h).Root;
        // No new commit: the second handover has the same head, so only the new lease and workspace separate the runs.
        await RunningTurn(h);
        Assert.NotEqual(first, Workspace(h).Root);
        await using (var rig = new Rig(h))
        {
            var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);
            Assert.True(exit == 0, error + string.Join('\n', rig.Messages));
        }

        Assert.Equal(2, h.Server.Releases.Count);
        foreach (var field in new[] { "releaseId", "leaseToken", "atfJobId" })
        {
            Assert.NotEqual(h.Server.Releases[0].GetProperty(field).GetString(), h.Server.Releases[1].GetProperty(field).GetString());
        }
        await Tick(h);
        Assert.Equal(Wip(h.Server.Releases[1]), Workspace(h).StartingSha);
    }

    [Fact]
    public async Task A_completed_ticket_that_is_offered_again_stays_skipped()
    {
        using var h = Harness();
        var (_, run) = await RunningTurn(h);
        ChainHarness.Commit(Workspace(h).LeadPath, "work.txt", "done");
        Assert.True(h.Store.Complete(run, "done"));
        await Tick(h);
        Assert.Single(h.Server.Completions);
        h.Server.Requeue();

        await Tick(h);

        Assert.Single(h.Server.ClaimBodies);
    }

    [Theory]
    [InlineData("TicketRefinement", "step has no handover")]
    [InlineData("Planning", "has no handover")]
    [InlineData("PlanReview", "has no handover")]
    [InlineData("multi-repository", "multi-repository work has no handover")]
    [InlineData("conflict", "conflict work has no handover")]
    [InlineData("no base-wip-v1", "the server does not support base-wip-v1")]
    public async Task Work_without_handover_support_is_left_with_a_reason(string row, string reason)
    {
        var conflict = row == "conflict" ? ConflictWork.Create() : null;
        using var plain = conflict is null
            ? Harness(Item(row is "multi-repository" or "no base-wip-v1" ? "Implementation" : row)) : null;
        using var disposeConflict = conflict;
        var h = conflict?.H ?? plain!;
        h.Server.ReleaseRequeues = false;
        if (row == "multi-repository") { h.AddSecondary(Guid.NewGuid()); }
        if (row == "no base-wip-v1") { h.Server.BaseWipSupported = false; }
        var client = h.Server.Client();
        await client.SupportsMultiRepoAsync(Ct);
        await h.Adapter(baseWip: conflict is null, client: client).TickAsync(h.MachineId, Ct);
        var (job, _) = h.StartOne();
        var reports = h.Server.WipReports.Count;
        await using var rig = new Rig(h);

        var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.Equal(1, exit);
        var line = Assert.Single(error.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith($"error: ticket PRF-42 (work item {h.Server.Item.Id:D}) is left on this machine: ", line, StringComparison.Ordinal);
        Assert.Contains(reason, line, StringComparison.Ordinal);
        Assert.Equal(1, rig.DaemonStops);
        Assert.Empty(h.Server.Releases);
        Assert.Empty(h.Server.Failures);
        Assert.Equal(reports, h.Server.WipReports.Count);
        Assert.True(h.Teams.StoppedByDrain(job.JobId));
        Assert.Empty(rig.StopCalls);
        Assert.Equal(JobStatus.Running, Status(h, job.JobId));
    }

    [Fact]
    public async Task Second_machine_gets_committed_and_uncommitted_changes_and_completes_the_ticket()
    {
        using var h = Harness();
        var (lead, _) = await RunningTurn(h);
        var path = lead.Cwd!;
        ChainHarness.Commit(path, "keep.txt", "first");
        ChainHarness.Commit(path, "gone.txt", "to delete");
        File.WriteAllText(Path.Combine(path, "keep.txt"), "changed");
        File.Delete(Path.Combine(path, "gone.txt"));
        File.WriteAllText(Path.Combine(path, "staged.txt"), "staged");
        ChainHarness.Git(path, "add", "--", "staged.txt");
        Directory.CreateDirectory(Path.Combine(path, "tests", "fixtures", "node_modules"));
        File.WriteAllText(Path.Combine(path, "tests", "fixtures", "coverage.xml"), "<coverage/>");
        File.WriteAllText(Path.Combine(path, "tests", "fixtures", "node_modules", "a.js"), "a");
        using var b = new ChainHarness(h);
        await using var rig = new Rig(h);

        var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);
        Assert.True(exit == 0, error + string.Join('\n', rig.Messages));
        Directory.Delete(h.WorkspaceRoot, recursive: true);
        await Tick(b);

        var copy = Workspace(b).LeadPath;
        foreach (var (file, content) in new[]
        {
            ("keep.txt", "changed"), ("staged.txt", "staged"), ("tests/fixtures/coverage.xml", "<coverage/>"),
            ("tests/fixtures/node_modules/a.js", "a"), ("base.txt", "base")
        })
        {
            Assert.Equal(content, File.ReadAllText(Path.Combine(copy, file)));
        }
        Assert.False(File.Exists(Path.Combine(copy, "gone.txt")));
        Assert.Single(b.RunQueued(_ => { }));
        await Tick(b);
        Assert.Single(h.Server.Completions);
        Assert.Empty(h.Server.Failures);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Limit_0_stops_a_running_turn_and_releases_the_ticket(bool savedSession)
    {
        using var h = Harness();
        await Tick(h);
        var claim = h.Store.BeginNextAttempt()!;
        if (savedSession)
        {
            h.Store.RecordSession(new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "session-1");
        }
        await using var rig = new Rig(h);

        var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.True(exit == 0, error + string.Join('\n', rig.Messages));
        Assert.Equal((claim.Job.JobId, true), Assert.Single(rig.StopCalls));
        Assert.Equal(JobStatus.Cancelled, Status(h, claim.Job.JobId));
        Assert.Single(h.Server.Releases);
    }

    [Theory]
    [InlineData("lead uncommitted", null)]
    [InlineData("child uncommitted", null)]
    [InlineData("child commit", null)]
    [InlineData("lead staged then restored", null)]
    [InlineData("child staged addition then removed", null)]
    [InlineData("conflict", "clash.txt")]
    [InlineData("nested repository", "nested")]
    [InlineData("index lock", "index.lock")]
    [InlineData("open merge", "MERGE_HEAD")]
    public async Task Unfinished_lead_and_child_work_is_in_the_WIP_branch_or_the_ticket_and_files_stay(string row, string? left)
    {
        using var h = Harness(Item(team: true));
        await Tick(h);
        h.RunQueued(_ => { });
        var workspace = Workspace(h);
        var lead = workspace.LeadPath;
        var child = Assert.Single(workspace.Members).Path;
        var commit = "";
        switch (row)
        {
            case "lead uncommitted": File.WriteAllText(Path.Combine(lead, "lead.txt"), "lead"); break;
            case "child uncommitted": File.WriteAllText(Path.Combine(child, "child.txt"), "child"); break;
            case "child commit": commit = ChainHarness.Commit(child, "child.txt", "child"); break;
            case "lead staged then restored":
                File.WriteAllText(Path.Combine(lead, "base.txt"), "staged");
                ChainHarness.Git(lead, "add", "--", "base.txt");
                ChainHarness.Git(lead, "restore", "--source=HEAD", "--worktree", "--", "base.txt");
                break;
            case "child staged addition then removed":
                File.WriteAllText(Path.Combine(child, "added.txt"), "staged");
                ChainHarness.Git(child, "add", "--", "added.txt");
                File.Delete(Path.Combine(child, "added.txt"));
                break;
            case "conflict":
                ChainHarness.Commit(lead, "clash.txt", "lead");
                ChainHarness.Commit(child, "clash.txt", "child");
                break;
            case "index lock":
            case "open merge":
                File.WriteAllText(Path.Combine(lead, "lead.txt"), "lead");
                var gitDir = Path.GetFullPath(ChainHarness.Git(lead, "rev-parse", "--git-dir"), lead);
                File.WriteAllText(Path.Combine(gitDir, left!), row == "open merge" ? h.BaseSha + "\n" : "");
                break;
            default:
                var nested = Directory.CreateDirectory(Path.Combine(lead, "nested")).FullName;
                ChainHarness.Git(nested, "init", "-b", "main");
                File.WriteAllText(Path.Combine(nested, "inner.txt"), "inner");
                break;
        }
        await using var rig = new Rig(h);

        var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);

        if (left is null)
        {
            Assert.True(exit == 0, error + string.Join('\n', rig.Messages));
            var wip = Wip(h);
            if (row.Contains("staged", StringComparison.Ordinal))
            {
                // The history has the staged version, and the tip has the version of the working copy.
                var path = row.StartsWith("lead", StringComparison.Ordinal) ? "base.txt" : "added.txt";
                Assert.Contains(ChainHarness.Git(h.Remote, "rev-list", wip).Split('\n'), c =>
                    ChainHarness.Git(h.Remote, "ls-tree", "--name-only", c, "--", path).Length > 0 && Show(h, c, path) == "staged");
                if (path == "base.txt") { Assert.Equal("base", Show(h, wip, path)); }
                else { Assert.Empty(ChainHarness.Git(h.Remote, "ls-tree", "--name-only", wip, "--", path)); }
                return;
            }
            var file = row.StartsWith("lead", StringComparison.Ordinal) ? "lead" : "child";
            Assert.Equal(file, Show(h, wip, file + ".txt"));
            if (commit.Length > 0) { ChainHarness.Git(h.Remote, "merge-base", "--is-ancestor", commit, wip); }
            return;
        }
        Assert.Equal(1, exit);
        Assert.Contains(left, error, StringComparison.Ordinal);
        Assert.Empty(h.Server.Releases);
        if (row == "conflict")
        {
            Assert.Equal("lead", File.ReadAllText(Path.Combine(lead, "clash.txt")));
            Assert.Equal("child", File.ReadAllText(Path.Combine(child, "clash.txt")));
        }
        else if (row is "index lock" or "open merge")
        {
            Assert.Equal("lead", File.ReadAllText(Path.Combine(lead, "lead.txt")));
        }
        else
        {
            Assert.Equal("inner", File.ReadAllText(Path.Combine(lead, "nested", "inner.txt")));
        }
    }

    /// <summary>A finished job that a managed child session of <paramref name="root"/> started, in its own worktree.</summary>
    static (JobRecord Job, LeadSessionInfo Session) Nested(ChainHarness h, string root, int depth, bool commit)
    {
        var folder = Workspace(h).LeadPath;
        var sessions = new LeadSessionStore(h.Database);
        var session = sessions.Start(folder, "managed-child:" + root);
        var branch = "nested-" + depth + "-" + Guid.NewGuid().ToString("N")[..6];
        var path = Path.Combine(h.WorkspaceRoot, branch);
        ChainHarness.Git(folder, "worktree", "add", "-b", branch, path);
        var accepted = h.Store.AcceptOrGet(new NewJob(Operator.Principal, Operator.Team, "nested" + depth, "submit_job",
            branch, branch, "work", "")
        {
            Backend = "codex",
            Cwd = path,
            WorktreePath = path,
            WorktreeBranch = branch,
            WorktreeCommonDir = JobWorktree.CommonDir(path),
            LeadSessionId = session.SessionId
        }, 64);
        var acceptedJob = Assert.IsType<Accepted>(accepted.Value).Job;
        h.RunQueued(_ => { });
        if (commit) { ChainHarness.Commit(path, "nested.txt", "nested"); }
        else { File.WriteAllText(Path.Combine(path, "nested.txt"), "nested"); }
        return (h.Store.GetJob(acceptedJob.JobId)!, session);
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, false, true)]
    [InlineData(1, true, false)]
    [InlineData(1, true, true)]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    public async Task Unfinished_managed_descendant_keeps_the_ticket(int depth, bool closed, bool commit)
    {
        using var h = Harness();
        var (lead, run) = await RunningTurn(h);
        Assert.True(h.Store.Complete(run, "done"));
        var (job, session) = Nested(h, lead.JobId, 1, commit: depth == 1 && commit);
        if (depth == 1 && !commit) { Assert.True(File.Exists(Path.Combine(job.WorktreePath!, "nested.txt"))); }
        var target = (Job: job, Session: session);
        if (depth == 2)
        {
            // The first level is clean; the second level has the unfinished work.
            File.Delete(Path.Combine(job.WorktreePath!, "nested.txt"));
            target = Nested(h, job.JobId, 2, commit);
        }
        if (closed) { Assert.True(new LeadSessionStore(h.Database).Close(target.Session.SessionId, Workspace(h).LeadPath)); }
        await using var rig = new Rig(h);

        var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.Equal(1, exit);
        Assert.Contains(target.Job.JobId, error, StringComparison.Ordinal);
        Assert.Contains(target.Job.WorktreePath!, error, StringComparison.Ordinal);
        Assert.DoesNotContain("local job", error, StringComparison.Ordinal);
        Assert.Empty(h.Server.Releases);
    }

    [Fact]
    public async Task Unmerged_branch_of_a_removed_descendant_checkout_keeps_the_ticket()
    {
        using var h = Harness();
        var (lead, run) = await RunningTurn(h);
        Assert.True(h.Store.Complete(run, "done"));
        var (job, _) = Nested(h, lead.JobId, 1, commit: true);
        ChainHarness.Git(Workspace(h).LeadPath, "worktree", "remove", job.WorktreePath!);
        await using var rig = new Rig(h);

        var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.Equal(1, exit);
        Assert.Contains(job.JobId, error, StringComparison.Ordinal);
        Assert.Contains(job.WorktreePath!, error, StringComparison.Ordinal);
        Assert.Empty(h.Server.Releases);
    }

    [Fact]
    public async Task Nested_jobs_from_before_the_upgrade_are_found_after_their_team_closed()
    {
        using var h = Harness();
        var (lead, run) = await RunningTurn(h);
        Assert.True(h.Store.Complete(run, "done"));
        var (job, session) = Nested(h, lead.JobId, 1, commit: false);
        Assert.True(new LeadSessionStore(h.Database).Close(session.SessionId, Workspace(h).LeadPath));
        using (var connection = h.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM events WHERE kind LIKE 'managed_root:%'";
            command.ExecuteNonQuery();
        }
        await using var rig = new Rig(h);

        var (exit, _, error) = await rig.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.Equal(1, exit);
        Assert.Contains(job.JobId, error, StringComparison.Ordinal);
        Assert.Contains(job.WorktreePath!, error, StringComparison.Ordinal);
        Assert.DoesNotContain("local job", error, StringComparison.Ordinal);
        Assert.Empty(h.Server.Releases);
    }

    [Theory]
    [InlineData("hanging push")]
    [InlineData("hanging server")]
    [InlineData("409")]
    [InlineData("422")]
    [InlineData("rejected token")]
    public async Task Hanging_remote_or_refusing_server_ends_at_the_total_limit_and_other_tickets_are_released(string row)
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var h = Harness();
        h.Server.ReleaseRequeues = false;
        var second = Offer(h);
        await Tick(h);
        await Tick(h);
        h.RunQueued(_ => { });
        Assert.True(h.Teams.Pending(ChainServer.Url).Count == 2, "after the ticks: " + string.Join('\n', h.Logs));
        var first = h.Server.Item.Id;
        var path = Workspace(h).LeadPath;
        ChainHarness.Commit(path, "work.txt", "first");
        var marker = Path.Combine(h.WorkspaceRoot, "hook-ran");
        using var release = new ManualResetEventSlim();
        if (row == "hanging push")
        {
            // The hook hangs for the first ticket only, and writes its process id.
            var hooks = Directory.CreateDirectory(Path.Combine(h.WorkspaceRoot, "hooks")).FullName;
            FakeExecutable.Write(Path.Combine(hooks, "pre-push"),
                $"#!/bin/sh\ncase \"$(pwd)\" in \"{path}\") echo $$ > \"{marker}\"; exec sleep 600;; esac\nexit 0\n");
            ChainHarness.Git(path, "config", "core.hooksPath", hooks);
            // The setting is shared by the worktrees of the repository; the case above selects the first ticket.
        }
        h.Server.Intercept = request =>
        {
            var url = request.RequestUri!.AbsolutePath;
            if (!url.Contains("/release/", StringComparison.Ordinal) || !url.Contains(first.ToString("D"), StringComparison.Ordinal))
            {
                return null;
            }
            if (row == "409") { return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"error\":\"release refused\"}") }; }
            if (row == "422") { return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"error\":\"release refused\"}") }; }
            if (row == "rejected token") { return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"error\":\"token revoked\"}") }; }
            return null;
        };
        if (row == "hanging server")
        {
            h.Server.Hang = request => request.RequestUri!.AbsolutePath.Contains("/release/", StringComparison.Ordinal)
                && request.RequestUri.AbsolutePath.Contains(first.ToString("D"), StringComparison.Ordinal);
        }
        await using var rig = new Rig(h, totalLimit: TimeSpan.FromSeconds(8));

        var state = await rig.HandOverAsync().WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.True(state.Work.Count == 1, $"work={state.Work.Count} claims={h.Server.ClaimBodies.Count} releases={h.Server.Releases.Count} pending={h.Teams.Pending(ChainServer.Url).Count}\n" + string.Join('\n', rig.Messages.Concat(h.Logs)));
        var item = state.Work[0];
        Assert.Equal(first.ToString("D"), item.Id);
        Assert.Contains(row.StartsWith("hanging", StringComparison.Ordinal) ? "total limit" : row == "rejected token" ? "token" : "release refused", item.Reason, StringComparison.Ordinal);
        // A refused or unanswered release is not recorded, so this one is the release of the second ticket.
        Assert.Single(h.Server.Releases);
        Assert.Equal("completed", h.Teams.Get(ChainServer.Url, second.Id)!.State);
        Assert.DoesNotContain("fake-token", item.Reason + string.Join('\n', rig.Messages), StringComparison.Ordinal);
        if (row == "hanging push")
        {
            var pid = int.Parse(File.ReadAllText(marker).Trim(), System.Globalization.CultureInfo.InvariantCulture);
            await Bounded.Until(() => !File.Exists($"/proc/{pid}/stat") || File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ", StringComparison.Ordinal),
                "the hanging push to end");
        }
    }

    [Theory]
    [InlineData("same daemon")]
    [InlineData("daemon restart")]
    [InlineData("conflict work")]
    [InlineData("earlier revive")]
    public async Task Stopped_turn_continues_in_its_session_after_a_failed_handover_and_reports_no_failure(string row)
    {
        var conflict = row == "conflict work" ? ConflictWork.Create() : null;
        using var plain = conflict is null ? Harness() : null;
        using var disposeConflict = conflict;
        var h = conflict?.H ?? plain!;
        h.Server.ReleaseRequeues = false;
        if (conflict is null)
        {
            h.Server.Intercept = request => request.RequestUri!.AbsolutePath.Contains("/release/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"error\":\"no\"}") } : null;
        }
        await h.Adapter(baseWip: conflict is null).TickAsync(h.MachineId, Ct);
        var (job, _) = h.StartOne();
        if (row == "earlier revive")
        {
            Assert.Contains(job.JobId, h.Store.QuarantineUncertainAttempts());
            Assert.True(h.Store.FailUnattached(job.JobId));
            await Tick(h);
            (job, _) = h.StartOne();
        }
        await using (var rig = new Rig(h))
        {
            if (conflict is null)
            {
                var state = await rig.HandOverAsync().WaitAsync(Bounded.ScenarioDeadline, Ct);
                Assert.Single(state.Work);
            }
            else
            {
                // The state of a daemon that ended with a marked turn.
                h.Teams.MarkDrainStop(job.JobId);
                Assert.Contains(job.JobId, h.Store.QuarantineUncertainAttempts());
                Assert.True(h.Store.FailUnattached(job.JobId));
            }
        }
        if (row == "daemon restart")
        {
            h.Store.QuarantineUncertainAttempts();
        }

        for (var i = 0; i < 3; i++) { await h.Adapter(baseWip: conflict is null).TickAsync(h.MachineId, Ct); }

        var resumed = h.Teams.MemberJobs(ChainServer.Url, h.Server.Item.Id)
            .Select(h.Store.GetJob).Where(j => j!.IdempotencyKey == "prf-drain:" + job.JobId).ToList();
        var follow = Assert.Single(resumed)!;
        Assert.Equal(job.JobId, follow.ParentJobId);
        Assert.Empty(h.Server.Failures);
    }

    [Fact]
    public async Task Stopped_turn_without_a_session_is_held_after_a_restart_and_reports_no_failure()
    {
        using var h = Harness();
        h.Server.ReleaseRequeues = false;
        var refuse = true;
        h.Server.Intercept = request => refuse && request.RequestUri!.AbsolutePath.Contains("/release/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"error\":\"no\"}") } : null;
        await Tick(h);
        var claim = h.Store.BeginNextAttempt()!;
        await using (var rig = new Rig(h))
        {
            Assert.Single((await rig.HandOverAsync()).Work);
        }
        var file = Path.Combine(Workspace(h).LeadPath, "base.txt");
        h.Store.QuarantineUncertainAttempts();

        for (var i = 0; i < 3; i++) { await Tick(h); }

        Assert.Empty(h.Server.Failures);
        Assert.Equal([claim.Job.JobId], h.Teams.MemberJobs(ChainServer.Url, h.Server.Item.Id));
        Assert.True(File.Exists(file));
        refuse = false;
        await using var second = new Rig(h);
        var (exit, _, error) = await second.CommandAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);
        Assert.True(exit == 0, error + string.Join('\n', second.Messages));
        Assert.Single(h.Server.Releases);
    }

    [Fact]
    public async Task Child_commit_after_a_failed_handover_still_integrates()
    {
        using var h = Harness(Item(team: true));
        h.Server.ReleaseRequeues = false;
        h.Server.Intercept = request => request.RequestUri!.AbsolutePath.Contains("/release/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"error\":\"no\"}") } : null;
        await Tick(h);
        h.RunQueued(_ => { });
        var workspace = Workspace(h);
        var member = Assert.Single(workspace.Members);
        var first = ChainHarness.Commit(member.Path, "one.txt", "one");
        await using (var rig = new Rig(h))
        {
            Assert.Single((await rig.HandOverAsync()).Work);
        }
        Assert.Null(new PRFactoryWorkspaceStore(h.Database).Integration(workspace.Key, member.Order));
        var next = ChainHarness.Commit(member.Path, "two.txt", "two");

        await new PRFactoryWorkspace(h.Workspaces).IntegrateChildrenAsync(Workspace(h));

        ChainHarness.Git(workspace.LeadPath, "merge-base", "--is-ancestor", first, "HEAD");
        ChainHarness.Git(workspace.LeadPath, "merge-base", "--is-ancestor", next, "HEAD");
        Assert.Empty(h.Server.Failures);
    }

    [Fact]
    public async Task Second_run_waits_for_the_older_run_and_releases_the_ticket_one_time()
    {
        using var h = Harness();
        h.Server.ReleaseRequeues = false;
        var (job, _) = await RunningTurn(h);
        ChainHarness.Commit(job.Cwd!, "work.txt", "work");
        using var publish = new ManualResetEventSlim();
        var reached = false;
        h.Server.Intercept = request =>
        {
            if (!reached && request.RequestUri!.AbsolutePath.EndsWith("/wip-publication", StringComparison.Ordinal))
            {
                reached = true;
                publish.Wait(Bounded.ScenarioDeadline, Ct);
            }
            return null;
        };
        await using var rig = new Rig(h);
        PRFactoryConnection.TurnIntakeOff(rig.State);
        rig.Drain.Handover(Guid.NewGuid().ToString("D"));
        await Bounded.Until(() => reached, "the publish step: " + string.Join('\n', rig.Messages));

        var second = Guid.NewGuid().ToString("D");
        rig.Drain.Handover(second);
        publish.Set();
        await Bounded.Until(() => rig.Drain.Status(second).Phase == DrainState.Done, "the second run");

        Assert.Empty(rig.Drain.Status(second).Work);
        Assert.Single(h.Server.Releases);
    }

    [Fact]
    public async Task Lost_lease_completes_the_step_and_continues_the_work()
    {
        using var h = Harness();
        h.Server.ReleaseRequeues = false;
        var (job, _) = await RunningTurn(h);
        Offer(h);
        ChainHarness.Commit(job.Cwd!, "work.txt", "work");
        using var push = new ManualResetEventSlim();
        var reached = false;
        h.Server.Intercept = request =>
        {
            // The WIP report is the last call of the publish step: the lease is lost while it runs.
            if (request.RequestUri!.AbsolutePath.EndsWith("/wip-publication", StringComparison.Ordinal))
            {
                reached = true;
                push.Wait(Bounded.ScenarioDeadline, Ct);
            }
            return null;
        };
        var clock = new ManualTimeProvider();
        await using var rig = new Rig(h, clock: clock);
        PRFactoryConnection.TurnIntakeOff(rig.State);
        rig.Drain.Handover(Guid.NewGuid().ToString("D"));
        await Bounded.Until(() => reached, "the publish step: " + string.Join('\n', rig.Messages));
        Assert.True(rig.Drain.Active);

        clock.Advance(TimeSpan.FromSeconds(11));
        push.Set();
        await Bounded.Until(() => !rig.Drain.Active, "the run to end");

        Assert.NotEmpty(h.Server.WipReports);
        Assert.Empty(h.Server.Releases);
        h.Server.Intercept = null;
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Contains(h.Teams.MemberJobs(ChainServer.Url, h.Server.Item.Id).Select(h.Store.GetJob),
            j => j!.IdempotencyKey == "prf-drain:" + job.JobId && j.Status == JobStatus.Queued);
        Assert.Single(h.Server.ClaimBodies);
    }

    [Fact]
    public async Task Ticket_of_another_server_is_reported_and_not_handed_over()
    {
        using var h = Harness();
        h.Server.ReleaseRequeues = false;
        var (job, run) = await RunningTurn(h);
        Assert.True(h.Store.Complete(run, "done"));
        const string other = "https://other.test";
        var claimed = h.Teams.Get(ChainServer.Url, h.Server.Item.Id)!.ClaimedJson;
        Assert.True(h.Teams.CreateIfAbsent(other, h.Server.Item.Id, claimed, h.MachineId));
        var accepted = h.Store.AcceptOrGet(new NewJob("prfactory", "connector", "lead", "submit_job", "other", "other", "work", "")
        {
            Backend = "codex",
            Cwd = job.Cwd
        }, 64);
        var acceptedJob = Assert.IsType<Accepted>(accepted.Value).Job;
        h.Teams.RecordMember(other, h.Server.Item.Id, "lead", 1, acceptedJob.JobId);
        string Stored()
        {
            var row = h.Teams.Get(other, h.Server.Item.Id)!;
            return $"{row}|{string.Join(',', h.Teams.MemberJobs(other, h.Server.Item.Id))}|{h.Store.GetJob(acceptedJob.JobId)}|{h.Store.GetEvents(acceptedJob.JobId).Count}";
        }
        var before = Stored();
        await using var rig = new Rig(h);

        var state = await rig.HandOverAsync().WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.Single(h.Server.Releases);
        var left = Assert.Single(state.Work);
        Assert.Contains(other, left.Reason, StringComparison.Ordinal);
        Assert.Equal(before, Stored());
    }
}
