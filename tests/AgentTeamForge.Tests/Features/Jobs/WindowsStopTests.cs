using System.Diagnostics;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class WindowsStopTests
{
    const uint AssignProcess = 0x1, Query = 0x4, Terminate = 0x8, AllAccess = 0x1F001F;
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One running job of the dispatcher, on a headless or a tab agent.</summary>
    sealed class Running : IDisposable
    {
        public required JobView Job { get; init; }
        public required DispatchJob Dispatcher { get; init; }
        public required Task Attempt { get; init; }
        public required string Correlation { get; init; }
        public required List<Process> Programs { get; init; }
        public WindowsStubBackend? Stub { get; init; }
        public WtInteractiveBackend? Tab { get; init; }
        public required BackendCatalog Catalog { get; init; }

        public void Dispose()
        {
            Dispatcher.Dispose();
            Tab?.Dispose();
        }
    }

    sealed class Reader(bool completed) : IInteractiveTranscriptReader
    {
        public InteractiveTranscript? Read(InteractiveLaunch launch, string correlationMarker, DateTimeOffset started) =>
            new("session-1", completed ? "done" : null, Completed: completed);
        public string? FindPiSessionDirectory(string root, string sessionId) => null;
    }

    /// <summary>A tab control that fails its stop, as the daemon sees an error while it ends the processes.</summary>
    sealed class FailingStop(WtTabControl inner) : IWtTabControl
    {
        public bool Fail { get; set; } = true;
        public void Preflight(InteractiveAgentKind kind) => inner.Preflight(kind);
        public Task StartAsync(InteractiveLaunch launch, string prompt, CancellationToken cancellationToken) => inner.StartAsync(launch, prompt, cancellationToken);
        public bool IsAlive(InteractiveLaunch launch) => inner.IsAlive(launch);
        public string? StartFailure(InteractiveLaunch launch) => inner.StartFailure(launch);
        public bool WrapperExited(InteractiveLaunch launch) => inner.WrapperExited(launch);
        public int? ProcessId(InteractiveLaunch launch) => inner.ProcessId(launch);
        public void StopOwned(InteractiveLaunch launch)
        {
            if (Fail) { throw new IOException("test failure"); }
            inner.StopOwned(launch);
        }
    }

    static async Task<Running> Start(WindowsAgents agents, JobFixture f, bool tab = false, int detached = 1, string key = "run",
        Func<nint>? createJob = null, bool throwOnTerminate = false, Func<WtTabControl, IWtTabControl>? wrap = null,
        Action<string>? beforeStart = null, Func<SubmitJobRequest, JobView>? submit = null, bool completed = false)
    {
        var job = submit?.Invoke(new SubmitJobRequest(key, "work", null, false)) ?? f.Submit(key);
        WindowsStubBackend? stub = null;
        WtInteractiveBackend? interactive = null;
        WtTabControl? control = null;
        if (tab)
        {
            control = agents.Tabs(detached, gap: detached > 0);
            interactive = new WtInteractiveBackend(wrap?.Invoke(control) ?? control, new Reader(completed), InteractiveAgentKind.Claude, agents.Dir);
        }
        else { stub = new WindowsStubBackend(agents, detached) { CreateJob = createJob, ThrowOnTerminate = throwOnTerminate }; }
        var catalog = new BackendCatalog().Register("fake", () => (IJobBackend?)interactive ?? stub!);
        var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        var claim = f.Store.BeginNextAttempt()!;
        agents.Track(claim.Correlation);
        beforeStart?.Invoke(claim.Correlation);
        var attempt = dispatcher.RunAttemptAsync(claim, CancellationToken.None);
        await Bounded.Until(() => f.Store.GetJob(job.JobId)!.SessionId == "session-1", "session");
        List<Process> programs;
        if (tab)
        {
            var launch = WtInteractiveBackend.FindRecoveredLaunch(agents.Dir, InteractiveAgentKind.Claude, job.JobId)!;
            agents.Register(control!, launch);
            await WindowsAgents.AgentReported(launch);
            programs = agents.Detached(launch.AgentName, detached);
        }
        else
        {
            await Bounded.Until(() => stub!.Programs.Count == detached, "programs");
            programs = stub!.Programs;
        }
        return new Running
        {
            Job = job,
            Dispatcher = dispatcher,
            Attempt = attempt,
            Correlation = claim.Correlation,
            Programs = programs,
            Stub = stub,
            Tab = interactive,
            Catalog = catalog,
        };
    }

    static StopJob Stop(JobFixture f, Running r, BoundPrincipal? principal = null) => new(f.Store, principal ?? JobFixture.Operator,
        r.Dispatcher.CancelRunning, stopReconciled: r.Dispatcher.StopReconciled, forgetReconciledOwnership: r.Dispatcher.ForgetReconciledOwnership);

    static StopAgent Agent(JobFixture f, Running r) => new(f.Store, JobFixture.Operator, r.Catalog,
        cancelRunning: r.Dispatcher.CancelRunning, executionStopped: r.Dispatcher.ExecutionStopped);

    static JobResult FollowUp(JobFixture f, string jobId, string key = "after", BoundPrincipal? principal = null) =>
        new FollowUpJob(f.Store, principal ?? JobFixture.Operator, f.Accept(principal: principal)).Execute(new FollowUpRequest(jobId, "go on", key));

    static Task Done(Running r) => r.Attempt.WaitAsync(Bounded.ScenarioDeadline, Ct);

    /// <summary>Gives the run a Job Object handle with only these rights and returns a full one to the same Job Object.</summary>
    static (Func<nint> Limited, Func<nint> Full) Handles(uint access)
    {
        var name = @"Local\atf-test-" + Guid.NewGuid().ToString("N");
        nint full = 0;
        return (() =>
        {
            full = WindowsRunJobs.CreateJobObject(0, name);
            return WindowsRunJobs.OpenJobObject(access, false, name);
        }, () => WindowsRunJobs.OpenJobObject(AllAccess, false, name));
    }

    static JobView View(JobFixture f, string jobId) => f.Get().Execute(jobId).Job!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_ends_a_program_that_left_the_process_tree(bool tab)
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        using var r = await Start(agents, f, tab);

        var stopped = Stop(f, r).Execute(r.Job.JobId);
        var ended = r.Programs[0].HasExited;

        Assert.Equal(("stopped", true), (stopped.Outcome, ended));
        await Done(r);
        Assert.Equal(JobStatus.Cancelled, f.Store.GetJob(r.Job.JobId)!.Status);
        Assert.False(f.Store.IsSessionFenced(r.Job.JobId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Incomplete_stop_names_the_process_and_a_second_stop_completes(bool prFactory)
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var (limited, full) = Handles(AssignProcess | Query);
        using var r = await Start(agents, f, createJob: limited);
        JobResult StopIt() => prFactory ? Agent(f, r).CancelAndClose(r.Job.JobId) : Stop(f, r).Execute(r.Job.JobId);

        var first = StopIt();

        Assert.Equal(JobErrors.OwnershipNotProven, first.Error);
        Assert.Contains($"(PID {r.Programs[0].Id})", first.Detail, StringComparison.Ordinal);
        var job = f.Store.GetJob(r.Job.JobId)!;
        Assert.Equal((JobStatus.NeedsReconciliation, JobReasons.StopIncomplete), (job.Status, job.ReasonCode));
        Assert.True(f.Store.IsSessionFenced(job.JobId));
        Assert.False(r.Programs[0].HasExited);
        await Done(r);

        Assert.NotNull(FollowUp(f, job.JobId).Error);
        Assert.Null(f.Store.BeginNextAttempt());

        WindowsRunJobs.Replace(r.Correlation, full());
        var second = StopIt();

        Assert.Null(second.Error);
        Assert.Equal(prFactory ? "agent_stopped" : "stopped", second.Outcome);
        Assert.True(r.Programs[0].HasExited);
        Assert.False(f.Store.IsSessionFenced(job.JobId));
        Assert.Null(View(f, job.JobId).StopIncomplete);
    }

    /// <summary>Gives the tab of the run a handle that can list its processes but not end them, or a full one.</summary>
    static string JobName(WindowsAgents agents, Running r) =>
        WtTabControl.RunJobName(WtInteractiveBackend.FindRecoveredLaunch(agents.Dir, InteractiveAgentKind.Claude, r.Job.JobId)!.AgentName);

    /// <summary>Gives the tab of the run a handle that can list its processes but not end them, or a full one.</summary>
    static void ReplaceTabHandle(Running r, string jobName, uint access)
    {
        var handle = WindowsRunJobs.OpenJobObject(access, false, jobName);
        Assert.NotEqual(0, handle);
        WindowsRunJobs.Replace(r.Correlation, handle);
    }

    [Fact]
    public async Task Incomplete_stop_of_a_completed_tab_can_be_retried()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        using var r = await Start(agents, f, tab: true, completed: true);
        var jobName = JobName(agents, r);
        await Done(r);
        var result = f.Store.GetJob(r.Job.JobId)!;
        Assert.Equal(JobStatus.Completed, result.Status);
        ReplaceTabHandle(r, jobName, Query);

        // The first stop closes the idle tab; the retry has no idle session left.
        foreach (var attempt in new[] { 1, 2 })
        {
            var stopped = Agent(f, r).Execute(r.Job.JobId);

            Assert.True(stopped.Error == JobErrors.OwnershipNotProven, $"stop {attempt}: {stopped.Outcome}");
            Assert.Contains($"(PID {r.Programs[0].Id})", stopped.Detail, StringComparison.Ordinal);
            Assert.False(r.Programs[0].HasExited);
        }

        ReplaceTabHandle(r, jobName, AllAccess);
        var last = Agent(f, r).Execute(r.Job.JobId);

        Assert.Equal((null, "agent_stopped"), (last.Error, last.Outcome));
        Assert.True(r.Programs[0].HasExited);
        var view = View(f, r.Job.JobId);
        Assert.Null(view.StopIncomplete);
        Assert.Equal((JobStatus.Completed, result.ReasonCode, "done"), (view.Status, view.ReasonCode, view.Result));
    }

    [Fact]
    public async Task Error_while_a_retained_tab_is_closed_is_an_incomplete_stop()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        FailingStop? control = null;
        using var r = await Start(agents, f, tab: true, completed: true, wrap: inner => control = new FailingStop(inner));
        var jobName = JobName(agents, r);
        await Done(r);
        var before = View(f, r.Job.JobId);
        ReplaceTabHandle(r, jobName, Query);
        var survivors = WindowsRunJobs.Check([r.Correlation]).Processes;
        Assert.True(survivors.Count >= 3, string.Join(", ", survivors));

        var stopped = Agent(f, r).Execute(r.Job.JobId);

        Assert.Equal(JobErrors.OwnershipNotProven, stopped.Error);
        Assert.Contains("An error occurred while ATF ended the processes: test failure", stopped.Detail, StringComparison.Ordinal);
        Assert.All(survivors, p => Assert.Contains(p, stopped.Detail, StringComparison.Ordinal));
        var view = View(f, r.Job.JobId);
        Assert.Equal(stopped.Detail, view.StopIncomplete);
        Assert.Equal(stopped.Detail, f.NewStore().IncompleteStop(r.Job.JobId));
        Assert.Equal((before.Status, before.ReasonCode, before.Result), (view.Status, view.ReasonCode, view.Result));

        control!.Fail = false;
        ReplaceTabHandle(r, jobName, AllAccess);
        var second = Agent(f, r).Execute(r.Job.JobId);

        Assert.Equal((null, "agent_stopped"), (second.Error, second.Outcome));
        Assert.All(r.Programs, p => Assert.True(p.HasExited));
        Assert.Null(View(f, r.Job.JobId).StopIncomplete);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Process_of_a_person_in_the_same_folder_still_runs(bool tab, bool nameTaken)
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var person = agents.Person();
        nint taken = 0;
        var wrapped = default(Recording);
        using var r = await Start(agents, f, tab, detached: nameTaken ? 0 : 1, wrap: nameTaken ? inner => wrapped = new Recording(inner, launch =>
        {
            taken = WindowsRunJobs.CreateJobObject(0, WtTabControl.RunJobName(launch.AgentName));
            AssignProcessToJobObject(taken, person.SafeHandle.DangerousGetHandle());
        }) : null);
        if (nameTaken)
        {
            await Bounded.Until(() => File.Exists(wrapped!.Proof), "proof");
            Assert.Equal("unavailable", File.ReadAllText(wrapped!.Proof!).Trim());
            Assert.False(WindowsRunJobs.Has(r.Correlation));
        }

        Assert.Equal("stopped", Stop(f, r).Execute(r.Job.JobId).Outcome);

        Assert.False(person.HasExited);
        Assert.All(r.Programs, p => Assert.True(p.HasExited));
        await Done(r);
        if (taken != 0) { WindowsRunJobs.CloseHandle(taken); }
    }

    /// <summary>Runs an action on the launch before the wrapper starts and remembers where its proof file is.</summary>
    sealed class Recording(WtTabControl inner, Action<InteractiveLaunch> before) : IWtTabControl
    {
        public string? Proof { get; private set; }
        public void Preflight(InteractiveAgentKind kind) => inner.Preflight(kind);
        public Task StartAsync(InteractiveLaunch launch, string prompt, CancellationToken cancellationToken)
        {
            before(launch);
            Proof = Path.ChangeExtension(launch.BootstrapPath, ".proof");
            return inner.StartAsync(launch, prompt, cancellationToken);
        }
        public bool IsAlive(InteractiveLaunch launch) => inner.IsAlive(launch);
        public string? StartFailure(InteractiveLaunch launch) => inner.StartFailure(launch);
        public bool WrapperExited(InteractiveLaunch launch) => inner.WrapperExited(launch);
        public int? ProcessId(InteractiveLaunch launch) => inner.ProcessId(launch);
        public void StopOwned(InteractiveLaunch launch) => inner.StopOwned(launch);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(nint job, nint process);

    [Fact]
    public async Task Answer_and_job_view_name_each_remaining_process()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var (limited, _) = Handles(AssignProcess | Query);
        using var r = await Start(agents, f, detached: 2, createJob: limited);
        var (named, unnamed) = (r.Programs[0].Id, r.Programs[1].Id);
        WindowsRunJobs.NameSeam.Value = pid => pid == unnamed ? null : "ping";

        var stopped = Stop(f, r).Execute(r.Job.JobId);

        var view = View(f, r.Job.JobId).StopIncomplete!;
        Assert.Equal(view, stopped.Detail);
        Assert.StartsWith("The stop is not complete. These processes still run: ", view, StringComparison.Ordinal);
        Assert.EndsWith(". Stop the agent again.", view, StringComparison.Ordinal);
        Assert.Contains($"ping (PID {named})", view, StringComparison.Ordinal);
        Assert.Contains($"PID {unnamed}", view, StringComparison.Ordinal);
        Assert.DoesNotContain($"(PID {unnamed})", view, StringComparison.Ordinal);
        await Done(r);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Error_while_a_tab_job_is_stopped_is_an_incomplete_stop(bool withEntry)
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        FailingStop? control = null;
        using var r = await Start(agents, f, tab: true, wrap: inner => control = new FailingStop(inner));
        if (!withEntry) { WindowsRunJobs.Forget(r.Correlation); }

        var stopped = Stop(f, r).Execute(r.Job.JobId);

        Assert.Equal(JobErrors.OwnershipNotProven, stopped.Error);
        Assert.Contains("An error occurred while ATF ended the processes: test failure", stopped.Detail, StringComparison.Ordinal);
        var job = f.Store.GetJob(r.Job.JobId)!;
        Assert.Equal((JobStatus.NeedsReconciliation, JobReasons.StopIncomplete), (job.Status, job.ReasonCode));
        Assert.True(f.Store.IsSessionFenced(job.JobId));
        if (withEntry) { Assert.True(r.Programs[0].HasExited); }
        control!.Fail = false;
        await Done(r);
    }

    [Fact]
    public async Task Unreadable_job_object_reports_that_the_check_failed()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var (limited, _) = Handles(AssignProcess | Terminate);
        using var r = await Start(agents, f, createJob: limited);

        var stopped = Stop(f, r).Execute(r.Job.JobId);

        Assert.Equal(JobErrors.OwnershipNotProven, stopped.Error);
        Assert.Equal("The stop is not complete. The check of the processes failed. Stop the agent again.", stopped.Detail);
        Assert.True(f.Store.IsSessionFenced(r.Job.JobId));
        Assert.NotNull(FollowUp(f, r.Job.JobId).Error);
        await Done(r);
    }

    [Theory]
    [InlineData("headless")]
    [InlineData("tab")]
    [InlineData("headless error")]
    public async Task Agent_without_a_job_object_is_stopped_as_before(string kind)
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        using (var control = await Start(agents, f, detached: 0, key: "control"))
        {
            Assert.True(WindowsRunJobs.Has(control.Correlation));
            Assert.Equal("stopped", Stop(f, control).Execute(control.Job.JobId).Outcome);
            await Done(control);
        }
        nint taken = 0;
        using var r = await Start(agents, f, tab: kind == "tab", detached: 0, createJob: () => 0,
            throwOnTerminate: kind == "headless error", wrap: kind != "tab" ? null : inner => new Recording(inner,
                launch => taken = CreateEventW(0, true, false, WtTabControl.RunJobName(launch.AgentName))));
        Assert.Equal(RunProof.None, WindowsRunJobs.Check([r.Correlation]).Proof);

        var stopped = Stop(f, r).Execute(r.Job.JobId);

        Assert.Equal("stopped", stopped.Outcome);
        var job = f.Store.GetJob(r.Job.JobId)!;
        Assert.Equal((JobStatus.Cancelled, "stopped"), (job.Status, job.ReasonCode));
        Assert.Equal(kind == "headless error", f.Store.IsSessionFenced(job.JobId));
        Assert.DoesNotContain(f.Store.GetEvents(job.JobId), e => e.Kind.StartsWith("stop_incomplete", StringComparison.Ordinal));
        Assert.Null(View(f, job.JobId).StopIncomplete);
        if (r.Stub is { } stub) { Assert.True(stub.Agent!.HasExited); }
        await Done(r);
        if (taken != 0) { WindowsRunJobs.CloseHandle(taken); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern nint CreateEventW(nint attributes, bool manualReset, bool initialState, string name);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupt_and_timeout_do_not_end_the_job_object(bool interrupt)
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        using var r = await Start(agents, f, submit: interrupt ? null
            : request => f.Accept().Execute(request with { TimeoutSeconds = 8 }).Job!);

        if (interrupt)
        {
            new StopJob(f.Store, JobFixture.Operator, r.Dispatcher.CancelRunning, interruptRunning: r.Dispatcher.InterruptRunning)
                .Execute(r.Job.JobId, interrupt: true);
        }
        await Done(r);

        var job = f.Store.GetJob(r.Job.JobId)!;
        Assert.Equal((JobStatus.Cancelled, interrupt ? "interrupted" : "timeout"), (job.Status, job.ReasonCode));
        Assert.False(r.Programs[0].HasExited);
        var check = WindowsRunJobs.Check([r.Correlation]);
        Assert.Equal(RunProof.Live, check.Proof);
        Assert.Contains(check.Processes, p => p.EndsWith($"(PID {r.Programs[0].Id})", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stop_ends_only_the_processes_of_its_own_job_and_team()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var other = new BoundPrincipal("local-operator", "other-team", "fake-agent");
        using var a = await Start(agents, f, key: "a");
        using var b = await Start(agents, f, key: "b", submit: request => f.Accept(principal: other).Execute(request).Job!);

        var foreign = Stop(f, a, other).Execute(a.Job.JobId);
        var followUp = FollowUp(f, a.Job.JobId, "foreign", other);

        Assert.Equal((JobErrors.NotFound, JobErrors.NotFound), (foreign.Error, followUp.Error));
        Assert.DoesNotContain("PID", foreign.Detail + followUp.Detail, StringComparison.Ordinal);
        Assert.False(a.Programs[0].HasExited);
        Assert.False(b.Programs[0].HasExited);

        Assert.Equal("stopped", Stop(f, a).Execute(a.Job.JobId).Outcome);

        Assert.True(a.Programs[0].HasExited);
        Assert.False(b.Programs[0].HasExited);
        await Done(a);
        Assert.Equal("stopped", Stop(f, b, other).Execute(b.Job.JobId).Outcome);
        await Done(b);
    }
}
