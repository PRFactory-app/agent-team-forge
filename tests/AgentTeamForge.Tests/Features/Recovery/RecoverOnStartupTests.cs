using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Recovery;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Recovery;

public sealed class RecoverOnStartupTests
{
    [Fact]
    public void Uncertain_attempts_are_quarantined_while_unattempted_and_completed_work_is_kept()
    {
        using var f = new JobFixture();
        var done = f.Submit("done");
        var doneClaim = f.Store.BeginNextAttempt()!;
        Assert.True(f.Store.Complete(new RunRef(done.JobId, doneClaim.RunId, doneClaim.Generation, doneClaim.Correlation), "r"));
        var started = f.Submit("started");
        f.Store.BeginNextAttempt();
        var queued = f.Submit("queued");

        var quarantined = new RecoverOnStartup(f.Store).Execute();

        Assert.Equal([started.JobId], quarantined);
        Assert.Equal(JobStatus.NeedsReconciliation, f.Store.GetJob(started.JobId)!.Status);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(done.JobId)!.Status);
        Assert.Equal(JobStatus.Queued, f.Store.GetJob(queued.JobId)!.Status);
        Assert.Equal(queued.JobId, f.Store.BeginNextAttempt()!.Job.JobId);
        Assert.Null(f.Store.BeginNextAttempt());
    }

    [Theory]
    [InlineData("interactive_completion_unobserved", true)]
    [InlineData("interactive_delivery_not_confirmed", false)]
    public void Only_an_acknowledged_idle_turn_settles_as_interrupted(string reason, bool settles)
    {
        using var f = new JobFixture();
        var job = f.Submit("turn");
        var claim = f.Store.BeginNextAttempt()!;
        f.Store.EndUnsuccessfully(new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation), JobStatus.NeedsReconciliation, reason);
        Assert.Equal(settles, f.Store.SettleInterrupted(job.JobId));
        Assert.Equal(settles ? JobStatus.Failed : JobStatus.NeedsReconciliation, f.Store.GetJob(job.JobId)!.Status);
    }

    [Fact]
    public void Blocked_running_turn_is_quarantined_on_daemon_restart()
    {
        using var f = new JobFixture();
        var job = f.Submit("blocked");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(f.Store.RecordBlocked(run, true));
        Assert.Equal("interactive_agent_blocked", f.Store.GetJob(job.JobId)!.ReasonCode);

        Assert.Equal([job.JobId], f.Store.QuarantineUncertainAttempts());

        var record = f.Store.GetJob(job.JobId)!;
        Assert.Equal(JobStatus.NeedsReconciliation, record.Status);
        Assert.Equal("daemon_restart_uncertain", record.ReasonCode);
        Assert.True(f.Store.IsSessionFenced(job.JobId));
    }

    [Fact]
    public void Verified_reattachment_restores_same_run_and_unattached_failure_releases_fence()
    {
        using var f = new JobFixture();
        var live = f.Submit("live");
        var claim = f.Store.BeginNextAttempt()!;
        var reference = new RunRef(live.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(f.Store.RecordSession(reference, "native"));
        f.Store.RecordStartup(reference, "submitted");
        Assert.Equal([live.JobId], new RecoverOnStartup(f.Store).Execute());
        Assert.Empty(new RecoverOnStartup(f.Store).Execute());
        Assert.Equal([live.JobId], f.Store.RestartCandidates());
        Assert.True(f.Store.ReattachQuarantined(reference));
        Assert.Equal(JobStatus.Running, f.Store.GetJob(live.JobId)!.Status);
        Assert.False(f.Store.IsSessionFenced(live.JobId));
        Assert.Equal("started", Assert.Single(f.Store.GetRuns(live.JobId)).State);
        Assert.True(f.Store.Complete(reference, "done"));

        var lost = f.Submit("lost");
        f.Store.BeginNextAttempt();
        Assert.Equal([lost.JobId], new RecoverOnStartup(f.Store).Execute());
        Assert.True(f.Store.FailUnattached(lost.JobId));
        Assert.Equal((JobStatus.Failed, "daemon_restart_agent_gone"),
            (f.Store.GetJob(lost.JobId)!.Status, f.Store.GetJob(lost.JobId)!.ReasonCode));
        Assert.False(f.Store.IsSessionFenced(lost.JobId));
    }

    [Fact]
    public void Restart_failure_does_not_keep_an_old_limit_text()
    {
        using var f = new JobFixture();
        var jobs = new[] { f.Submit("first"), f.Submit("second") };
        foreach (var _ in jobs)
        {
            var claim = f.Store.BeginNextAttempt()!;
            Assert.True(f.Store.RecordAccountLimit(new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "usage limit reached"));
        }
        new RecoverOnStartup(f.Store).Execute();
        var second = f.Store.GetJob(jobs[1].JobId)!;

        Assert.True(f.Store.FailUnattached(jobs[0].JobId));

        var first = f.Store.GetJob(jobs[0].JobId)!;
        Assert.Equal(("daemon_restart_agent_gone", null), (first.ReasonCode, first.ResultText));
        var after = f.Store.GetJob(jobs[1].JobId)!;
        Assert.Equal((second.Status, second.ResultText), (after.Status, after.ResultText));
    }

    [Fact]
    public async Task Restart_waits_for_a_killed_process_that_still_exits_and_releases_its_job()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "POSIX process markers");
        using var f = new JobFixture();
        var job = f.Submit("exiting");
        var claim = f.Store.BeginNextAttempt()!;
        Assert.Equal([job.JobId], new RecoverOnStartup(f.Store).Execute());
        // Started after the startup kill, so it is alive at the first check and gone a moment later, like a slow exit.
        var info = new System.Diagnostics.ProcessStartInfo(MarkerVisibleExecutable.Sleep, ["1"]);
        AgentTeamForge.Business.Features.Agents.Backends.OrphanedBackendProcess.Mark(info, claim.Correlation);
        using var exiting = System.Diagnostics.Process.Start(info)!;
        using var dispatcher = new DispatchJob(f.Store, new ScriptedBackend(_ => []), f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        dispatcher.RestoreAfterRestart(f.Store.RestartCandidates());
        using var lifetime = new CancellationTokenSource();
        var loop = dispatcher.RunAsync(lifetime.Token);
        await dispatcher.RestartResolved.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);

        Assert.Equal("daemon_restart_agent_gone", f.Store.GetJob(job.JobId)!.ReasonCode);
        Assert.False(f.Store.IsSessionFenced(job.JobId));
        await lifetime.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task Restart_resolution_completes_only_after_unattached_runs_are_failed()
    {
        using var f = new JobFixture();
        var lost = f.Submit("lost");
        f.Store.BeginNextAttempt();
        Assert.Equal([lost.JobId], new RecoverOnStartup(f.Store).Execute());
        using var dispatcher = new DispatchJob(f.Store, new ScriptedBackend(_ => []), f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        dispatcher.RestoreAfterRestart(f.Store.RestartCandidates());
        Assert.False(dispatcher.RestartResolved.IsCompleted);

        using var lifetime = new CancellationTokenSource();
        var loop = dispatcher.RunAsync(lifetime.Token);
        await dispatcher.RestartResolved.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);

        // The daemon serves requests only after this: none may observe the stale quarantine.
        Assert.Equal((JobStatus.Failed, "daemon_restart_agent_gone"),
            (f.Store.GetJob(lost.JobId)!.Status, f.Store.GetJob(lost.JobId)!.ReasonCode));
        await lifetime.CancelAsync();
        await loop;
    }
}
