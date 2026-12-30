using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class WindowsFollowUpTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static (JobView Job, RunRef Run) Claimed(JobFixture f, string key)
    {
        var job = f.Submit(key);
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        f.Store.RecordSession(run, "session-1");
        return (job, run);
    }

    static FollowUpJob FollowUp(JobFixture f) => new(f.Store, JobFixture.Operator, f.Accept());

    static JobResult Send(JobFixture f, string jobId, string key = "next", string text = "continue") =>
        FollowUp(f).Execute(new FollowUpRequest(jobId, text, key));

    static async Task<ScriptedBackend> Dispatch(JobFixture f)
    {
        var backend = new ScriptedBackend(r => [new BackendEvidence.Result(r.Correlation, "done")]);
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        while (f.Store.BeginNextAttempt() is { } claim) { await dispatcher.RunAttemptAsync(claim, Ct); }
        return backend;
    }

    static async Task End(System.Diagnostics.Process agent)
    {
        agent.StandardInput.Close();
        await agent.WaitForExitAsync(Ct);
    }

    static async Task EndedRun(WindowsAgents agents, RunRef run, bool tab)
    {
        if (tab)
        {
            var tabs = agents.Tabs();
            var launch = agents.Launch(run.Correlation);
            await agents.StartTab(tabs, launch);
            tabs.StopOwned(launch);
        }
        else
        {
            var (agent, _) = agents.Headless(run.Correlation);
            await End(agent);
        }
        await Bounded.Until(() => WindowsRunJobs.Check([run.Correlation]).Proof == RunProof.Ended, "ended");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_job_with_ended_processes_resumes_its_session(bool tab)
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var (job, run) = Claimed(f, "failed");
        await EndedRun(agents, run, tab);
        f.Store.EndUnsuccessfully(run, JobStatus.Failed, "launch_failed", "broke", true);

        var next = Send(f, job.JobId);

        Assert.Equal("accepted", next.Outcome);
        var backend = await Dispatch(f);
        Assert.Equal("session-1", Assert.Single(backend.Started).ResumeSessionId);
    }

    [Fact]
    public async Task Failed_job_with_live_processes_is_refused_and_names_each_process()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var (job, run) = Claimed(f, "failed");
        var (agent, programs) = agents.Headless(run.Correlation, detached: 2);
        await End(agent);
        f.Store.EndUnsuccessfully(run, JobStatus.Failed, "launch_failed", "broke", true);

        var refused = Send(f, job.JobId);

        Assert.Equal(JobErrors.ParentNotReady, refused.Error);
        Assert.StartsWith($"Processes of job {job.JobId} still run: ", refused.Detail, StringComparison.Ordinal);
        Assert.EndsWith($"stop_agent({{\"job_id\":\"{job.JobId}\"}}), then retry.", refused.Detail, StringComparison.Ordinal);
        Assert.All(programs, p => Assert.Contains($"ping (PID {p.Id})", refused.Detail, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new JobRecovery("stop_agent", new(job.JobId)), refused.Recovery);
        Assert.Equal(1, f.List().Execute(new ListJobsRequest()).Page!.Jobs.Count);
        Assert.All(programs, p => Assert.False(p.HasExited));

        using var dispatcher = new DispatchJob(f.Store, new ScriptedBackend(_ => []), f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        var stopped = new StopAgent(f.Store, JobFixture.Operator, new BackendCatalog().Register("fake", () => new ScriptedBackend(_ => [])))
            .Execute(job.JobId);

        Assert.Equal("agent_stopped", stopped.Outcome);
        Assert.All(programs, p => Assert.True(p.HasExited));
        Assert.Equal((JobStatus.Failed, "launch_failed"), (f.Store.GetJob(job.JobId)!.Status, f.Store.GetJob(job.JobId)!.ReasonCode));
        Assert.Equal("accepted", Send(f, job.JobId).Outcome);
        Assert.Equal(2, f.List().Execute(new ListJobsRequest()).Page!.Jobs.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconciled_job_resumes_and_does_not_repeat_its_prompt(bool tab)
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var (job, run) = Claimed(f, "uncertain");
        await EndedRun(agents, run, tab);
        f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "interactive_delivery_not_confirmed");
        Assert.True(f.Store.IsSessionFenced(job.JobId));

        Assert.Equal("accepted", Send(f, job.JobId, text: "only this").Outcome);

        var backend = await Dispatch(f);
        var start = Assert.Single(backend.Started);
        Assert.Equal(("session-1", "only this"), (start.ResumeSessionId, start.Instruction));
        Assert.Single(f.Store.GetRuns(job.JobId));
        Assert.False(f.Store.IsSessionFenced(job.JobId));
    }

    [Fact]
    public async Task Failed_job_without_proof_is_refused_and_names_the_job_to_stop()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var (control, controlRun) = Claimed(f, "control");
        await EndedRun(agents, controlRun, false);
        f.Store.EndUnsuccessfully(controlRun, JobStatus.Failed, "launch_failed", "broke", true);
        var (job, run) = Claimed(f, "earlier-daemon");
        f.Store.EndUnsuccessfully(run, JobStatus.Failed, "launch_failed", "broke", true);

        Assert.Equal("accepted", Send(f, control.JobId, "a").Outcome);
        var refused = Send(f, job.JobId, "b");

        var expected = JobErrors.ParentNotReadyResult(f.Store, job.JobId);
        Assert.Equal((expected.Error, expected.Detail, expected.Recovery), (refused.Error, refused.Detail, refused.Recovery));
        Assert.Equal(("parent_not_ready", "stop_job", job.JobId), (refused.Error, refused.Recovery!.Tool, refused.Recovery.Arguments.JobId));
        Assert.Equal(3, f.List().Execute(new ListJobsRequest()).Page!.Jobs.Count);
    }

    [Fact]
    public async Task Queued_follow_up_of_a_failed_job_starts_only_after_its_processes_end()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var (job, run) = Claimed(f, "deferred");
        var (agent, programs) = agents.Headless(run.Correlation, detached: 1);
        var next = FollowUp(f).Execute(new FollowUpRequest(job.JobId, "later", "later") { Defer = true });
        Assert.Null(next.Error);
        await End(agent);
        f.Store.EndUnsuccessfully(run, JobStatus.Failed, "launch_failed", "broke");

        Assert.Empty((await Dispatch(f)).Started);
        programs[0].Kill();
        await programs[0].WaitForExitAsync(Ct);
        await Bounded.Until(() => WindowsRunJobs.Check([run.Correlation]).Proof == RunProof.Ended, "ended");

        // The queue sweep of a dispatcher loop is not needed: the claim reads the proof.
        var backend = new ScriptedBackend(r => [new BackendEvidence.Result(r.Correlation, "done")]);
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        var claim = f.Store.BeginNextAttempt([], (c, p) => OrphanedBackendProcess.HasMarkedProcess(c, p));
        Assert.NotNull(claim);
        await dispatcher.RunAttemptAsync(claim, Ct);
        Assert.Equal("session-1", Assert.Single(backend.Started).ResumeSessionId);
    }

    [Fact]
    public async Task Native_turn_needs_the_proof_of_all_jobs_of_its_session()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var catalog = new BackendCatalog().Register(BackendCatalog.Claude, () => new ScriptedBackend(_ => []));
        AcceptJob Accept() => new(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, catalog.Names);
        var job = Accept().Execute(new SubmitJobRequest("tab", "work", null, false) { Backend = BackendCatalog.Claude }).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        f.Store.RecordSession(run, "session-1");
        var tabs = agents.Tabs();
        var launch = agents.Launch(run.Correlation);
        await agents.StartTab(tabs, launch);
        f.Store.Complete(run, "done");
        var followUp = new FollowUpJob(f.Store, JobFixture.Operator, Accept());
        var native = followUp.Execute(new FollowUpRequest(job.JobId, "go", "native")).Job!;
        var turn = f.Store.BeginNativeClaudeAttempt(job.JobId, agents.Dir, _ => true)!;
        f.Store.RecordNativeClaudePost(native.JobId, turn.Correlation);
        Assert.True(f.Store.SettleNativeClaudeAttempt(native.JobId, turn.Correlation, "broke", JobStatus.Failed, "agent_error"));
        JobResult SendNative(string key) => followUp.Execute(new FollowUpRequest(native.JobId, "again", key));

        var refused = SendNative("one");
        Assert.Equal(JobErrors.ParentNotReady, refused.Error);
        Assert.Contains("still run: ", refused.Detail, StringComparison.Ordinal);

        tabs.StopOwned(launch);
        await Bounded.Until(() => WindowsRunJobs.Check([run.Correlation]).Proof == RunProof.Ended, "ended");
        Assert.Equal("accepted", SendNative("two").Outcome);
    }
}
