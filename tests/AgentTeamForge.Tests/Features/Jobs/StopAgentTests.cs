using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Tests.Support;
using Microsoft.Data.Sqlite;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class StopAgentTests
{
    [Fact]
    public void Fenced_job_with_no_live_marked_process_can_be_stopped()
    {
        using var f = new JobFixture();
        var job = f.Submit("fenced");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        f.Store.RecordSession(run, "native-1");
        Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "interactive_completion_unobserved"));
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => new OwnedBackend());

        var stopped = new StopAgent(f.Store, JobFixture.Operator, catalog).Execute(job.JobId);

        Assert.Equal("agent_stopped", stopped.Outcome);
        Assert.Equal(JobStatus.Cancelled, f.Store.GetJob(job.JobId)!.Status);
        Assert.False(f.Store.IsSessionFenced(job.JobId));
    }
    [Fact]
    public void Stopping_idle_parent_cancels_its_queued_deferred_child()
    {
        using var f = new JobFixture();
        var parent = f.Submit("parent");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation);
        f.Store.RecordSession(run, "native-1");
        var child = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept())
            .Execute(new FollowUpRequest(parent.JobId, "next", "child") { Defer = true }).Job!;
        f.Store.Complete(run, "done");
        var backend = new OwnedBackend();
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => backend);

        Assert.Equal("agent_stopped", new StopAgent(f.Store, JobFixture.Operator, catalog).Execute(parent.JobId).Outcome);
        var stored = f.NewStore().GetJob(child.JobId)!;
        Assert.Equal((JobStatus.Cancelled, "parent_stopped", 0), (stored.Status, stored.ReasonCode, stored.Attempts));
        Assert.Null(f.Store.BeginNextAttempt());
    }

    [Fact]
    public void Stopping_agent_by_earlier_job_cancels_deferred_turn_of_a_later_session_job()
    {
        using var f = new JobFixture();
        var parent = f.Submit("parent");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation);
        f.Store.RecordSession(run, "native-1");
        f.Store.Complete(run, "done");
        var follow = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept());
        var turn = follow.Execute(new FollowUpRequest(parent.JobId, "second", "turn-2")).Job!;
        var turnClaim = f.Store.BeginNextAttempt()!;
        Assert.Equal(turn.JobId, turnClaim.Job.JobId);
        var turnRun = new RunRef(turn.JobId, turnClaim.RunId, turnClaim.Generation, turnClaim.Correlation);
        f.Store.RecordSession(turnRun, "native-1");
        var deferred = follow.Execute(new FollowUpRequest(turn.JobId, "third", "turn-3") { Defer = true }).Job!;
        f.Store.Complete(turnRun, "done");
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => new OwnedBackend());

        Assert.Equal("agent_stopped", new StopAgent(f.Store, JobFixture.Operator, catalog).Execute(parent.JobId).Outcome);
        Assert.Equal((JobStatus.Cancelled, "parent_stopped"),
            (f.Store.GetJob(deferred.JobId)!.Status, f.Store.GetJob(deferred.JobId)!.ReasonCode));
        Assert.Null(f.Store.BeginNextAttempt());
    }

    [Fact]
    public void Parent_timeout_keeps_queued_deferred_child()
    {
        using var f = new JobFixture();
        var parent = f.Submit("parent");
        var claim = f.Store.BeginNextAttempt()!;
        f.Store.RecordSession(new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation), "native-1");
        var child = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept())
            .Execute(new FollowUpRequest(parent.JobId, "next", "child") { Defer = true }).Job!;

        Assert.True(f.Store.CancelOwned(parent.JobId, "timeout").Changed);
        Assert.Equal(JobStatus.Queued, f.Store.GetJob(child.JobId)!.Status);
    }

    [Fact]
    public void Completed_job_can_stop_only_its_owned_idle_session()
    {
        using var f = new JobFixture();
        var job = f.Submit("owned-idle");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(f.Store.RecordSession(run, "native-1"));
        Assert.True(f.Store.Complete(run, "done"));
        var backend = new OwnedBackend();
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => backend);
        var stop = new StopAgent(f.Store, JobFixture.Operator, catalog);

        Assert.Equal("unchanged", new StopJob(f.Store, JobFixture.Operator, _ => { }).Execute(job.JobId).Outcome);
        Assert.Equal("agent_stopped", stop.Execute(job.JobId).Outcome);
        Assert.Equal("native-1", backend.StoppedSession);
        Assert.Equal("agent_not_running", stop.Execute(job.JobId).Outcome);
        Assert.Equal(JobErrors.NotFound, new StopAgent(f.Store,
            new BoundPrincipal("someone-else", JobFixture.Operator.Team, JobFixture.Operator.Agent), catalog).Execute(job.JobId).Error);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(job.JobId)!.Status);

        var queued = f.Submit("still-queued");
        var refused = stop.Execute(queued.JobId);
        Assert.Equal(JobErrors.InvalidRequest, refused.Error);
        Assert.False(string.IsNullOrEmpty(refused.Detail));
    }

    [Fact]
    public void Survivor_of_a_completed_agent_keeps_the_result_and_the_retry_clears_the_fence()
    {
        var (f, run, jobId) = RunningJob("completed-survivor");
        using var fixture = f;
        Assert.True(f.Store.Complete(run, "done"));
        var survives = true;
        var stop = new StopAgent(f.Store, JobFixture.Operator,
            new AgentTeamForge.Business.Features.Agents.Backends.BackendCatalog().Register("fake", () => new ScriptedBackend(_ => [])),
            endProcesses: (_, _) => survives ? throw new AgentTeamForge.Business.Features.Agents.Backends.AgentProcessSurvivedException(["node (PID 4711)"]) : true,
            survivors: _ => survives ? ["node (PID 4711)"] : []);

        var first = stop.Execute(jobId);

        Assert.Equal(JobErrors.OwnershipNotProven, first.Error);
        Assert.Contains("node (PID 4711)", first.Detail);
        var read = f.Get().Execute(jobId).Job!;
        Assert.Equal((JobStatus.Completed, "done", "node (PID 4711)"), (read.Status, read.Result, read.StopIncomplete));
        Assert.True(f.Store.IsSessionFenced(jobId));

        survives = false;
        Assert.Equal("agent_stopped", stop.Execute(jobId).Outcome);
        read = f.Get().Execute(jobId).Job!;
        Assert.Equal((JobStatus.Completed, "done", (string?)null), (read.Status, read.Result, read.StopIncomplete));
        Assert.False(f.Store.IsSessionFenced(jobId));
    }

    static (JobFixture Fixture, RunRef Run, string JobId) RunningJob(string key)
    {
        var f = new JobFixture();
        var job = f.Submit(key);
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        f.Store.RecordSession(run, "native-1");
        return (f, run, job.JobId);
    }

    [Fact]
    public void Running_agent_whose_turn_finished_keeps_its_result_and_closes()
    {
        var (f, run, jobId) = RunningJob("finished");
        using var _ = f;
        var backend = new OwnedBackend();
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => backend);
        var stop = new StopAgent(f.Store, JobFixture.Operator, catalog, _ => { f.Store.Complete(run, "done"); return true; }, TimeSpan.Zero);

        Assert.Equal("agent_stopped", stop.Execute(jobId).Outcome);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(jobId)!.Status);
        Assert.Equal("native-1", backend.StoppedSession);
    }

    [Fact]
    public void Running_agent_that_completes_during_the_settle_wait_is_not_cancelled()
    {
        var (f, run, jobId) = RunningJob("settling");
        using var _ = f;
        var calls = 0;
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => new OwnedBackend());
        var stop = new StopAgent(f.Store, JobFixture.Operator, catalog, _ => ++calls > 2 && f.Store.Complete(run, "done"), TimeSpan.FromSeconds(3));

        Assert.Equal("agent_stopped", stop.Execute(jobId).Outcome);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(jobId)!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Running_agent_that_does_not_settle_is_refused_without_any_mutation(bool completionReportedButUnrecorded)
    {
        var (f, _, jobId) = RunningJob("working");
        using var _ = f;
        var child = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept())
            .Execute(new FollowUpRequest(jobId, "next", "child") { Defer = true }).Job!;
        var backend = new OwnedBackend();
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => backend);
        var stop = new StopAgent(f.Store, JobFixture.Operator, catalog, _ => completionReportedButUnrecorded, TimeSpan.Zero);

        var refused = stop.Execute(jobId);

        Assert.Equal(JobErrors.InvalidRequest, refused.Error);
        Assert.False(string.IsNullOrEmpty(refused.Detail));
        Assert.Equal(JobStatus.Running, f.Store.GetJob(jobId)!.Status);
        Assert.Equal(JobStatus.Queued, f.Store.GetJob(child.JobId)!.Status);
        Assert.False(f.Store.IsSessionFenced(jobId));
        Assert.Null(backend.StoppedSession);
    }

    [Fact]
    public void Job_reverted_to_queued_during_the_settle_wait_is_refused_without_any_mutation()
    {
        var (f, _, jobId) = RunningJob("reverted");
        using var _ = f;
        var child = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept())
            .Execute(new FollowUpRequest(jobId, "next", "child") { Defer = true }).Job!;
        var backend = new OwnedBackend();
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => backend);
        var stop = new StopAgent(f.Store, JobFixture.Operator, catalog, _ => { RequeueRow(f, jobId); return false; }, TimeSpan.Zero);

        var refused = stop.Execute(jobId);

        Assert.Equal(JobErrors.InvalidRequest, refused.Error);
        Assert.False(string.IsNullOrEmpty(refused.Detail));
        Assert.Equal(JobStatus.Queued, f.Store.GetJob(jobId)!.Status);
        Assert.Equal(JobStatus.Queued, f.Store.GetJob(child.JobId)!.Status);
        Assert.Null(backend.StoppedSession);
    }

    [Fact]
    public void Unknown_job_is_not_found_with_detail()
    {
        using var f = new JobFixture();
        var stopped = new StopAgent(f.Store, JobFixture.Operator, new BackendCatalog()).Execute("job_missing");

        Assert.Equal(JobErrors.NotFound, stopped.Error);
        Assert.False(string.IsNullOrEmpty(stopped.Detail));
    }

    // Stands in for JobStore.RevertNativeAttempt, which requeues a running row.
    static void RequeueRow(JobFixture f, string id)
    {
        using var connection = new SqliteConnection($"Data Source={f.DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE jobs SET status='queued' WHERE job_id=$id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    sealed class OwnedBackend : IJobBackend, IInteractiveSessionStop
    {
        public string? StoppedSession { get; private set; }
        public IBackendRun Start(BackendRequest request) => throw new InvalidOperationException("not dispatched");
        public bool HasIdleSession(string sessionId) => StoppedSession is null && sessionId == "native-1";
        public bool StopIdleSession(string sessionId)
        {
            if (StoppedSession is not null || sessionId != "native-1")
            {
                return false;
            }
            StoppedSession = sessionId;
            return true;
        }
        public void StopAllIdleSessions() { }
    }
}
