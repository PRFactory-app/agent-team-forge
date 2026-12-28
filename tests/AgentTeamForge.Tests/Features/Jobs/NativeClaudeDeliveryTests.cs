using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Load;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class NativeClaudeDeliveryTests
{
    static BackendCatalog Catalog(IJobBackend backend) => new BackendCatalog().Register(BackendCatalog.Claude, () => backend);

    static AcceptJob Accept(JobFixture fixture, BackendCatalog catalog) =>
        new(fixture.Store, JobFixture.Operator, fixture.Limits, fixture.TestProfile, fixture.Admission, catalog.Names);

    [Fact]
    public async Task Native_follow_up_in_a_large_log_settles_as_completed()
    {
        using var fixture = new JobFixture();
        using var log = new ClaudeSessionLog();
        var catalog = Catalog(new ScriptedBackend(request =>
        [
            new BackendEvidence.Session(request.Correlation, ClaudeSessionLog.Session),
            new BackendEvidence.Result(request.Correlation, "ready")
        ]));
        var parent = Accept(fixture, catalog).Execute(new SubmitJobRequest("parent", "work", null, false)
        { Backend = BackendCatalog.Claude, TargetAgent = "largeagent" }).Job!;
        using var dispatcher = new DispatchJob(fixture.Store, catalog, fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
        var follow = new FollowUpJob(fixture.Store, JobFixture.Operator, Accept(fixture, catalog));
        var child = follow.Execute(new FollowUpRequest(parent.JobId, "next", "next")).Job!;
        var claim = fixture.Store.BeginNativeClaudeAttempt(parent.JobId, log.ConfigRoot, _ => true)!;
        fixture.Store.RecordNativeClaudePost(child.JobId, claim.Correlation);
        log.Append(ClaudeSessionLog.User("older task"), ClaudeSessionLog.Assistant("older answer"));
        log.Fill();
        log.Append(ClaudeSessionLog.User(AtfPrompt.Task("atf-corr:" + claim.Correlation, "next")),
            ClaudeSessionLog.Assistant("its own answer"), """{"type":"system","subtype":"turn_duration","sessionId":"claude-native"}""");

        dispatcher.ReconcileNativeClaude();

        var record = fixture.Store.GetJob(child.JobId)!;
        Assert.Equal((JobStatus.Completed, "its own answer"), (record.Status, record.ResultText));
        Assert.DoesNotContain(fixture.Store.GetEvents(child.JobId), e => e.Kind == JobStatus.NeedsReconciliation);
        var next = follow.Execute(new FollowUpRequest(parent.JobId, "after", "after")).Job!;
        Assert.Equal(next.JobId, fixture.Store.BeginNativeClaudeAttempt(parent.JobId, log.ConfigRoot, _ => true)!.Job.JobId);
    }

    [Fact]
    public async Task Idle_child_claims_once_and_a_receipt_releases_the_fence()
    {
        using var fixture = new JobFixture();
        var catalog = Catalog(new ScriptedBackend(request =>
        [
            new BackendEvidence.Session(request.Correlation, "claude-session"),
            new BackendEvidence.Result(request.Correlation, "ready")
        ]));
        var parent = Accept(fixture, catalog).Execute(new SubmitJobRequest("parent", "work", null, false)
        { Backend = BackendCatalog.Claude, TargetAgent = "sameagent" }).Job!;
        using var dispatcher = new DispatchJob(fixture.Store, catalog, fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);

        var follow = new FollowUpJob(fixture.Store, JobFixture.Operator, Accept(fixture, catalog));
        var child = follow.Execute(new FollowUpRequest(parent.JobId, "next", "next")).Job!;
        Assert.Contains(";native_claude=1", fixture.Store.GetJob(child.JobId)!.Options);
        var claim = fixture.Store.BeginNativeClaudeAttempt(parent.JobId, "/tmp/claude-home", _ => true)!;
        Assert.Equal(child.JobId, claim.Job.JobId);
        Assert.Null(fixture.Store.BeginNativeClaudeAttempt(parent.JobId, "/tmp/claude-home", _ => true));
        Assert.Null(fixture.Store.BeginNextAttempt());
        Assert.Equal(JobErrors.ParentNotReady, follow.Execute(new FollowUpRequest(parent.JobId, "duplicate", "other")).Error);
        Assert.Equal("existing", follow.Execute(new FollowUpRequest(parent.JobId, "next", "next")).Outcome);
        fixture.Store.RecordNativeClaudePost(child.JobId, claim.Correlation);
        fixture.Store.RecordNativeClaudeReceipt(child.JobId, claim.Correlation);
        Assert.Equal("received", fixture.Store.NativeClaudeAttempt(child.JobId)!.State);
        Assert.True(fixture.Store.SettleNativeClaudeAttempt(child.JobId, claim.Correlation, "answer"));
        Assert.False(fixture.Store.SettleNativeClaudeAttempt(child.JobId, claim.Correlation, "duplicate"));
        Assert.Equal("answer", fixture.Store.GetJob(child.JobId)!.ResultText);
    }

    [Fact]
    public async Task User_input_follow_up_skips_the_message_socket()
    {
        using var fixture = new JobFixture();
        var scripted = new ScriptedBackend(request =>
        [
            new BackendEvidence.Session(request.Correlation, "session-" + request.Correlation),
            new BackendEvidence.Result(request.Correlation, "ready")
        ]);
        var catalog = Catalog(scripted).Register(BackendCatalog.Codex, () => scripted);
        using var dispatcher = new DispatchJob(fixture.Store, catalog, fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        var follow = new FollowUpJob(fixture.Store, JobFixture.Operator, Accept(fixture, catalog));
        async Task<string> Parent(string backend)
        {
            var parent = Accept(fixture, catalog).Execute(new SubmitJobRequest(backend + "-parent", "work", null, false)
            { Backend = backend, TargetAgent = backend + "agent" }).Job!;
            await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
            return parent.JobId;
        }
        string Options(JobResult result) => fixture.Store.GetJob(result.Job!.JobId)!.Options;
        var claude = await Parent(BackendCatalog.Claude);
        var codex = await Parent(BackendCatalog.Codex);

        var typed = new FollowUpRequest(claude, "next", "typed") { AsUserInput = true, HoldNative = true };
        var accepted = follow.Execute(typed);
        Assert.DoesNotContain(";native_claude=1", Options(accepted));
        var repeat = follow.Execute(typed with { AsUserInput = false });
        Assert.Equal(("existing", accepted.Job!.JobId), (repeat.Outcome, repeat.Job!.JobId));
        Assert.DoesNotContain(";native_claude=1", Options(repeat));
        Assert.Contains(";native_codex=1", Options(follow.Execute(new FollowUpRequest(codex, "next", "codex") { AsUserInput = true })));
        fixture.Store.Cancel(accepted.Job.JobId, JobFixture.Operator.Principal, JobFixture.Operator.Team, interrupt: false);
        Assert.Contains(";native_claude=1", Options(follow.Execute(new FollowUpRequest(claude, "next", "socket"))));
    }

    [Fact]
    public async Task Failed_claim_on_a_relay_poll_makes_submit_return_daemon_unhealthy()
    {
        using var fixture = new JobFixture();
        var catalog = Catalog(new ScriptedBackend(request =>
        [
            new BackendEvidence.Session(request.Correlation, "claude-poll"),
            new BackendEvidence.Result(request.Correlation, "ready")
        ]));
        var parent = Accept(fixture, catalog).Execute(new SubmitJobRequest("parent", "work", null, false)
        { Backend = BackendCatalog.Claude, TargetAgent = "pollagent" }).Job!;
        using var dispatcher = new DispatchJob(fixture.Store, catalog, fixture.Limits, DurabilityCheckpoints.None, fixture.Admission, _ => { });
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
        new FollowUpJob(fixture.Store, JobFixture.Operator, Accept(fixture, catalog)).Execute(new FollowUpRequest(parent.JobId, "next", "next"));
        using (var db = LoadDatabase.Open(fixture.DatabasePath))
        {
            // A missing table is a permanent error. The claim reads it directly after the session fence.
            LoadDatabase.Execute(db, "DROP TABLE native_claude_attempts");
        }

        Assert.Throws<StorageException>(() => dispatcher.TakeNativeClaude(parent.JobId, "/tmp/claude-home"));

        Assert.Equal("dispatcher_fault", dispatcher.HaltReason);
        Assert.Equal(JobErrors.DaemonUnhealthy, fixture.Accept().Execute(new SubmitJobRequest("after", "work", null, false)).Error);
    }

    [Fact]
    public async Task Explicit_release_abandons_a_stuck_claude_post_for_the_agent()
    {
        using var fixture = new JobFixture();
        var catalog = Catalog(new ScriptedBackend(request =>
        [
            new BackendEvidence.Session(request.Correlation, "claude-stuck"),
            new BackendEvidence.Result(request.Correlation, "ready")
        ]));
        var parent = Accept(fixture, catalog).Execute(new SubmitJobRequest("parent", "work", null, false)
        { Backend = BackendCatalog.Claude, TargetAgent = "stuckagent" }).Job!;
        using var dispatcher = new DispatchJob(fixture.Store, catalog, fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
        var follow = new FollowUpJob(fixture.Store, JobFixture.Operator, Accept(fixture, catalog));
        var child = follow.Execute(new FollowUpRequest(parent.JobId, "next", "next")).Job!;
        var claim = fixture.Store.BeginNativeClaudeAttempt(parent.JobId, "/tmp/claude-home", _ => true)!;
        fixture.Store.RecordNativeClaudePost(child.JobId, claim.Correlation); // bridge wrote, no receipt yet
        Assert.Equal(JobErrors.ParentNotReady, follow.Execute(new FollowUpRequest(parent.JobId, "retry", "retry")).Error);

        var stop = new StopJob(fixture.Store, JobFixture.Operator, dispatcher.CancelRunning, releaseNative: dispatcher.ReleaseNative);
        fixture.Store.EndUnsuccessfully(new(child.JobId, claim.RunId, claim.Generation, claim.Correlation), JobStatus.NeedsReconciliation, "native_delivery_unresolved");
        Assert.Equal("native_released", stop.Release(child.JobId).Outcome);
        Assert.Equal(JobStatus.Cancelled, fixture.Store.GetJob(child.JobId)!.Status);
        Assert.Empty(fixture.Store.UnresolvedNativeClaudeAttempts());
        Assert.False(fixture.Store.SettleNativeClaudeAttempt(child.JobId, claim.Correlation, "late"));
        Assert.NotNull(follow.Execute(new FollowUpRequest(parent.JobId, "retry", "retry")).Job);
        Assert.NotNull(Accept(fixture, catalog).Execute(new SubmitJobRequest("fresh", "work", null, false)
        { Backend = BackendCatalog.Claude, TargetAgent = "stuckagent" }).Job);
    }

    [Theory]
    [InlineData(null)] // The process ends.
    [InlineData(1)] // The process stays alive past the timeout of the job.
    public async Task Native_turn_idle_on_a_background_task_expires_when_its_process_is_gone_or_the_turn_limit_passed_and_releases_the_next_follow_up(int? timeout)
    {
        using var fixture = new JobFixture();
        using var state = new TempStateDir();
        var claudeHome = Path.Combine(state.Path, "claude");
        var catalog = Catalog(new ScriptedBackend(request =>
        [
            new BackendEvidence.Session(request.Correlation, "claude-bg"),
            new BackendEvidence.Result(request.Correlation, "ready")
        ]));
        var parent = Accept(fixture, catalog).Execute(new SubmitJobRequest("parent", "work", null, false)
        { Backend = BackendCatalog.Claude, TargetAgent = "bgagent" }).Job!;
        using var dispatcher = new DispatchJob(fixture.Store, catalog, fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { })
        { NativeBackgroundWaitLimit = TimeSpan.FromMilliseconds(200) };
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
        var follow = new FollowUpJob(fixture.Store, JobFixture.Operator, Accept(fixture, catalog));
        var child = follow.Execute(new FollowUpRequest(parent.JobId, "next", "next") { TimeoutSeconds = timeout }).Job!;
        var claim = fixture.Store.BeginNativeClaudeAttempt(parent.JobId, claudeHome, _ => true)!;
        fixture.Store.RecordNativeClaudePost(child.JobId, claim.Correlation);
        var task = "b" + Guid.NewGuid().ToString("N");
        // The turn ends on a background build whose task notification never arrives.
        var dir = Directory.CreateDirectory(Path.Combine(claudeHome, "projects", "scratch"));
        File.WriteAllLines(Path.Combine(dir.FullName, "claude-bg.jsonl"),
        [
            $$$"""{"type":"user","isSidechain":false,"sessionId":"claude-bg","message":{"role":"user","content":"{{{AtfPrompt.Json("atf-corr:" + claim.Correlation, "next")}}}"}}""",
            """{"type":"assistant","isSidechain":false,"sessionId":"claude-bg","message":{"role":"assistant","stop_reason":"tool_use","content":[{"type":"tool_use","id":"tool-1","name":"Bash","input":{"run_in_background":true}}]}}""",
            $$$"""{"type":"user","isSidechain":false,"sessionId":"claude-bg","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tool-1","content":"Running in background"}]},"toolUseResult":{"backgroundTaskId":"{{{task}}}"}}""",
            """{"type":"assistant","isSidechain":false,"sessionId":"claude-bg","message":{"role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"waiting"}]}}""",
        ]);

        dispatcher.ReconcileNativeClaude();
        if (timeout is null) { Assert.Equal(JobStatus.Running, fixture.Store.GetJob(child.JobId)!.Status); } // The wait starts.
        if (OperatingSystem.IsLinux())
        {
            // The build still runs: a process writes to the output file of the task.
            var output = Path.Combine(Directory.CreateDirectory(Path.Combine(state.Path, "tasks")).FullName, task + ".output");
            using var build = System.Diagnostics.Process.Start("/bin/sh", ["-c", $"exec sleep 300 > '{output}'"]);
            try
            {
                await Bounded.Until(() => File.Exists(output), "build started");
                if (timeout is null)
                {
                    await Task.Delay(300, TestContext.Current.CancellationToken);
                    dispatcher.ReconcileNativeClaude();
                    Assert.Equal(JobStatus.Running, fixture.Store.GetJob(child.JobId)!.Status);
                }
                else
                {
                    await Bounded.Until(() =>
                    {
                        dispatcher.ReconcileNativeClaude();
                        return fixture.Store.GetJob(child.JobId)!.Status != JobStatus.Running;
                    }, "turn ended at its limit");
                    Assert.False(build.HasExited);
                }
            }
            finally
            {
                build.Kill();
                build.WaitForExit();
            }
        }
        await Task.Delay(300, TestContext.Current.CancellationToken);
        dispatcher.ReconcileNativeClaude();

        var record = fixture.Store.GetJob(child.JobId)!;
        Assert.Equal(JobStatus.Failed, record.Status);
        Assert.Equal("background_wait_expired", record.ReasonCode);
        var next = follow.Execute(new FollowUpRequest(parent.JobId, "after", "after")).Job!;
        Assert.Equal(next.JobId, fixture.Store.BeginNativeClaudeAttempt(parent.JobId, claudeHome, _ => true)!.Job.JobId);
    }

    [Theory]
    [InlineData("prfactory", 200_000)]
    [InlineData("local-operator", 32 * 1024)]
    public async Task Only_a_connector_follow_up_keeps_a_long_reply_whole(string principal, int kept)
    {
        using var fixture = new JobFixture();
        using var state = new TempStateDir();
        var owner = new BoundPrincipal(principal, "team", "lead");
        var catalog = Catalog(new ScriptedBackend(request =>
        [
            new BackendEvidence.Session(request.Correlation, "claude-long"),
            new BackendEvidence.Result(request.Correlation, "ready")
        ]));
        var accept = new AcceptJob(fixture.Store, owner, fixture.Limits, fixture.TestProfile, fixture.Admission, catalog.Names);
        var parent = accept.Execute(new SubmitJobRequest("parent", "work", null, false) { Backend = BackendCatalog.Claude }).Job!;
        using var dispatcher = new DispatchJob(fixture.Store, catalog, fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
        var child = new FollowUpJob(fixture.Store, owner, accept).Execute(new FollowUpRequest(parent.JobId, "next", "next")).Job!;
        var claim = fixture.Store.BeginNativeClaudeAttempt(parent.JobId, state.Path, _ => true)!;
        fixture.Store.RecordNativeClaudePost(child.JobId, claim.Correlation);
        var document = "# Research" + new string('x', 199_987) + "end";
        var dir = Directory.CreateDirectory(Path.Combine(state.Path, "projects", "scratch"));
        File.WriteAllLines(Path.Combine(dir.FullName, "claude-long.jsonl"),
        [
            $$$"""{"type":"user","isSidechain":false,"sessionId":"claude-long","message":{"role":"user","content":"{{{AtfPrompt.Json("atf-corr:" + claim.Correlation, "next")}}}"}}""",
            $$$"""{"type":"assistant","isSidechain":false,"sessionId":"claude-long","message":{"role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"{{{document}}}"}]}}""",
        ]);
        dispatcher.ReconcileNativeClaude();
        Assert.Equal(document[^kept..], fixture.Store.GetJob(child.JobId)!.ResultText);
    }

    [Fact]
    public void Busy_child_waits_until_parent_turn_ends()
    {
        using var fixture = new JobFixture();
        var catalog = Catalog(new ScriptedBackend(request => [new BackendEvidence.Session(request.Correlation, "claude-busy")]));
        var parent = Accept(fixture, catalog).Execute(new SubmitJobRequest("parent", "work", null, false)
        { Backend = BackendCatalog.Claude }).Job!;
        var parentClaim = fixture.Store.BeginNextAttempt()!;
        var parentRef = new RunRef(parent.JobId, parentClaim.RunId, parentClaim.Generation, parentClaim.Correlation);
        Assert.True(fixture.Store.RecordSession(parentRef, "claude-busy"));
        var child = new FollowUpJob(fixture.Store, JobFixture.Operator, Accept(fixture, catalog))
            .Execute(new FollowUpRequest(parent.JobId, "next", "next") { Defer = true }).Job!;
        Assert.Null(fixture.Store.BeginNativeClaudeAttempt(parent.JobId, "/tmp/claude-home", _ => true));
        Assert.True(fixture.Store.Complete(parentRef, "finished"));
        Assert.Equal(child.JobId, fixture.Store.BeginNativeClaudeAttempt(parent.JobId, "/tmp/claude-home", _ => true)!.Job.JobId);
    }

    [Fact]
    public async Task Dead_child_and_prewrite_failure_resume_but_unresolved_post_survives_restart()
    {
        using var fixture = new JobFixture();
        var catalog = Catalog(new ScriptedBackend(request =>
        [
            new BackendEvidence.Session(request.Correlation, "claude-recovery"),
            new BackendEvidence.Result(request.Correlation, "ready")
        ]));
        var parent = Accept(fixture, catalog).Execute(new SubmitJobRequest("parent", "work", null, false)
        { Backend = BackendCatalog.Claude }).Job!;
        using var dispatcher = new DispatchJob(fixture.Store, catalog, fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
        var follow = new FollowUpJob(fixture.Store, JobFixture.Operator, Accept(fixture, catalog));
        var dead = follow.Execute(new FollowUpRequest(parent.JobId, "dead", "dead")).Job!;
        Assert.Null(fixture.Store.BeginNativeClaudeAttempt(parent.JobId, "/tmp/claude-home", _ => false));
        Assert.Equal(dead.JobId, fixture.Store.BeginNextAttempt()!.Job.JobId); // ordinary resume carrier
        fixture.Store.Complete(new RunRef(dead.JobId, fixture.Store.GetRuns(dead.JobId)[0].RunId, 1,
            fixture.Store.GetRuns(dead.JobId)[0].Correlation), "resumed");

        var retry = follow.Execute(new FollowUpRequest(parent.JobId, "retry", "retry")).Job!;
        var first = fixture.Store.BeginNativeClaudeAttempt(parent.JobId, "/tmp/claude-home", _ => true)!;
        Assert.True(fixture.Store.RevertNativeClaudeAttempt(new RunRef(retry.JobId, first.RunId, 1, first.Correlation)));
        var resumed = fixture.Store.BeginNextAttempt()!;
        Assert.Equal(retry.JobId, resumed.Job.JobId);
        Assert.True(fixture.Store.Complete(new RunRef(retry.JobId, resumed.RunId, resumed.Generation, resumed.Correlation), "resumed"));
        var restarted = fixture.NewStore();
        var blocked = follow.Execute(new FollowUpRequest(parent.JobId, "another", "another"));
        // The reverted carrier can run normally; a separate claimed post is tested below.
        Assert.Equal("accepted", blocked.Outcome);
        var unresolved = restarted.BeginNativeClaudeAttempt(parent.JobId, "/tmp/claude-home", _ => true)!;
        restarted.QuarantineUncertainAttempts();
        Assert.Equal("posting", restarted.NativeClaudeAttempt(unresolved.Job.JobId)!.State);
        Assert.Equal(JobErrors.ParentNotReady, follow.Execute(new FollowUpRequest(parent.JobId, "fenced", "fenced")).Error);
        Assert.Null(restarted.BeginNextAttempt());
        restarted.RecordNativeClaudeReceipt(unresolved.Job.JobId, unresolved.Correlation);
        Assert.True(restarted.SettleNativeClaudeAttempt(unresolved.Job.JobId, unresolved.Correlation, "recovered"));
        Assert.Equal("accepted", follow.Execute(new FollowUpRequest(parent.JobId, "after receipt", "after")).Outcome);
    }

    [Fact]
    public void Oversize_claude_follow_up_uses_resume()
    {
        using var fixture = new JobFixture();
        var catalog = Catalog(new ScriptedBackend(_ => []));
        var parent = Accept(fixture, catalog).Execute(new SubmitJobRequest("parent", "work", null, false)
        { Backend = BackendCatalog.Claude }).Job!;
        var claim = fixture.Store.BeginNextAttempt()!;
        var run = new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(fixture.Store.RecordSession(run, "claude-large"));
        Assert.True(fixture.Store.Complete(run, "ready"));
        var child = new FollowUpJob(fixture.Store, JobFixture.Operator, Accept(fixture, catalog))
            .Execute(new FollowUpRequest(parent.JobId, new string('x', 17_000), "large")).Job!;
        Assert.DoesNotContain("native_claude", fixture.Store.GetJob(child.JobId)!.Options);
        Assert.Null(fixture.Store.BeginNativeClaudeAttempt(parent.JobId, "/tmp/claude-home", _ => true));
        Assert.Equal(child.JobId, fixture.Store.BeginNextAttempt()!.Job.JobId);
    }
}
