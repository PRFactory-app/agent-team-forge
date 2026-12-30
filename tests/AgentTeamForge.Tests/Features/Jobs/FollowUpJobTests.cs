using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Recovery;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Transport;
using Microsoft.Data.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class FollowUpJobTests
{
    static ScriptedBackend Agent(string sessionId) => new(r =>
    [
        new BackendEvidence.Ack(r.Correlation),
        new BackendEvidence.Session(r.Correlation, r.ResumeSessionId ?? sessionId),
        new BackendEvidence.Result(r.Correlation, "turn done"),
    ]);

    static async Task DispatchNext(JobFixture f, BackendCatalog catalog)
    {
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
    }

    static AcceptJob Accept(JobFixture f, BackendCatalog catalog) =>
        new(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, catalog.Names);

    [Fact]
    public async Task Long_follow_up_is_stored_and_over_limit_is_rejected_clearly()
    {
        using var f = new JobFixture();
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => Agent("sess-long"));
        var parent = Accept(f, catalog).Execute(new SubmitJobRequest("parent", "first", null, false)).Job!;
        await DispatchNext(f, catalog);
        var followUp = new FollowUpJob(f.Store, JobFixture.Operator, Accept(f, catalog));
        var instruction = new string('y', 20_000);

        var accepted = followUp.Execute(new FollowUpRequest(parent.JobId, instruction, "long"));
        var rejected = followUp.Execute(new FollowUpRequest(parent.JobId, new string('y', f.Limits.MaxInstructionChars + 1), "too-long"));

        Assert.Equal("accepted", accepted.Outcome);
        Assert.Equal(instruction, f.Store.GetJob(accepted.Job!.JobId)!.Instruction);
        Assert.Equal(JobErrors.InstructionTooLong, rejected.Error);
    }

    [Fact]
    public async Task Follow_up_of_a_legacy_own_session_job_keeps_its_placement()
    {
        using var f = new JobFixture();
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => Agent("sess-legacy"));
        var legacy = new NewJob(JobFixture.Operator.Principal, JobFixture.Operator.Team, JobFixture.Operator.Agent, AcceptJob.Operation,
            "legacy", "legacy-fingerprint", "first", "behavior=complete;hold=0;herdr_placement=own-session");
        var parent = f.Store.AcceptOrGet(legacy, 10) is Accepted accepted ? accepted.Job : throw new InvalidOperationException("expected acceptance");
        await DispatchNext(f, catalog);

        var child = new FollowUpJob(f.Store, JobFixture.Operator, Accept(f, catalog)).Execute(new FollowUpRequest(parent.JobId, "second", "c"));

        Assert.Equal("accepted", child.Outcome);
        Assert.Equal("own-session", f.Get().Execute(child.Job!.JobId).Job!.HerdrPlacement);
    }

    [Fact]
    public async Task Follow_up_resumes_the_parent_session_on_the_parent_backend_and_cwd()
    {
        using var f = new JobFixture();
        using var cwd = new TempStateDir();
        var claude = Agent("sess-1");
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => Agent("wrong")).Register(BackendCatalog.Claude, () => claude);
        var accept = Accept(f, catalog);

        var parent = accept.Execute(new SubmitJobRequest("p", "first", null, false) { Backend = BackendCatalog.Claude, Cwd = cwd.Path }).Job!;
        await DispatchNext(f, catalog);
        Assert.Equal("sess-1", f.Get().Execute(parent.JobId).Job!.SessionId);

        var followUp = new FollowUpJob(f.Store, JobFixture.Operator, accept);
        var child = followUp.Execute(new FollowUpRequest(parent.JobId, "second", "c"));
        Assert.Equal("accepted", child.Outcome);
        Assert.Equal("existing", followUp.Execute(new FollowUpRequest(parent.JobId, "second", "c")).Outcome);
        await DispatchNext(f, catalog);

        var resumed = claude.Started[1];
        Assert.Equal("sess-1", resumed.ResumeSessionId);
        Assert.Equal(cwd.Path, resumed.WorkingDirectory);
        var view = f.Get().Execute(child.Job!.JobId).Job!;
        Assert.Equal((JobStatus.Completed, BackendCatalog.Claude, parent.JobId, "sess-1"), (view.Status, view.Backend, view.ParentJobId, view.SessionId));
    }

    [Fact]
    public async Task Interrupt_cancels_running_turn_and_resumes_its_session()
    {
        using var f = new JobFixture();
        var running = new ScriptedBackend(r => [new BackendEvidence.Session(r.Correlation, "same-session")]) { Hangs = true };
        var parent = f.Submit("parent");
        using var dispatcher = new DispatchJob(f.Store, running, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        var attempt = dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        await Bounded.Until(() => f.Store.GetJob(parent.JobId)!.SessionId == "same-session", "session evidence");

        var followUp = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept(), dispatcher.InterruptRunning);
        Assert.Equal(JobErrors.ParentNotReady,
            followUp.Execute(new FollowUpRequest(parent.JobId, "wait", "not-interrupting")).Error);
        Assert.Equal(JobStatus.Running, f.Store.GetJob(parent.JobId)!.Status);
        Assert.Equal(0, running.Terminations);

        var child = followUp.Execute(new FollowUpRequest(parent.JobId, "new prompt", "child") { Interrupt = true });
        Assert.Equal("accepted", child.Outcome);
        await attempt.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
        var cancelled = f.Store.GetJob(parent.JobId)!;
        Assert.Equal((JobStatus.Cancelled, "interrupted"), (cancelled.Status, cancelled.ReasonCode));
        Assert.Equal("interrupted", f.Store.GetRuns(parent.JobId).Single().ReasonCode);
        Assert.Equal(1, running.Terminations);

        var resumed = Agent("ignored");
        using var next = new DispatchJob(f.Store, resumed, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await next.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        Assert.Equal("same-session", resumed.Started.Single().ResumeSessionId);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(child.Job!.JobId)!.Status);
    }

    [Fact]
    public async Task Interrupt_racing_completion_always_accepts_the_follow_up()
    {
        using var f = new JobFixture();
        using var finish = new ManualResetEventSlim();
        IEnumerable<BackendEvidence> Script(BackendRequest request)
        {
            yield return new BackendEvidence.Session(request.Correlation, "race-session");
            finish.Wait(Bounded.ScenarioDeadline);
            yield return new BackendEvidence.Result(request.Correlation, "done");
        }

        var backend = new ScriptedBackend(Script);
        var parent = f.Submit("parent");
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        var attempt = Task.Run(() => dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None), TestContext.Current.CancellationToken);
        await Bounded.Until(() => f.Store.GetJob(parent.JobId)!.SessionId == "race-session", "session evidence");
        // Let the cancelled run finish cleanup before its interrupt callback.
        // This used to miss the active-run map and leave the session fenced.
        var followUp = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept(), id =>
        {
            finish.Set();
            attempt.GetAwaiter().GetResult();
            dispatcher.InterruptRunning(id);
        });
        var pending = Task.Run(() => followUp.Execute(new FollowUpRequest(parent.JobId, "after", "child") { Interrupt = true }), TestContext.Current.CancellationToken);
        var child = await pending;
        await attempt.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
        Assert.Equal("accepted", child.Outcome);
        Assert.Equal(JobStatus.Cancelled, f.Store.GetJob(parent.JobId)!.Status);
        Assert.Equal("race-session", f.Store.GetJob(parent.JobId)!.SessionId);
        var resumed = Agent("unused");
        using var next = new DispatchJob(f.Store, resumed, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await next.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        Assert.Equal("race-session", resumed.Started.Single().ResumeSessionId);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(child.Job!.JobId)!.Status);
    }

    [Fact]
    public void Follow_up_is_refused_until_the_parent_has_finished_with_a_session()
    {
        using var f = new JobFixture();
        var accept = f.Accept();
        var parent = f.Submit("p");
        var followUp = new FollowUpJob(f.Store, JobFixture.Operator, accept);

        Assert.Equal(JobErrors.ParentNotReady, followUp.Execute(new FollowUpRequest(parent.JobId, "next", "c")).Error);
        Assert.Equal(JobErrors.NotFound, followUp.Execute(new FollowUpRequest("job_missing", "next", "c")).Error);
        Assert.Equal(1, f.Store.CountUnattemptedIntents());
    }

    [Fact]
    public async Task Failed_parent_with_a_session_can_be_followed_up()
    {
        using var f = new JobFixture();
        var backend = Agent("sess-failed");
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => backend);
        var accept = Accept(f, catalog);
        var parent = accept.Execute(new SubmitJobRequest("p", "first", null, false)).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(f.Store.RecordSession(run, "sess-failed"));
        Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.Failed, "test_failure"));

        var child = new FollowUpJob(f.Store, JobFixture.Operator, accept).Execute(new FollowUpRequest(parent.JobId, "next", "c"));
        Assert.Equal("accepted", child.Outcome);
        await DispatchNext(f, catalog);
        Assert.Equal("sess-failed", backend.Started.Single().ResumeSessionId);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(child.Job!.JobId)!.Status);
    }

    [Fact]
    public async Task Deferred_follow_up_on_a_running_native_child_queues_and_runs_once_after_it()
    {
        using var f = new JobFixture();
        var backend = new ScriptedBackend(r => [new BackendEvidence.Session(r.Correlation, "thread-live")]) { Hangs = true };
        var catalog = new BackendCatalog().Register(BackendCatalog.Codex, () => backend);
        var accept = Accept(f, catalog);
        var parent = accept.Execute(new SubmitJobRequest("p", "first", null, false) { Backend = BackendCatalog.Codex, TargetAgent = "live" }).Job!;
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        var parentRun = dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        await Bounded.Until(() => f.Store.GetJob(parent.JobId)?.SessionId == "thread-live", "session binding");
        var follow = new FollowUpJob(f.Store, JobFixture.Operator, accept);
        var child = follow.Execute(new FollowUpRequest(parent.JobId, "second", "c1") { Defer = true }).Job!;
        var childClaim = f.Store.BeginNativeCodexAttempt(_ => true, "/tmp/codex-home")!;
        Assert.Equal(JobStatus.Running, f.Store.GetJob(child.JobId)!.Status);

        // The child's native turn is still unacknowledged: defer queues behind it, a plain follow-up is refused.
        Assert.Equal(JobErrors.ParentNotReady, follow.Execute(new FollowUpRequest(child.JobId, "now", "c2-now")).Error);
        var queued = follow.Execute(new FollowUpRequest(child.JobId, "third", "c2") { Defer = true });
        Assert.Equal("accepted", queued.Outcome);
        Assert.Equal(JobStatus.Queued, queued.Job!.Status);
        Assert.Null(f.Store.BeginNativeCodexAttempt(_ => true, "/tmp/codex-home"));
        Assert.Null(f.Store.BeginNextAttempt());

        Assert.True(f.Store.SettleNativeAttempt(child.JobId, childClaim.Correlation, "second done"));
        Assert.Equal(queued.Job.JobId, f.Store.BeginNativeCodexAttempt(_ => true, "/tmp/codex-home")!.Job.JobId);
        Assert.Null(f.Store.BeginNativeCodexAttempt(_ => true, "/tmp/codex-home"));
        Assert.Null(f.Store.BeginNextAttempt());

        dispatcher.CancelRunning(parent.JobId);
        await parentRun.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Reconciliation_waits_for_the_marked_process_and_allows_follow_up_after_recovery()
    {
        using var f = new JobFixture();
        var accept = f.Accept();
        var parent = f.Submit("p");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(f.Store.RecordSession(run, "sess-uncertain"));
        var info = new ProcessStartInfo(MarkerVisibleExecutable.Sleep) { UseShellExecute = false };
        info.ArgumentList.Add("300");
        OrphanedBackendProcess.Mark(info, claim.Correlation);
        using var process = Process.Start(info)!;
        try
        {
            f.Store.RecordBackendEvidence(run, process.Id, acked: false);
            Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "daemon_restart_uncertain"));
            var followUp = new FollowUpJob(f.Store, JobFixture.Operator, accept);
            Assert.Equal(JobErrors.ParentNotReady, followUp.Execute(new FollowUpRequest(parent.JobId, "next", "c")).Error);

            new RecoverOnStartup(f.Store).Execute();
            Assert.True(process.WaitForExit(5000));
            Assert.Equal("accepted", followUp.Execute(new FollowUpRequest(parent.JobId, "next", "c")).Outcome);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
    }

    [Fact]
    public void Owned_marked_system_process_keeps_the_parent_fenced_until_it_exits()
    {
        // macOS hides a system tool's environment, so its marker is unreadable: the owned PID alone must fence.
        using var f = new JobFixture();
        var accept = f.Accept();
        var parent = f.Submit("p");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(f.Store.RecordSession(run, "sess-hidden"));
        var info = new ProcessStartInfo("sleep") { UseShellExecute = false };
        info.ArgumentList.Add("300");
        OrphanedBackendProcess.Mark(info, claim.Correlation);
        using var process = Process.Start(info)!;
        try
        {
            f.Store.RecordBackendEvidence(run, process.Id, acked: false);
            Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "daemon_restart_uncertain"));
            var followUp = new FollowUpJob(f.Store, JobFixture.Operator, accept);
            Assert.Equal(JobErrors.ParentNotReady, followUp.Execute(new FollowUpRequest(parent.JobId, "next", "c")).Error);

            process.Kill();
            Assert.True(process.WaitForExit(5000));
            Assert.Equal("accepted", followUp.Execute(new FollowUpRequest(parent.JobId, "next", "c")).Outcome);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
    }

    [Fact]
    public void Reconciliation_without_an_owned_pid_is_never_revived()
    {
        // A Herdr TUI is owned by the Herdr server: no pid and no scannable marker,
        // so a quiet /proc scan does not prove the agent is idle.
        using var f = new JobFixture();
        var accept = f.Accept();
        var parent = f.Submit("p");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(f.Store.RecordSession(run, "sess-herdr"));
        Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "interactive_agent_blocked"));

        Assert.Equal(JobErrors.ParentNotReady,
            new FollowUpJob(f.Store, JobFixture.Operator, accept).Execute(new FollowUpRequest(parent.JobId, "next", "c")).Error);
        Assert.Equal(0, f.Store.CountUnattemptedIntents());

        // An interrupt that saw the parent running skipped the idle check, so the
        // acceptance transaction must not take the parent's later uncertain end.
        var interrupt = new NewJob(JobFixture.Operator.Principal, JobFixture.Operator.Team, JobFixture.Operator.Agent,
            FollowUpJob.Operation, "i", "fp", "next", "options")
        { ParentJobId = parent.JobId, InterruptParent = true };
        Assert.True(f.Store.AcceptOrGet(interrupt, 10) is ParentNotReady);
    }

    [Fact]
    public async Task Missing_codex_session_fails_with_session_expired()
    {
        using var f = new JobFixture();
        using var dir = new TempStateDir();
        var script = dir.File("codex-missing");
        FakeExecutable.Write(script, "#!/bin/sh\necho 'Error: thread/resume failed: no rollout found for thread id' >&2\nexit 1\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var initial = new BackendCatalog().Register(BackendCatalog.Codex, () => Agent("missing-id"));
        var accept = Accept(f, initial);
        var parent = accept.Execute(new SubmitJobRequest("p", "first", null, false) { Backend = BackendCatalog.Codex }).Job!;
        await DispatchNext(f, initial);
        var child = new FollowUpJob(f.Store, JobFixture.Operator, accept).Execute(new FollowUpRequest(parent.JobId, "next", "c")).Job!;

        await DispatchNext(f, new BackendCatalog().Register(BackendCatalog.Codex, () => new CodexExecBackend(script)));

        var stored = f.Store.GetJob(child.JobId)!;
        Assert.Equal((JobStatus.Failed, JobErrors.SessionExpired), (stored.Status, stored.ReasonCode));
    }

    [Fact]
    public async Task Dispatch_runs_the_backend_named_by_the_job()
    {
        using var f = new JobFixture();
        var fake = Agent("f");
        var claude = Agent("c");
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => fake).Register(BackendCatalog.Claude, () => claude);

        Accept(f, catalog).Execute(new SubmitJobRequest("k", "x", null, false) { Backend = BackendCatalog.Claude });
        await DispatchNext(f, catalog);

        Assert.Single(claude.Started);
        Assert.Empty(fake.Started);
        Assert.Equal(JobErrors.BackendUnavailable,
            Accept(f, catalog).Execute(new SubmitJobRequest("k2", "x", null, false) { Backend = BackendCatalog.Codex }).Error);
    }

    [Fact]
    public async Task A_job_whose_backend_is_no_longer_configured_fails_without_starting()
    {
        using var f = new JobFixture();
        var catalog = new BackendCatalog().Register(BackendCatalog.Pi, () => Agent("p"));
        var job = Accept(f, catalog).Execute(new SubmitJobRequest("k", "x", null, false) { Backend = BackendCatalog.Pi }).Job!;

        await DispatchNext(f, new BackendCatalog());

        var stored = f.Store.GetJob(job.JobId)!;
        Assert.Equal((JobStatus.Failed, "backend_unavailable"), (stored.Status, stored.ReasonCode));
    }

    [Fact]
    public async Task Interrupt_kills_escaped_descendants_even_when_the_turn_ends_before_cancel()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var f = new JobFixture();
        var backend = new EscapingChildBackend();
        var parent = f.Submit("parent");
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        var attempt = Task.Run(() => dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None), TestContext.Current.CancellationToken);
        await Bounded.Until(() => f.Store.GetJob(parent.JobId)!.SessionId == "escape-session", "session evidence");
        try
        {
            var followUp = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept(), dispatcher.InterruptRunning);
            Assert.Equal("accepted", followUp.Execute(new FollowUpRequest(parent.JobId, "next", "child") { Interrupt = true }).Outcome);
            await attempt.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);

            Assert.True(SpinWait.SpinUntil(() => !IsAlive(backend.Escaped), TimeSpan.FromSeconds(10)));
        }
        finally
        {
            try { Process.GetProcessById(backend.Escaped).Kill(); } catch (ArgumentException) { } catch (InvalidOperationException) { }
        }
    }

    static bool IsAlive(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[(stat.LastIndexOf(')') + 2)..][0] != 'Z';
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>A marked child whose descendant left its process group; the turn ends on kill.</summary>
    sealed class EscapingChildBackend : IJobBackend
    {
        public int Escaped { get; private set; }

        public IBackendRun Start(BackendRequest request)
        {
            var info = new ProcessStartInfo("/bin/sh", ["-c", "(setsid sleep 300 & echo $!); exec sleep 300"]) { RedirectStandardOutput = true };
            OrphanedBackendProcess.Mark(info, request.Correlation);
            var process = Process.Start(info)!;
            Escaped = int.Parse(process.StandardOutput.ReadLine()!, System.Globalization.CultureInfo.InvariantCulture);
            return new Run(process, request.Correlation);
        }

        sealed class Run(Process process, string correlation) : IBackendRun
        {
            readonly ManualResetEventSlim _disposed = new();

            public int? ProcessId => process.Id;

            public Task DeliverAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public async IAsyncEnumerable<BackendEvidence> ReadEvidenceAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                yield return new BackendEvidence.Session(correlation, "escape-session");
                await process.WaitForExitAsync(CancellationToken.None);
                yield return new BackendEvidence.EndOfOutput();
            }

            public void TerminateOwnedChild()
            {
                OwnedProcessTermination.Kill(process);
                // Hold the interrupter until the attempt has fully ended, as a slow kill would.
                _disposed.Wait(TimeSpan.FromSeconds(5));
            }

            public ValueTask DisposeAsync()
            {
                _disposed.Set();
                process.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>P runs with a session, and ordinary messages wait behind it in the order given.</summary>
    static (JobView P, RunRef Run, FollowUpJob Follow, List<string> Waiting) Queue(JobFixture f, params string[] waiting)
    {
        var p = f.Submit("p");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(p.JobId, claim.RunId, claim.Generation, claim.Correlation);
        f.Store.RecordSession(run, "native");
        var follow = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept());
        var ids = new List<string>();
        foreach (var name in waiting) { ids.Add(Add(follow, ids.Count == 0 ? p.JobId : ids[^1], name, first: false)); }
        return (p, run, follow, ids);
    }

    static string Add(FollowUpJob follow, string parent, string name, bool first)
    {
        var result = follow.Execute(new FollowUpRequest(parent, name, name) { Defer = true, QueueFirst = first });
        Assert.Null(result.Error);
        return result.Job!.JobId;
    }

    static List<string> Drain(JobFixture f)
    {
        var order = new List<string>();
        while (f.Store.BeginNextAttempt() is { } claim)
        {
            var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
            f.Store.RecordSession(run, "native");
            Assert.True(f.Store.Complete(run, "done"));
            order.Add(claim.Job.JobId);
        }
        return order;
    }

    [Fact]
    public void Queue_first_goes_before_waiting_turns_and_leaves_no_prune_cycle()
    {
        using var f = new JobFixture();
        var (p, run, follow, waiting) = Queue(f, "a", "b");

        var m = Add(follow, waiting[1], "m", first: true);

        Assert.Equal(p.JobId, f.Store.GetJob(m)!.ParentJobId);
        using (var connection = f.Database.OpenConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT requested_parent_job_id FROM jobs WHERE job_id IN ($m,$a,$b) ORDER BY rowid";
            command.Parameters.AddWithValue("$m", m);
            command.Parameters.AddWithValue("$a", waiting[0]);
            command.Parameters.AddWithValue("$b", waiting[1]);
            using var reader = command.ExecuteReader();
            var requested = new List<string>();
            while (reader.Read()) { requested.Add(reader.GetString(0)); }
            Assert.Equal([p.JobId, waiting[0], p.JobId], requested);
        }
        f.Store.Complete(run, "done");
        Assert.Equal([m, waiting[0], waiting[1]], Drain(f));
        Assert.Equal(4, new PruneJobs(f.Database).Execute(DateTimeOffset.UtcNow.AddMinutes(1), dryRun: false).Count);
    }

    [Fact]
    public void Second_queue_first_goes_behind_the_first_and_before_waiting_turns()
    {
        using var f = new JobFixture();
        var (_, run, follow, waiting) = Queue(f, "a", "b");

        var m1 = Add(follow, waiting[1], "m1", first: true);
        var m2 = Add(follow, waiting[1], "m2", first: true);
        f.Store.Complete(run, "done");

        Assert.Equal([m1, m2, waiting[0], waiting[1]], Drain(f));
    }

    [Fact]
    public void Later_message_joins_the_end_of_a_queue_changed_by_queue_first()
    {
        using var f = new JobFixture();
        var (_, run, follow, waiting) = Queue(f, "a", "b");
        var m = Add(follow, waiting[1], "m", first: true);

        var c = Add(follow, waiting[1], "c", first: false);

        Assert.Equal(waiting[1], f.Store.GetJob(c)!.ParentJobId);
        f.Store.Complete(run, "done");
        Assert.Equal([m, waiting[0], waiting[1], c], Drain(f));
    }

    [Fact]
    public void Queue_first_does_not_overtake_or_relink_a_queued_answer_turn()
    {
        using var f = new JobFixture();
        var (p, run, follow, _) = Queue(f);
        // An answer turn has no Defer; it is accepted while its parent's session is idle, so build it from a finished job.
        f.Store.Complete(run, "done");
        var answer = follow.Execute(new FollowUpRequest(p.JobId, "answer", "answer")).Job!.JobId;
        var a = Add(follow, answer, "a", first: false);

        var m = Add(follow, a, "m", first: true);

        Assert.Equal(p.JobId, f.Store.GetJob(answer)!.ParentJobId);
        Assert.Equal([answer, m, a], Drain(f));
    }

    static (string State, int? Position, string? JobInFront)? Place(JobView view) =>
        view.Queue is { } queue ? (queue.State, queue.Position, queue.JobInFront) : null;

    static (string State, int? Position, string? JobInFront)? Waits(int position, string jobInFront) => ("waiting", position, jobInFront);

    static void AssertPlace(JobFixture f, string jobId, (string State, int? Position, string? JobInFront)? expected) =>
        Assert.Equal(expected, Place(f.Get().Execute(jobId).Job!));

    static FollowUpJob Interrupting(JobFixture f) => new(f.Store, JobFixture.Operator, f.Accept(), _ => { });

    static JobStore FailingPlaceRead(JobFixture f) => new(f.Database, new DurabilityCheckpoints(point =>
    {
        if (point == DurabilityCheckpoints.QueuePlaceRead)
        {
            throw new SqliteException("injected", 1);
        }
    }));

    static string Finish(JobFixture f, JobStatusEnd end, RunRef run)
    {
        if (end == JobStatusEnd.Completed) { Assert.True(f.Store.Complete(run, "done")); }
        else { Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "daemon_restart_uncertain")); }
        return run.JobId;
    }

    public enum JobStatusEnd { Completed, Uncertain }

    [Fact]
    public void Six_follow_ups_to_a_busy_agent_show_places_one_to_six()
    {
        using var f = new JobFixture();
        var (p, _, follow, _) = Queue(f);
        var inFront = p.JobId;

        for (var place = 1; place <= 6; place++)
        {
            var job = follow.Execute(new FollowUpRequest(p.JobId, "m" + place, "m" + place) { Defer = true }).Job!;

            Assert.Equal(Waits(place, inFront), Place(job));
            inFront = job.JobId;
        }
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("interrupted")]
    [InlineData("unfenced")]
    public void Follow_up_to_an_idle_agent_shows_no_queue(string parentState)
    {
        using var f = new JobFixture();
        var (p, run, _, _) = Queue(f);
        var follow = Interrupting(f);
        if (parentState == "completed") { Finish(f, JobStatusEnd.Completed, run); }
        if (parentState == "unfenced")
        {
            Finish(f, JobStatusEnd.Uncertain, run);
            f.Store.ReconcileStoppedJob(p.JobId);
        }

        var result = follow.Execute(new FollowUpRequest(p.JobId, "next", "next") { Interrupt = parentState == "interrupted" });

        Assert.Equal("accepted", result.Outcome);
        Assert.Null(result.Job!.Queue);
        AssertPlace(f, result.Job.JobId, null);
    }

    [Fact]
    public void Interrupt_waits_behind_older_follow_ups()
    {
        using var f = new JobFixture();
        var (p, _, _, waiting) = Queue(f, "a", "b");

        var child = Interrupting(f).Execute(new FollowUpRequest(p.JobId, "now", "now") { Interrupt = true }).Job!;

        Assert.Equal(Waits(2, waiting[1]), Place(child));
        f.Store.ReconcileStoppedJob(p.JobId);
        Assert.Equal([waiting[0], waiting[1], child.JobId], Drain(f));
    }

    [Theory]
    [InlineData("ends")]
    [InlineData("stopped")]
    [InlineData("expires")]
    [InlineData("priority")]
    public void Get_job_shows_the_new_place_after_the_queue_changes(string change)
    {
        using var f = new JobFixture();
        var (p, run, follow, _) = Queue(f);
        // All address the running turn, so a stop of it cancels none of the other waiting turns.
        var a = follow.Execute(new FollowUpRequest(p.JobId, "a", "a")
        {
            Defer = true,
            QueueTtlSeconds = change == "expires" ? 1 : null,
        }).Job!.JobId;
        var b = Add(follow, p.JobId, "b", first: false);
        var c = Add(follow, p.JobId, "c", first: false);
        AssertPlace(f, b, Waits(2, a));
        AssertPlace(f, c, Waits(3, b));

        switch (change)
        {
            case "ends":
                Finish(f, JobStatusEnd.Completed, run);
                AssertPlace(f, a, null);
                AssertPlace(f, b, Waits(1, a));
                AssertPlace(f, c, Waits(2, b));
                break;
            case "stopped":
                new StopJob(f.Store, JobFixture.Operator, _ => { }).Execute(a);
                AssertPlace(f, b, Waits(1, p.JobId));
                AssertPlace(f, c, Waits(2, b));
                break;
            case "expires":
                Thread.Sleep(1100);
                Assert.Equal([a], f.Store.ExpireQueued());
                AssertPlace(f, b, Waits(1, p.JobId));
                AssertPlace(f, c, Waits(2, b));
                break;
            default:
                var m = Add(follow, p.JobId, "m", first: true);
                AssertPlace(f, m, Waits(1, p.JobId));
                AssertPlace(f, a, Waits(2, m));
                AssertPlace(f, b, Waits(3, a));
                AssertPlace(f, c, Waits(4, b));
                break;
        }
    }

    [Fact]
    public void Get_job_shows_no_queue_without_a_turn_in_front()
    {
        using var f = new JobFixture();
        var first = f.Submit("first");
        AssertPlace(f, first.JobId, null);
        var claim = f.Store.BeginNextAttempt()!;
        AssertPlace(f, first.JobId, null);
        Finish(f, JobStatusEnd.Completed, new RunRef(first.JobId, claim.RunId, claim.Generation, claim.Correlation));
        AssertPlace(f, first.JobId, null);
    }

    [Fact]
    public void Retry_with_the_same_key_shows_the_present_place()
    {
        using var f = new JobFixture();
        var (p, run, follow, waiting) = Queue(f, "a");
        var request = new FollowUpRequest(p.JobId, "b", "b") { Defer = true };
        var accepted = follow.Execute(request).Job!;
        Assert.Equal(Waits(2, waiting[0]), Place(accepted));
        Finish(f, JobStatusEnd.Completed, run);
        var jobs = f.Store.ListJobs(JobFixture.Operator.Principal, JobFixture.Operator.Team, 200).Count;

        var retry = follow.Execute(request);

        Assert.Equal("existing", retry.Outcome);
        Assert.Equal(accepted.JobId, retry.Job!.JobId);
        Assert.Equal(Waits(1, waiting[0]), Place(retry.Job));
        Assert.Equal(jobs, f.Store.ListJobs(JobFixture.Operator.Principal, JobFixture.Operator.Team, 200).Count);
    }

    [Fact]
    public void Failed_place_read_keeps_the_accepted_job_and_reports_unknown()
    {
        using var f = new JobFixture();
        var (p, _, _, _) = Queue(f);
        var store = FailingPlaceRead(f);
        var follow = new FollowUpJob(store, JobFixture.Operator, f.Accept(store));

        var result = follow.Execute(new FollowUpRequest(p.JobId, "a", "a") { Defer = true });

        Assert.Equal("accepted", result.Outcome);
        Assert.Equal(("unknown", null, null), Place(result.Job!));
        AssertPlace(f, result.Job!.JobId, Waits(1, p.JobId));
        var view = new GetJob(store, JobFixture.Operator).Execute(result.Job.JobId).Job!;
        Assert.Equal(JobStatus.Queued, view.Status);
        Assert.Equal(("unknown", null, null), Place(view));
    }

    [Fact]
    public void Get_job_shows_the_place_behind_a_job_that_needs_reconciliation()
    {
        using var f = new JobFixture();
        var (p, run, _, waiting) = Queue(f, "a");

        Finish(f, JobStatusEnd.Uncertain, run);

        var view = f.Get().Execute(waiting[0]).Job!;
        Assert.Equal(Waits(1, p.JobId), Place(view));
        Assert.Equal("parent_needs_reconciliation", view.ReasonCode);
    }

    [Fact]
    public void Queue_adds_only_one_member_to_the_job_json()
    {
        var view = new JobView("job_2", JobStatus.Queued, null, null, 0) { ParentJobId = "job_1", SessionId = "s" };
        static JsonObject Members(JobView job) => JsonSerializer.SerializeToNode(job, IpcJson.Default.JobView)!.AsObject();

        var with = Members(view with { Queue = new JobQueue("waiting", 1, "job_1") });
        var without = Members(view);

        var expected = JsonNode.Parse("""{"state":"waiting","position":1,"job_in_front":"job_1"}""");
        Assert.True(JsonNode.DeepEquals(expected, with["queue"]), with.ToJsonString());
        Assert.True(with.Remove("queue"));
        Assert.True(JsonNode.DeepEquals(without, with), with.ToJsonString());
    }

    [Fact]
    public void Follow_up_is_accepted_when_the_uncertain_agent_is_proven_idle()
    {
        using var f = new JobFixture();
        var (p, run, _, waiting) = Queue(f, "a");
        Assert.True(f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "interactive_completion_unobserved"));
        var follow = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept(), reconcileIdleInteractive: j => f.Store.SettleInterrupted(j.JobId));

        var result = follow.Execute(new FollowUpRequest(waiting[0], "b", "b") { Defer = true });

        Assert.Equal("accepted", result.Outcome);
        Assert.Equal(JobStatus.Failed, f.Store.GetJob(p.JobId)!.Status);
    }
}
