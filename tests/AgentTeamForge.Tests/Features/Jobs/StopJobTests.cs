using AgentTeamForge.Business.Features.Agents.Backends;
using System.Diagnostics;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class StopJobTests
{
    /// <summary>A real headless child, started the way every backend starts one.</summary>
    sealed class ShellBackend(string script) : IJobBackend
    {
        public IBackendRun Start(BackendRequest request)
        {
            var info = new ProcessStartInfo("/bin/sh", ["-c", script]) { RedirectStandardOutput = true };
            OrphanedBackendProcess.Mark(info, request.Correlation);
            return new Run(OrphanedBackendProcess.Start(info, request.Correlation)!);
        }

        sealed class Run(Process process) : IBackendRun
        {
            public int? ProcessId => process.Id;
            public Task DeliverAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public async IAsyncEnumerable<BackendEvidence> ReadEvidenceAsync(
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await process.WaitForExitAsync(cancellationToken);
                yield break;
            }
            public void TerminateOwnedChild() => process.Kill(entireProcessTree: true);
            public ValueTask DisposeAsync()
            {
                process.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task Stop_with_a_surviving_process_names_it_and_is_not_complete()
    {
        using var f = new JobFixture();
        var job = f.Submit("survivor");
        var calls = 0;
        using var dispatcher = new DispatchJob(f.Store, new ScriptedBackend(_ => []) { Hangs = true }, f.Limits, DurabilityCheckpoints.None,
            f.Admission, _ => { })
        {
            EndProcesses = (_, _) => ++calls == 1 ? throw new AgentProcessSurvivedException(["node (PID 4711)"]) : true
        };
        var claim = f.Store.BeginNextAttempt()!;
        var attempt = dispatcher.RunAttemptAsync(claim, CancellationToken.None);
        await Bounded.Until(() => f.Store.GetRuns(job.JobId).Count == 1 && !dispatcher.ExecutionStopped(job.JobId), "running attempt");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        StopJob Stop(BoundPrincipal principal) => new(f.Store, principal, dispatcher.CancelRunning, stopReconciled: dispatcher.StopReconciled);

        var first = Stop(JobFixture.Operator).Execute(job.JobId);
        await attempt.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);

        Assert.Equal("stop_incomplete", first.Outcome);
        var read = f.Get().Execute(job.JobId).Job!;
        Assert.Equal((JobStatus.NeedsReconciliation, "stop_incomplete", "node (PID 4711)"), (read.Status, read.ReasonCode, read.StopIncomplete));
        Assert.True(f.Store.IsSessionFenced(job.JobId));
        Assert.Equal(JobErrors.NotFound, Stop(new BoundPrincipal("someone-else", "spike-team", "x")).Execute(job.JobId).Error);
        Assert.Equal(JobStatus.NeedsReconciliation, f.Store.GetJob(job.JobId)!.Status);

        Assert.Equal("stopped", Stop(JobFixture.Operator).Execute(job.JobId).Outcome);
        read = f.Get().Execute(job.JobId).Job!;
        Assert.Equal((JobStatus.Cancelled, (string?)null), (read.Status, read.StopIncomplete));
        Assert.False(f.Store.IsSessionFenced(job.JobId));
        var kinds = f.Store.GetEvents(job.JobId).Select(e => e.Kind).ToList();
        Assert.Single(kinds, k => k.StartsWith("stop_incomplete:", StringComparison.Ordinal));
        Assert.Single(kinds, "stop_verified");
    }

    [Fact]
    public void Failed_stop_of_a_job_in_reconciliation_names_the_process_until_a_verified_retry()
    {
        using var f = new JobFixture();
        var job = f.Submit("reconcile");
        var claim = f.Store.BeginNextAttempt()!;
        Assert.True(f.Store.EndUnsuccessfully(new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation),
            JobStatus.NeedsReconciliation, "interactive_delivery_not_confirmed"));
        var survives = true;
        using var dispatcher = new DispatchJob(f.Store, new ScriptedBackend(_ => []), f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { })
        {
            EndProcesses = (_, _) => survives ? throw new AgentProcessSurvivedException(["node (PID 4711)"]) : true
        };
        var stop = new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning, stopReconciled: dispatcher.StopReconciled);

        Assert.Equal("stop_incomplete", stop.Execute(job.JobId).Outcome);
        var read = f.Get().Execute(job.JobId).Job!;
        Assert.Equal(("stop_incomplete", "node (PID 4711)"), (read.ReasonCode, read.StopIncomplete));
        Assert.Equal("stop_incomplete", stop.Execute(job.JobId).Outcome);
        Assert.Single(f.Store.GetEvents(job.JobId), e => e.Kind.StartsWith("stop_incomplete:", StringComparison.Ordinal));

        survives = false;
        Assert.Equal("stopped", stop.Execute(job.JobId).Outcome);
        read = f.Get().Execute(job.JobId).Job!;
        Assert.Equal((JobStatus.Cancelled, (string?)null), (read.Status, read.StopIncomplete));
        Assert.False(f.Store.IsSessionFenced(job.JobId));
    }

    [Fact]
    public async Task Stop_ends_a_detached_test_process_before_it_reports_stopped()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "cgroup ownership is Linux only");
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var pidFile = state.File("helper.pid");
        var job = f.Submit("detached");
        using var dispatcher = new DispatchJob(f.Store, new ShellBackend($"setsid env -i /bin/sh -c 'echo $$ > \"{pidFile}\"; exec sleep 300' >/dev/null 2>&1 &\nexec sleep 300"),
            f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        var attempt = dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        await Bounded.Until(() => File.Exists(pidFile) && File.ReadAllText(pidFile).EndsWith('\n'), "helper pid");
        var pid = int.Parse(File.ReadAllText(pidFile), System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            var result = new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning).Execute(job.JobId);

            var stat = File.Exists($"/proc/{pid}/stat") ? File.ReadAllText($"/proc/{pid}/stat") : ") Z";
            Assert.Contains(") Z", stat);
            Assert.Equal("stopped", result.Outcome);
            Assert.Equal(JobStatus.Cancelled, f.Store.GetJob(job.JobId)!.Status);
            await attempt.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
        }
        finally
        {
            try { Process.GetProcessById(pid).Kill(); }
            catch (ArgumentException) { } // Already gone.
        }
    }

    [Fact]
    public void Queued_job_is_cancelled_without_an_attempt()
    {
        using var f = new JobFixture();
        var job = f.Submit("queued");
        var stop = new StopJob(f.Store, JobFixture.Operator, _ => throw new InvalidOperationException("no running job"));

        Assert.Equal(JobStatus.Cancelled, stop.Execute(job.JobId).Job!.Status);
        Assert.Null(f.Store.BeginNextAttempt());
        Assert.Empty(f.Store.GetRuns(job.JobId));
        Assert.Equal(0, f.Store.CountUnattemptedIntents());
        Assert.Equal(JobStatus.Cancelled, new JobStore(JobDatabase.Open(f.DatabasePath, f.Limits.BusyTimeout), DurabilityCheckpoints.None).GetJob(job.JobId)!.Status);
    }

    [Fact]
    public async Task Running_job_terminates_owned_backend_and_can_resume_its_session()
    {
        using var f = new JobFixture();
        var backend = new ScriptedBackend(r =>
        [
            new BackendEvidence.Ack(r.Correlation),
            new BackendEvidence.Session(r.Correlation, "session-1"),
        ])
        { Hangs = true };
        var job = f.Submit("running");
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        var attempt = dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        await Bounded.Until(() => f.Store.GetJob(job.JobId)!.SessionId == "session-1", "session evidence");

        var stopped = new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning).Execute(job.JobId);
        await attempt.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
        Assert.Equal(JobStatus.Cancelled, stopped.Job!.Status);
        Assert.Equal(1, backend.Terminations);
        Assert.Equal(JobStatus.Cancelled, f.Store.GetRuns(job.JobId).Single().State);
        Assert.Equal(JobStatus.Cancelled, new JobStore(JobDatabase.Open(f.DatabasePath, f.Limits.BusyTimeout), DurabilityCheckpoints.None).GetJob(job.JobId)!.Status);

        var followUp = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept());
        var next = followUp.Execute(new FollowUpRequest(job.JobId, "continue", "next"));
        Assert.Equal("accepted", next.Outcome);
        var resumed = new ScriptedBackend(r =>
        [
            new BackendEvidence.Result(r.Correlation, "done"),
        ]);
        using var nextDispatcher = new DispatchJob(f.Store, resumed, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await nextDispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        Assert.Equal("session-1", resumed.Started.Single().ResumeSessionId);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(next.Job!.JobId)!.Status);
    }

    [Fact]
    public void Fenced_job_stops_only_marked_live_process_and_releases_fence()
    {
        if (!OperatingSystem.IsLinux()) { return; }
        using var f = new JobFixture();
        var job = f.Submit("fenced");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "interactive_delivery_not_confirmed"));
        var info = new ProcessStartInfo("sleep", ["300"]) { UseShellExecute = false };
        OrphanedBackendProcess.Mark(info, claim.Correlation);
        using var process = Process.Start(info)!;
        try
        {
            using var dispatcher = new DispatchJob(f.Store, new ScriptedBackend(_ => []), f.Limits,
                DurabilityCheckpoints.None, f.Admission, _ => { });
            var stop = new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning,
                stopReconciled: dispatcher.StopReconciled);
            var result = stop.Execute(job.JobId);
            Assert.Equal("stopped", result.Outcome);
            Assert.Equal(JobStatus.Cancelled, f.Store.GetJob(job.JobId)!.Status);
            Assert.Equal("stopped", f.Store.GetJob(job.JobId)!.ReasonCode);
            Assert.False(f.Store.IsSessionFenced(job.JobId));
            Assert.Equal(JobStatus.Cancelled, f.Store.GetRuns(job.JobId).Single().State);
            Assert.True(process.WaitForExit(5000));
        }
        finally { if (!process.HasExited) { process.Kill(); } }
    }

    [Fact]
    public void Fenced_job_without_owned_agent_is_cancelled_and_unfenced()
    {
        using var f = new JobFixture();
        var job = f.Submit("unverified");
        var claim = f.Store.BeginNextAttempt()!;
        Assert.True(f.Store.EndUnsuccessfully(new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation),
            JobStatus.NeedsReconciliation, "interactive_delivery_not_confirmed"));
        using var dispatcher = new DispatchJob(f.Store, new ScriptedBackend(_ => []), f.Limits,
            DurabilityCheckpoints.None, f.Admission, _ => { });
        var result = new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning,
            stopReconciled: dispatcher.StopReconciled).Execute(job.JobId);
        Assert.Equal("stopped", result.Outcome);
        Assert.Equal(JobStatus.Cancelled, f.Store.GetJob(job.JobId)!.Status);
        Assert.False(f.Store.IsSessionFenced(job.JobId));
    }

    [Fact]
    public void Fenced_job_never_signals_unmarked_pid()
    {
        if (!OperatingSystem.IsLinux()) { return; }
        using var f = new JobFixture();
        using var foreign = Process.Start(new ProcessStartInfo("sleep", ["30"]) { UseShellExecute = false })!;
        try
        {
            var job = f.Submit("foreign-pid");
            var claim = f.Store.BeginNextAttempt()!;
            var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
            f.Store.RecordBackendEvidence(run, foreign.Id, false);
            Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "interactive_delivery_not_confirmed"));
            using var dispatcher = new DispatchJob(f.Store, new ScriptedBackend(_ => []), f.Limits,
                DurabilityCheckpoints.None, f.Admission, _ => { });
            var stopped = new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning,
                stopReconciled: dispatcher.StopReconciled).Execute(job.JobId);
            Assert.Equal("stopped", stopped.Outcome);
            Assert.False(foreign.HasExited);
            Assert.False(f.Store.IsSessionFenced(job.JobId));
        }
        finally { if (!foreign.HasExited) { foreign.Kill(); } }
    }

    [Fact]
    public async Task Repeated_stop_and_stop_of_completed_job_return_current_state()
    {
        using var f = new JobFixture();
        var stop = new StopJob(f.Store, JobFixture.Operator, _ => { });
        var cancelled = f.Submit("cancelled");
        stop.Execute(cancelled.JobId);
        var repeated = stop.Execute(cancelled.JobId);
        Assert.Equal((JobStatus.Cancelled, "unchanged"), (repeated.Job!.Status, repeated.Outcome));
        Assert.Single(f.Store.GetEvents(cancelled.JobId), e => e.Kind == JobStatus.Cancelled);

        var completed = f.Submit("completed");
        using var dispatcher = new DispatchJob(f.Store,
            new ScriptedBackend(r => [new BackendEvidence.Result(r.Correlation, "done")]),
            f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        var terminal = stop.Execute(completed.JobId);
        Assert.Equal((JobStatus.Completed, "unchanged"), (terminal.Job!.Status, terminal.Outcome));
        Assert.Equal("done", f.Store.GetJob(completed.JobId)!.ResultText);
    }

    [Fact]
    public async Task Result_racing_a_committed_stop_is_fenced_out_without_halting_dispatch()
    {
        using var f = new JobFixture();
        using var resultReady = new ManualResetEventSlim();
        IEnumerable<BackendEvidence> Script(BackendRequest r)
        {
            yield return new BackendEvidence.Session(r.Correlation, "session-1");
            resultReady.Wait(Bounded.ScenarioDeadline);
            yield return new BackendEvidence.Result(r.Correlation, "late");
        }

        var backend = new ScriptedBackend(Script);
        var job = f.Submit("race");
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        var claim = f.Store.BeginNextAttempt()!;
        var attempt = Task.Run(() => dispatcher.RunAttemptAsync(claim, CancellationToken.None), TestContext.Current.CancellationToken);
        await Bounded.Until(() => f.Store.GetJob(job.JobId)!.SessionId == "session-1", "session evidence");

        new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning).Execute(job.JobId);
        resultReady.Set();
        await attempt.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);

        var stored = f.Store.GetJob(job.JobId)!;
        Assert.Equal((JobStatus.Cancelled, null), (stored.Status, stored.ResultText));
        Assert.False(dispatcher.Halted);
        Assert.Equal(1, backend.Terminations);
        // A crash before the kill completed must still find this run's processes on restart.
        Assert.Contains(claim.Correlation, f.Store.GetInterruptedRunCorrelations());
    }

    [Fact]
    public void Reconciled_stop_does_not_cancel_or_forget_when_a_follow_up_raced_in_after_the_fence_cleared()
    {
        using var f = new JobFixture();
        var parent = f.Submit("p");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(f.Store.RecordSession(run, "sess-race"));
        Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "interactive_completion_unobserved"));
        Assert.True(f.Store.IsSessionFenced(parent.JobId));
        string? followUpId = null;
        var forgot = false;

        var result = new StopJob(f.Store, JobFixture.Operator, _ => { },
            stopReconciled: j =>
            {
                // The owned stop closed the pane; the dispatcher's teardown clears the fence, then a follow-up is admitted.
                f.Store.ReconcileStoppedJob(j.JobId);
                var accepted = f.Store.AcceptOrGet(new NewJob(JobFixture.Operator.Principal, JobFixture.Operator.Team,
                    JobFixture.Operator.Agent, FollowUpJob.Operation, "k", "fp", "next", "")
                { ParentJobId = j.JobId }, f.Limits.QueueLimit);
                followUpId = accepted is Accepted a ? a.Job.JobId : throw new InvalidOperationException("expected acceptance");
                return ReconcileStop.Stopped;
            },
            forgetReconciledOwnership: _ => forgot = true).Execute(parent.JobId);

        Assert.Equal(JobErrors.OwnershipNotProven, result.Error);
        Assert.False(forgot);
        Assert.Equal(JobStatus.NeedsReconciliation, f.Store.GetJob(parent.JobId)!.Status);
        Assert.Equal(JobStatus.Queued, f.Store.GetJob(followUpId!)!.Status);
    }
}
