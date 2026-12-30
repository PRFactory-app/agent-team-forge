using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Business.Features.Wake;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>
/// Dispatcher: claims unattempted intents and runs up to
/// <see cref="SpikeLimits.MaxConcurrentJobs"/> attempts at once (the store keeps
/// turns on one native session serial). Each attempt commits its start before any
/// backend effect and turns backend evidence into exactly one fenced terminal
/// write. One deadline bounds the whole effect of an attempt: start, delivery
/// and evidence reading. A job timeout takes precedence over the daemon runtime.
/// </summary>
public sealed class DispatchJob : IDisposable
{
    /// <summary>Upper bound for a configured maximum runtime.</summary>
    public static readonly TimeSpan MaxAllowedRuntime = TimeSpan.FromHours(24);

    readonly SemaphoreSlim _signal = new(0);
    readonly CancellationTokenSource _halted = new();
    readonly ConcurrentDictionary<string, ActiveRun> _running = new();
    readonly ConcurrentDictionary<string, IBackendRun> _reconciledWindows = new();
    readonly ConcurrentDictionary<string, InteractiveBackgroundWait> _nativeBackgroundWaits = new();
    readonly ConcurrentDictionary<string, Task> _nativeInterruptDrivers = new();

    /// <summary>How long a native Claude turn may wait idle on its own background task (ATF_BACKGROUND_WAIT_MINUTES).</summary>
    internal TimeSpan NativeBackgroundWaitLimit { get; init; } = InteractiveBackgroundWait.DefaultLimit;
    internal TimeSpan InteractiveTurnLimit { get; init; } = MaxAllowedRuntime;
    IReadOnlyList<string> _restartJobs = [];
    readonly TaskCompletionSource _restartResolved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Lock _reapGate = new();
    readonly List<HeadlessRun> _headless = [];
    readonly SemaphoreSlim _claimGate = new(1, 1);
    readonly Lock _haltClaimGate = new();
    // Orders an operator release of N5 against the one codex queue call of an attempt.
    readonly Lock _nativeSubmitGate = new();
    readonly JobStore store;
    readonly BackendCatalog backends;
    readonly SpikeLimits limits;
    readonly DurabilityCheckpoints checkpoints;
    readonly AdmissionGate admission;
    readonly Action<string> log;
    readonly JobLogs? jobLogs;
    readonly ManagedChildContext? childContext;
    readonly string? piHome;
    readonly string sandboxDirectory;
    readonly string? stateRoot;
    readonly string codexHome = CodexPaths.Home(Environment.GetEnvironmentVariable, Environment.CurrentDirectory);
    internal Func<string, string, string, CancellationToken, Task<CodexSubmission>> SubmitNativeCodex { get; init; } = CodexQueueWake.SubmitAsync;
    /// <summary>This machine's sandbox settings, read at each sandboxed launch so a change applies to the next launch.</summary>
    /// <summary>The downloaded approved mockup that a job's agent may read, or null (PRFactory connector).</summary>
    public Func<string, string?> ApprovedMockup { get; set; } = static _ => null;
    /// <summary>Why the checkout of a connector job is not ready for its next turn, or null. A text refuses the turn.</summary>
    public Func<JobRecord, string?>? CheckoutProblem { get; set; }
    public Func<SandboxSettings> SandboxSettings { get; init; } = () => Agents.Backends.SandboxSettings.Default;
    string? _haltReason;

    /// <summary>Single-backend convenience: serves jobs whose backend is "fake".</summary>
    public DispatchJob(JobStore store, IJobBackend backend, SpikeLimits limits, DurabilityCheckpoints checkpoints, AdmissionGate admission, Action<string> log, JobLogs? jobLogs = null)
        : this(store, new BackendCatalog().Register(BackendCatalog.Fake, () => backend), limits, checkpoints, admission, log, jobLogs)
    {
    }

    public DispatchJob(JobStore store, BackendCatalog backends, SpikeLimits limits, DurabilityCheckpoints checkpoints, AdmissionGate admission, Action<string> log, JobLogs? jobLogs = null, ManagedChildContext? childContext = null, string? piHome = null, string? stateRoot = null)
    {
        // Validated before the daemon reports readiness; CancelAfter would otherwise fault the loop.
        if (limits.MaxFakeRuntime <= TimeSpan.Zero || limits.MaxFakeRuntime > MaxAllowedRuntime)
        {
            throw new ArgumentOutOfRangeException(nameof(limits), limits.MaxFakeRuntime, "max runtime must be positive and bounded");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxConcurrentJobs, 1, nameof(limits));

        this.store = store;
        this.backends = backends;
        this.limits = limits;
        this.checkpoints = checkpoints;
        this.admission = admission;
        this.log = log;
        this.jobLogs = jobLogs;
        this.childContext = childContext;
        this.piHome = piHome;
        this.stateRoot = stateRoot;
        sandboxDirectory = Path.Combine(stateRoot ?? Path.Combine(Path.GetTempPath(), "atf-sandbox"), "sandbox");
    }

    /// <summary>
    /// Why the dispatcher stopped claiming work (terminal_write_failed or
    /// dispatcher_fault); null while healthy. Setting it closes admission at the
    /// same instant and stops in-flight attempts as a shutdown would (left
    /// started); <see cref="RunAsync"/> then returns and the host exits
    /// unhealthy. Restart quarantines those runs.
    /// </summary>
    public string? HaltReason => Volatile.Read(ref _haltReason);

    public bool Halted => HaltReason is not null;

    public void Signal() => _signal.Release();

    public void RestoreAfterRestart(IReadOnlyList<string> jobIds) => _restartJobs = jobIds;

    /// <summary>
    /// Completes once <see cref="RunAsync"/> has failed, fenced or reattached every restart candidate
    /// and recovered pane owners. Until then a read would report the pre-recovery quarantine state.
    /// </summary>
    public Task RestartResolved => _restartResolved.Task;

    /// <summary>Optional owner admission (PRFactory authority, account windows); false leaves the job queued.</summary>
    public Func<string, bool>? LaunchGate { get; set; }

    /// <summary>Only a recently polling child bridge can take the Claude mailbox.</summary>
    public Func<string, string, string, bool>? ClaudeBridgeReady { get; set; }

    /// <summary>Observes backend-owned agent errors after the failed turn has ended (account-limit parking).</summary>
    public Action<JobRecord, string, string?>? AgentErrorObserved { get; set; }

    void ObserveAgentError(string jobId, string code, string? details)
    {
        try
        {
            if (AgentErrorObserved is { } observe && store.GetJob(jobId) is { } ended) { observe(ended, code, details); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"agent error observer failed for {jobId}: {StorageException.Describe(ex)}");
        }
    }

    bool Eligible(string jobId)
    {
        try { return LaunchGate?.Invoke(jobId) ?? true; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"dispatch launch gate failed for {jobId}: {StorageException.Describe(ex)}");
            return false; // Fail closed; the claim loop retries.
        }
    }

    /// <summary>Quiescence proof: no attempt of this job is still unwinding and none is quarantined.</summary>
    public bool ExecutionStopped(string jobId) =>
        !_running.ContainsKey(jobId) && !(_reconciledWindows.TryGetValue(jobId, out var retained) && retained.OwnedChildAlive)
        && store.GetJob(jobId)?.Status is { } status && status is not (JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation);

    internal static TimeSpan TurnRuntime(bool interactive, SpikeLimits limits, TimeSpan? interactiveLimit = null) =>
        interactive ? interactiveLimit ?? MaxAllowedRuntime : limits.MaxFakeRuntime;

    public bool ReconcileIdleInteractive(JobRecord job)
    {
        if (job.Status != JobStatus.NeedsReconciliation
            || backends.Resolve(job.Backend) is not HerdrInteractiveBackend herdr) { return false; }
        // One idle sample can fall between steps of a turn that is still working (see HasIdleInteractive).
        for (var sample = 0; sample < 5; sample++)
        {
            if (!herdr.HasIdleJob(job)) { return false; }
            if (sample < 4) { Thread.Sleep(250); }
        }
        var settled = store.SettleInterrupted(job.JobId);
        if (settled) { Signal(); }
        return settled;
    }

    /// <summary>
    /// Replacing a running turn needs a settled idle TUI, like prompt delivery:
    /// one Herdr sample can read idle between steps of a turn that is still working.
    /// </summary>
    public bool HasIdleInteractive(JobRecord job)
    {
        for (var sample = 0; ; sample++)
        {
            if (!IsIdleInteractiveNow(job)) { return false; }
            if (sample == 4) { return true; }
            Thread.Sleep(250);
        }
    }

    /// <summary>An idle TUI can be a turn that finished before the sweep recorded it: record it from the same evidence.</summary>
    public bool SettleCompletedInteractive(JobRecord job)
    {
        if (JobOptions.Read(job.Options, "native_codex") == "1")
        {
            if (store.NativeAttempt(job.JobId) is not { } attempt) { return false; }
            if (attempt.State == "settled" || attempt.State is "sent" or "received" && TrySettleNativeCodex(attempt)) { return true; }
            if (store.PendingNativeInterrupt(job.JobId) is not null) { return false; }
            // Receipt plus a sustained idle editor proves an interrupted native turn,
            // even when Escape did not flush a rollout end record.
            if (attempt.State != "received" || !HasIdleInteractive(job)) { return false; }
            var settled = store.SettleNativeAttempt(job.JobId, attempt.Correlation, "", JobStatus.Cancelled, "interrupted");
            if (settled) { RememberNativeTurn(BackendCatalog.Codex, attempt.ThreadId); Signal(); }
            return settled;
        }
        if (JobOptions.Read(job.Options, "native_claude") == "1")
        {
            return store.NativeClaudeAttempt(job.JobId) is { } attempt
                && (attempt.State == "settled" || attempt.State is "posting" or "posted" or "received" && TrySettleNativeClaude(attempt));
        }
        if (backends.Resolve(job.Backend) is not HerdrInteractiveBackend herdr || store.GetRuns(job.JobId) is not [.., var run]
            || !herdr.HasCompletedTurn(job, run.Correlation)) { return false; }
        // The owned run loop polls the same transcript and records it within ~250ms.
        for (var i = 0; i < 8 && store.GetJob(job.JobId)?.Status == JobStatus.Running; i++) { Thread.Sleep(250); }
        return true;
    }

    bool IsIdleInteractiveNow(JobRecord job)
    {
        if (backends.Resolve(job.Backend) is not HerdrInteractiveBackend herdr) { return false; }
        if (herdr.HasIdleJob(job)) { return true; }
        // A native `codex queue` follow-up has no new Herdr launch. The bound
        // launch still names its earlier job, so use this turn's receipt and
        // the same verified idle thread instead of comparing launch job IDs.
        return job.Backend == BackendCatalog.Codex && JobOptions.Read(job.Options, "native_codex") == "1"
            && job.SessionId is { } session && store.GetRuns(job.JobId) is [.., { Acked: true }]
            && herdr.HasIdleCodexSession(session);
    }

    /// <summary>Interrupts an active attempt after its cancelled state has committed.</summary>
    public void CancelRunning(string jobId)
    {
        if (_running.TryGetValue(jobId, out var active))
        {
            active.TerminateOnce(backend => TryTerminate(backend, jobId));
            try { active.Stop.Cancel(); }
            catch (ObjectDisposedException) { } // The attempt just finished.
        }
        else if (StoppedByPerson(jobId) && AgentProcesses.HasEntry(store, jobId))
        {
            // The attempt is over, but a program that its agent started can still run.
            var check = AgentProcesses.End(store, jobId);
            if (check.NotEnded()) { store.MarkStopIncomplete(jobId, AgentProcesses.StopSentence(check)); }
        }
    }

    bool StoppedByPerson(string jobId) => OperatingSystem.IsWindows()
        && store.GetJob(jobId) is { Status: JobStatus.Cancelled, ReasonCode: "stopped" };

    // macOS terminal tabs run the Windows tab backend with another tab host, wrapped rather than subclassed.
    static WtInteractiveBackend? TabBackend(IJobBackend? backend) => backend switch
    {
        WtInteractiveBackend wt => wt,
        MacInteractiveBackend mac => mac.Tabs,
        _ => null,
    };

    /// <summary>Interactive terminal sessions: a longer start bound, kept across daemon shutdown, never reaped as headless.</summary>
    static bool Interactive(IJobBackend? backend) => backend is HerdrInteractiveBackend || TabBackend(backend) is not null;

    /// <summary>Stops a quarantined agent only through verified backend ownership.</summary>
    public ReconcileStop StopReconciled(JobRecord job)
    {
        var stopped = StopReconciledCore(job, out var noRecord);
        return !stopped ? ReconcileStop.Refused : noRecord ? ReconcileStop.NoRecord : ReconcileStop.Stopped;
    }

    bool StopReconciledCore(JobRecord job, out bool noRecord)
    {
        noRecord = false;
        if (job.Status != JobStatus.NeedsReconciliation) { return false; }
        var backend = backends.Resolve(job.Backend);
        if (backend is HerdrInteractiveBackend herdr)
        {
            lock (herdr.SessionStopGate)
            {
                var peers = store.GetSessionJobs(job.JobId);
                // Records are deleted only after ATF closed the pane, saw it absent on a live server, or
                // the restored-pane sweep dealt with it, so with none left nothing owned remains to stop. A launching peer is refused by the cancel itself.
                if (!herdr.HasOwnedJobs(peers)) { noRecord = true; return true; }
                return herdr.StopOwnedJobs(peers);
            }
        }
        var wt = TabBackend(backend);
        if (OperatingSystem.IsWindows())
        {
            var tabStopped = false;
            Exception? error = null;
            try { tabStopped = wt?.StopOwnedJob(job.JobId) ?? false; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { error = ex; }
            var check = AgentProcesses.End(store, job.JobId);
            if (error is not null || check.NotEnded())
            {
                var sentence = AgentProcesses.StopSentence(check, error);
                store.MarkStopIncomplete(job.JobId, sentence);
                throw new InvalidOperationException(sentence);
            }
            if (check.Proof == RunProof.Ended)
            {
                store.RecordStopVerified(job.JobId);
                return true;
            }
            if (wt is not null) { return tabStopped; }
        }
        else if (wt is not null) { return wt.StopOwnedJob(job.JobId); }
        // While the attempt is still unwinding, its held Process is the only
        // trustworthy Windows ownership proof. Never reconstruct a handle from a PID.
        if (_running.TryGetValue(job.JobId, out var active) && active.BackendRun is { OwnedChildAlive: true }
            && active.TerminateOnce(run => run!.TerminateOwnedChild()))
        {
            try { active.Stop.Cancel(); } catch (ObjectDisposedException) { }
            return true;
        }
        if (_reconciledWindows.TryGetValue(job.JobId, out var retained) && retained.OwnedChildAlive)
        {
            retained.TerminateOwnedChild();
            return true;
        }
        var runs = store.GetRuns(job.JobId);
        if (runs.Count == 0) { return false; }
        string[] correlation = [runs[^1].Correlation];
        int[] knownPids = runs[^1].BackendPid is int pid ? [pid] : [];
        // No marked process remains: a stop can safely cancel the fenced row.
        if (!OrphanedBackendProcess.HasMarkedProcess(correlation, knownPids)) { return true; }
        // SIGKILL can be delivered after the signal call returns, and a marked
        // descendant may fork during the scan. Keep the fence until every marked
        // process actually disappears; poll so a stuck process does not burn a core.
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (true)
        {
            OrphanedBackendProcess.TerminateMarked(correlation);
            if (!OrphanedBackendProcess.HasMarkedProcess(correlation, knownPids)) { return true; }
            if (Stopwatch.GetTimestamp() >= deadline) { return false; }
            Thread.Sleep(50);
        }
    }

    public void ForgetReconciledOwnership(JobRecord job)
    {
        if (backends.Resolve(job.Backend) is HerdrInteractiveBackend herdr)
        {
            herdr.ForgetStoppedJobs(store.GetSessionJobs(job.JobId));
        }
        if (_reconciledWindows.TryRemove(job.JobId, out var retained))
        {
            _ = DisposeQuietly(retained);
        }
    }

    /// <summary>
    /// Why a running turn must not be interrupted now: <c>unsupported</c> (never for this turn), <c>not_yet</c> (ask again
    /// later), or null when an interrupt may be requested.
    /// </summary>
    public string? InterruptBlock(JobRecord running)
    {
        var backend = backends.Resolve(running.Backend);
        var native = store.NativeAttempt(running.JobId) is { Unresolved: true }
            || store.NativeClaudeAttempt(running.JobId) is { State: "posting" or "posted" or "received" };
        // A native turn can only be interrupted through Herdr; a failed request would fence the session.
        if (native && backend is not HerdrInteractiveBackend) { return "unsupported"; }
        // Cursor and Droid name their session only when the turn ends.
        if (running.Backend is BackendCatalog.Cursor or BackendCatalog.Droid) { return "unsupported"; }
        // A message handed to Codex's own queue runs while its parent turn still does.
        if (running.ParentJobId is { } parent && store.GetJob(parent)?.Status == JobStatus.Running) { return "unsupported"; }
        // Stopping now would lose the session: the turn keeps running until it can be resumed.
        if (_running.TryGetValue(running.JobId, out var active) && Volatile.Read(ref active.BackendRun) is { Resumable: false })
        {
            return "not_yet";
        }
        var confirmed = store.GetRuns(running.JobId) is [.., { Acked: true }];
        return running.SessionId is null || Interactive(backend) && !confirmed ? "not_yet" : null;
    }

    /// <summary>Stops the current turn while preserving an interactive agent's live tab.</summary>
    public void InterruptRunning(string jobId)
    {
        if (_running.TryGetValue(jobId, out var active))
        {
            // Own the stop effect before cancellation wakes RunAttemptAsync's
            // catch path, which otherwise wins and kills an interactive TUI.
            active.TerminateOnce(backend => TryInterrupt(backend, jobId));
            try { active.Stop.Cancel(); }
            catch (ObjectDisposedException) { }
            CloseInterruptedIfUnclaimed(jobId);
        }
        else
        {
            // The cancelled run may have finished cleanup after the acceptance
            // commit but before this callback. Headless descendants can outlive
            // that cleanup, so verify their run markers before releasing the fence.
            try
            {
                var job = store.GetJob(jobId);
                if (job?.Status != JobStatus.Cancelled) { return; }
                if (backends.Resolve(job.Backend) is not HerdrInteractiveBackend)
                {
                    var runs = store.GetRuns(jobId);
                    var correlations = runs.Select(run => run.Correlation).ToArray();
                    OrphanedBackendProcess.TerminateMarked(correlations);
                    if (OrphanedBackendProcess.HasMarkedProcess(correlations,
                        [.. runs.Where(run => run.BackendPid.HasValue).Select(run => run.BackendPid!.Value)])) { return; }
                }
                store.ReconcileStoppedJob(jobId);
            }
            catch (Exception ex)
            {
                log($"session reconciliation failed for {jobId}: {ex.Message}");
                Halt("terminal_write_failed");
            }
        }
    }

    internal void CloseInterruptedIfUnclaimed(string jobId)
    {
        // A stop can win after the child commit but before InterruptTurn remembers
        // its tab. The committed child state is the final arbiter.
        try
        {
            var parent = store.GetJob(jobId);
            if (!store.IsSessionFenced(jobId) && !store.HasQueuedFollowUp(jobId) && parent?.SessionId is { } sessionId &&
                backends.Resolve(parent.Backend) is HerdrInteractiveBackend interactive)
            {
                interactive.CloseUnclaimedSession(sessionId);
            }
        }
        catch (Exception ex)
        { log($"Herdr interrupt cleanup failed for {jobId}: {ex.Message}"); }
    }

    /// <summary>Releases a retained Herdr tab when its follow-up was cancelled in the queue.</summary>
    public void CloseUnclaimedFollowUp(string jobId)
    {
        try
        {
            var job = store.GetJob(jobId);
            // A sibling follow-up still queued on the same parent resumes in that tab.
            if (job?.ParentJobId is not { } parentId || store.IsSessionFenced(parentId) || store.HasQueuedFollowUp(parentId)
                || store.GetJob(parentId)?.SessionId is not { } sessionId)
            {
                return;
            }
            if (backends.Resolve(job.Backend) is HerdrInteractiveBackend interactive)
            {
                interactive.CloseUnclaimedSession(sessionId);
            }
        }
        catch (Exception ex) { log($"Herdr cleanup failed for {jobId}: {ex.Message}"); }
    }

    /// <summary>Commits a daemon-owned cancellation, then interrupts the running attempt.</summary>
    void CancelOwned(string jobId, string reason)
    {
        try
        {
            if (store.CancelOwned(jobId, reason).WasRunning)
            {
                CancelRunning(jobId);
            }
        }
        catch (StorageException ex)
        {
            // Left running; the runtime deadline still bounds the attempt.
            log($"{reason} cancel failed for {jobId}: {ex.Failure}: {ex.Message}");
        }
    }

    /// <summary>Keep a new submission out of the claim loop until its reply is sent.</summary>
    public IDisposable PauseClaims()
    {
        _claimGate.Wait();
        return new ClaimPause(_claimGate);
    }

    /// <summary>
    /// Waits for native interrupts in progress: each writes the outcome of its key to the store.
    /// The limit keeps the daemon exit below the stop limit of a service manager (2 s), which kills the process.
    /// </summary>
    public void Dispose()
    {
        Task.WhenAll(_nativeInterruptDrivers.Values).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        _signal.Dispose();
        _halted.Dispose();
        _claimGate.Dispose();
    }

    sealed class ClaimPause(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>Admission is closed whenever this returns or throws, halted or shut down.</summary>
    public async Task RunAsync(CancellationToken daemonLifetime)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(daemonLifetime, _halted.Token);
        using var slots = new SemaphoreSlim(limits.MaxConcurrentJobs);
        var inFlight = new List<Task>();
        try
        {
            foreach (var jobId in _restartJobs)
            {
                var job = store.GetJob(jobId);
                var runs = store.GetRuns(jobId);
                var run = runs.Count == 0 ? null : runs[^1];
                if (job is null || run is null || job.Status != JobStatus.NeedsReconciliation) { continue; }
                var herdr = backends.Resolve(job.Backend) as HerdrInteractiveBackend;
                var gone = false;
                if (herdr is not null && RecoverNativeTurn(herdr, job, run)) { continue; }
                var backendRun = herdr?.Reattach(job, run, out gone);
                if (backendRun is null)
                {
                    if (herdr is not null && !gone)
                    {
                        log($"recovery: {jobId} remains fenced; its Herdr pane could not be rebound or proven gone");
                        continue;
                    }
                    if (herdr is null && TabBackend(backends.Resolve(job.Backend)) is { } nativeTabs && RecoverTabNativeTurn(nativeTabs, job)) { continue; }
                    if (herdr is null && TabBackend(backends.Resolve(job.Backend)) is { } tabs && tabs.OwnsLiveJob(jobId))
                    {
                        log($"recovery: {jobId} remains fenced; its terminal tab is still live");
                        continue;
                    }
                    // Startup already killed the marked processes, but a killed process can take a moment to exit.
                    if (herdr is null && !await MarkedProcessExitedAsync(run, stopping.Token))
                    {
                        log($"recovery: {jobId} remains fenced; marked process exit is unverified");
                        continue;
                    }
                    store.FailUnattached(jobId);
                    log($"recovery: {jobId} failed; no verified live run");
                    continue;
                }
                var reference = new RunRef(jobId, run.RunId, run.Generation, run.Correlation);
                if (!store.ReattachQuarantined(reference)) { await backendRun.DisposeAsync(); continue; }
                log($"recovery: reattached {jobId} to its live Herdr pane");
                inFlight.Add(Task.Run(() => RunAttemptAsync(new AttemptClaim(job, run.RunId, run.Generation, run.Correlation),
                    stopping.Token, backendRun), CancellationToken.None));
            }
            // After native turns: their settlement or proven loss resolves the owner's session first.
            RecoverTerminalPaneOwners();
            await ReleaseInterruptedHeadlessAsync(stopping.Token);
        }
        finally
        {
            _restartResolved.TrySetResult();
        }
        var sweeping = SweepQueueAsync(stopping.Token);
        try
        {
            await ClaimLoopAsync(slots, inFlight, stopping.Token);
        }
        catch
        {
            Halt("dispatcher_fault");
            throw;
        }
        finally
        {
            try
            {
                // Attempts observe the stopping token; wait so none outlives the dispatcher.
                await Task.WhenAll([.. inFlight, sweeping]);
            }
            finally
            {
                admission.Close(HaltReason ?? "daemon_stopping");
            }
        }
    }

    /// <summary>
    /// A headless turn that was interrupted just before a restart stays fenced. Release it once its old process is
    /// proven gone, so the turn that waits behind it can start.
    /// </summary>
    async Task ReleaseInterruptedHeadlessAsync(CancellationToken stopping)
    {
        try
        {
            foreach (var jobId in store.FencedTerminalJobs())
            {
                if (store.GetJob(jobId) is not { Status: JobStatus.Cancelled, ReasonCode: "interrupted" } job
                    || Interactive(backends.Resolve(job.Backend))
                    || store.GetRuns(jobId) is not [.., var run]
                    || !await MarkedProcessExitedAsync(run, stopping)) { continue; }
                store.ReconcileStoppedJob(jobId);
                log($"recovery: released the fence of interrupted {jobId}; its process is gone");
            }
        }
        catch (StorageException ex) { log($"recovery: interrupted turn recovery skipped: {ex.Failure}: {ex.Message}"); }
    }

    static async Task<bool> MarkedProcessExitedAsync(RunRecord run, CancellationToken stopping)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (OrphanedBackendProcess.HasMarkedProcess([run.Correlation], run.BackendPid is int pid ? [pid] : []))
        {
            // Windows has no marker to read, so waiting proves nothing there.
            if (OperatingSystem.IsWindows() || stopping.IsCancellationRequested || Stopwatch.GetTimestamp() >= deadline) { return false; }
            await Task.Delay(50, CancellationToken.None);
        }
        return true;
    }

    /// <summary>
    /// A native follow-up turn runs in the pane of the job that launched its session and
    /// settles from the native transcript, so it has no pane record of its own to rebind.
    /// </summary>
    bool RecoverNativeTurn(HerdrInteractiveBackend herdr, JobRecord job, RunRecord run)
    {
        var claude = store.NativeClaudeAttempt(job.JobId) is { State: "posting" or "posted" or "received" } pending ? pending : null;
        var codex = claude is null && store.NativeAttempt(job.JobId) is { Unresolved: true } sent ? sent : null;
        if ((claude?.SessionId ?? codex?.ThreadId) is not { } session) { return false; }
        var interrupt = store.PendingNativeInterrupt(job.JobId);
        if (interrupt is null && (claude is not null ? TrySettleNativeClaude(claude) : TrySettleNativeCodex(codex!)))
        {
            log($"recovery: {job.JobId} completed from its native transcript");
            return true;
        }
        var peers = store.GetSessionJobs(job.JobId).Where(id => id != job.JobId).Select(store.GetJob).OfType<JobRecord>().ToList();
        var owner = herdr.ReattachNativeTurn(session, peers, out var gone);
        if (owner is null)
        {
            if (!gone)
            {
                log($"recovery: {job.JobId} remains fenced; its Herdr pane could not be rebound or proven gone");
                return true;
            }
            store.FailUnattached(job.JobId, releaseNative: true);
            log($"recovery: {job.JobId} failed; no verified live run");
            return true;
        }
        if (store.ReattachQuarantined(new RunRef(job.JobId, run.RunId, run.Generation, run.Correlation), owner))
        {
            log($"recovery: reattached native turn {job.JobId} to the live Herdr pane of {owner}");
        }
        else if (interrupt is null) { ReleaseNativeTurn(job.Backend, session); }
        if (interrupt is not null)
        {
            if (claude is not null) { TrySettleNativeClaude(claude); } else { TrySettleNativeCodex(codex!); }
        }
        return true;
    }

    /// <summary>
    /// A native Claude follow-up runs in the terminal tab its session's launching job opened, so it has no tab
    /// record of its own (and on macOS the tab's agent carries that launch's marker, not this turn's). While a tab
    /// of the session is live (or unverifiable) the turn may still be executing: it stays fenced and the tab is
    /// held busy until the turn settles from its transcript or is released. Only with no live tab does it fail.
    /// </summary>
    bool RecoverTabNativeTurn(WtInteractiveBackend tabs, JobRecord job)
    {
        if (store.NativeClaudeAttempt(job.JobId) is not { State: "posting" or "posted" or "received" } attempt) { return false; }
        // Held first, so a settlement found now returns the live tab to idle retention.
        var held = tabs.HoldNativeTurn(attempt.SessionId, store.GetSessionJobs(job.JobId).Where(id => id != job.JobId));
        if (TrySettleNativeClaude(attempt))
        {
            log($"recovery: {job.JobId} completed from its native transcript");
            return true;
        }
        if (held)
        {
            log($"recovery: {job.JobId} remains fenced; its native turn's terminal tab is still live");
            return true;
        }
        if (store.PendingNativeInterrupt(job.JobId) is not null) { return true; }
        store.FailUnattached(job.JobId, releaseNative: true);
        log($"recovery: {job.JobId} failed; no verified live run");
        return true;
    }

    /// <summary>
    /// Restart fences every job with a Herdr ownership record. A terminal owner's verified idle pane
    /// is retained again so follow-ups reach it; a proven-gone pane only releases its fence.
    /// Unverified or busy panes, and sessions with an unresolved turn, stay fenced.
    /// </summary>
    void RecoverTerminalPaneOwners()
    {
        IReadOnlyList<string> owners;
        // Best effort: an unavailable store halts the claim loop that follows.
        try { owners = store.FencedTerminalJobs(); }
        catch (StorageException ex) { log($"recovery: pane owner recovery skipped: {ex.Failure}: {ex.Message}"); return; }
        foreach (var jobId in owners)
        {
            try
            {
                if (store.GetJob(jobId) is not { } owner || backends.Resolve(owner.Backend) is not HerdrInteractiveBackend herdr) { continue; }
                // Every ATF turn of this session: native follow-ups also ran in this pane.
                var correlations = store.GetSessionJobs(jobId).SelectMany(store.GetRuns).Select(run => run.Correlation).ToList();
                var recovered = herdr.RecoverTerminalOwner(owner, correlations, () => store.ReleaseRestartFence(owner.JobId, owner.SessionId));
                if (recovered == PaneOwnerRecovery.Retained) { log($"recovery: retained the idle Herdr pane of {jobId} for its next turn"); }
                if (recovered == PaneOwnerRecovery.Released) { log($"recovery: released the restart fence of {jobId}; its idle Herdr pane is not reused"); }
                if (recovered == PaneOwnerRecovery.Gone) { log($"recovery: released the restart fence of {jobId}; its Herdr pane is gone"); }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log($"recovery: {jobId} remains fenced; pane owner recovery failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Cancels queued jobs whose queue TTL passed, even while every slot is busy.
    /// The claim query also skips them, so an expired job never starts.
    /// </summary>
    async Task SweepQueueAsync(CancellationToken stopping)
    {
        var nativeTasks = new List<Task>();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                SnapshotRunningProcesses();
                try
                {
                    if (OperatingSystem.IsWindows()) { WindowsRunJobs.CloseEnded(); }
                    SweepExpiredQueued();
                    ReconcileNativeCodex();
                    ReconcileNativeClaude();
                    nativeTasks.RemoveAll(task => task.IsCompleted);
                    if (nativeTasks.Count < limits.MaxConcurrentJobs)
                    {
                        await _claimGate.WaitAsync(stopping);
                        AttemptClaim? native;
                        try
                        {
                            lock (_haltClaimGate)
                            {
                                native = Halted || stopping.IsCancellationRequested ? null : ClaimNativeCodex();
                            }
                        }
                        finally { _claimGate.Release(); }
                        if (native is not null)
                        {
                            nativeTasks.Add(Task.Run(async () =>
                            {
                                try { await RunAttemptAsync(native, stopping); }
                                catch (Exception ex) { log($"native dispatch fault: {StorageException.Describe(ex)}"); Halt("dispatcher_fault"); }
                                finally { Signal(); }
                            }, CancellationToken.None));
                        }
                    }
                }
                catch (StorageException ex)
                {
                    log($"queue sweep failed: {ex.Failure}: {ex.Message}");
                    if (ex.Failure != StorageFailure.Busy) { Halt("dispatcher_fault"); }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    log($"queue sweep fault: {ex.GetType().Name}");
                    Halt("dispatcher_fault");
                    break;
                }

                try { await Task.Delay(TimeSpan.FromSeconds(1), stopping); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally { await Task.WhenAll(nativeTasks); }
    }

    long _lastSnapshot;

    /// <summary>macOS only: records each running attempt's process tree for cleanup (see <see cref="RunProcessSnapshots"/>).</summary>
    void SnapshotRunningProcesses()
    {
        if (!OperatingSystem.IsMacOS() || Stopwatch.GetElapsedTime(_lastSnapshot) < RunProcessSnapshots.Interval) { return; }
        _lastSnapshot = Stopwatch.GetTimestamp();
        try
        {
            var roots = new List<ProcessSnapshotRoot>();
            foreach (var active in _running.Values)
            {
                if (Volatile.Read(ref active.BackendRun) is { } backendRun
                    && (backendRun.SnapshotRoot ?? (backendRun.ProcessId is int pid ? new(pid, active.Correlation) : null)) is { } root)
                {
                    roots.Add(root);
                }
            }
            RunProcessSnapshots.Capture(roots);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"process snapshot failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    bool CanNativeCodex(JobRecord parent) =>
        backends.Resolve(parent.Backend) is HerdrInteractiveBackend herdr
        && parent.SessionId is { } thread
        && (parent.Status == JobStatus.Completed && herdr.HasLiveCodexSession(thread)
            || parent.Status == JobStatus.Running && herdr.HasWorkingCodexSession(thread))
        && CodexQueueWake.VerifyCodexThread(new DAL.Features.Wake.WakeRegistration("", 0, "codex", thread, "", codexHome));

    AttemptClaim? ClaimNativeCodex()
    {
        string? reserved = null;
        AttemptClaim? claim = null;
        try
        {
            claim = store.BeginNativeCodexAttempt(parent =>
            {
                if (!CanNativeCodex(parent) || backends.Resolve(parent.Backend) is not HerdrInteractiveBackend herdr
                    || !herdr.TakeIdleForNativeTurn(parent.SessionId!, parent.Status == JobStatus.Running)) { return false; }
                reserved = parent.SessionId;
                return true;
            }, codexHome, Eligible);
            return claim;
        }
        finally
        {
            if (claim is null && reserved is not null) { ReleaseNativeTurn(BackendCatalog.Codex, reserved); }
        }
    }

    bool CanNativeClaude(JobRecord parent)
    {
        if (parent.SessionId is not { } session) { return false; }
        var live = backends.Resolve(parent.Backend) switch
        {
            HerdrInteractiveBackend herdr => herdr.HasLiveClaudeSession(session),
            var other => TabBackend(other)?.HasLiveClaudeSession(session) == true,
        };
        if (!live) { return false; }
        var channel = store.ManagedClaudeChannel(parent.JobId);
        return channel is { } current && ClaudeBridgeReady?.Invoke(current.Address, current.Secret, current.Host) == true;
    }

    public AttemptClaim? TakeNativeClaude(string childJobId, string claudeHome)
    {
        if (!Eligible(childJobId)) { return null; }
        var backend = backends.Resolve(BackendCatalog.Claude);
        string? reserved = null;
        AttemptClaim? claim = null;
        try
        {
            claim = store.BeginNativeClaudeAttempt(childJobId, claudeHome, session =>
            {
                var taken = backend switch
                {
                    HerdrInteractiveBackend herdr => herdr.HasIdleClaudeSession(session) && herdr.TakeIdleForNativeTurn(session),
                    var other => TabBackend(other) is { } wt && wt.HasIdleClaudeSession(session) && wt.TakeIdleForNativeTurn(session),
                };
                if (taken) { reserved = session; }
                return taken;
            });
            if (claim is not null && !NativeWorkspaceReady(claim.Job))
            {
                // A refused workspace never gets the offer. A failed revert means a stop released the attempt and its reservation first.
                var refused = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
                if (!RetryBusy(() => store.RevertNativeClaudeAttempt(refused))) { reserved = null; }
                claim = null;
                Signal();
            }
            return claim;
        }
        catch (StorageException ex)
        {
            // A relay poll is outside both dispatcher loops, so this claim must close the admission itself.
            log($"native claude claim failed: {ex.Failure}: {ex.Message}");
            if (ex.Failure != StorageFailure.Busy) { Halt("dispatcher_fault"); }
            throw;
        }
        finally
        {
            if (claim is null && reserved is not null) { ReleaseNativeTurn(BackendCatalog.Claude, reserved); }
        }
    }

    bool EligibleOrdinary(string jobId)
    {
        if (!Eligible(jobId)) { return false; }
        var job = store.GetJob(jobId);
        if (job?.ParentJobId is not { } parentId || store.GetJob(parentId) is not { } parent) { return true; }
        if (JobOptions.Read(job.Options, "native_codex") == "1" && CanNativeCodex(parent)) { return false; }
        return JobOptions.Read(job.Options, "native_claude") != "1" || !CanNativeClaude(parent);
    }

    internal void SweepExpiredQueued()
    {
        foreach (var jobId in store.ExpireQueued())
        {
            log($"queue ttl expired for {jobId}");
            CloseUnclaimedFollowUp(jobId);
        }
    }

    async Task ClaimLoopAsync(SemaphoreSlim slots, List<Task> inFlight, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested && !Halted)
        {
            inFlight.RemoveAll(t => t.IsCompletedSuccessfully);
            try
            {
                await slots.WaitAsync(stopping);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            AttemptClaim? claim;
            try
            {
                await _claimGate.WaitAsync(stopping);
                try
                {
                    lock (_haltClaimGate)
                    {
                        // WaitAsync can grant a slot as halt cancels it. The
                        // claim and halt decision must share one fence.
                        if (stopping.IsCancellationRequested || Halted)
                        {
                            slots.Release();
                            return;
                        }

                        claim = store.BeginNextAttempt([.. _running.Keys],
                            (correlations, pids) => OrphanedBackendProcess.HasMarkedProcess(correlations, pids), EligibleOrdinary);
                    }
                }
                finally
                {
                    _claimGate.Release();
                }
            }
            catch (StorageException ex)
            {
                log($"dispatch claim failed: {ex.Failure}: {ex.Message}");
                if (ex.Failure != StorageFailure.Busy)
                {
                    slots.Release();
                    Halt("dispatcher_fault");
                    return;
                }
                claim = null;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                slots.Release();
                return;
            }
            catch (Exception ex)
            {
                log($"dispatch claim fault: {ex.GetType().Name}");
                slots.Release();
                Halt("dispatcher_fault");
                return;
            }

            if (claim is null)
            {
                slots.Release();
                try
                {
                    await _signal.WaitAsync(TimeSpan.FromSeconds(1), stopping);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            inFlight.Add(Task.Run(async () =>
            {
                try
                {
                    await RunAttemptAsync(claim, stopping);
                }
                catch
                {
                    Halt("dispatcher_fault");
                    throw;
                }
                finally
                {
                    slots.Release();

                    // A finished turn may unblock a follow-up waiting on its session.
                    _signal.Release();
                }
            }, CancellationToken.None));
        }
    }

    internal async Task RunAttemptAsync(AttemptClaim claim, CancellationToken daemonLifetime, IBackendRun? recovered = null)
    {
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        using var stopRequested = new CancellationTokenSource();
        var active = new ActiveRun(stopRequested, run.Correlation);
        _running[run.JobId] = active;
        IBackendRun? backendRun = null;
        HeadlessRun? headless = null;
        string? liveRoot = null;
        var nativeCarrier = claim.Job.Backend == BackendCatalog.Codex && claim.Job.SessionId is not null
            && JobOptions.Read(claim.Job.Options, "native_codex") == "1";
        var enteredNative = false;
        var waitsOnMonitor = false;
        try
        {
            // Routed by correlation: a reverted native attempt resumes through a new run.
            if (RetryBusy(() => store.NativeAttempt(run.JobId)) is { } native && native.Correlation == run.Correlation)
            {
                enteredNative = true;
                await RunNativeCodexAsync(run, native, daemonLifetime, stopRequested.Token);
                return;
            }
            if (recovered is null) { headless = TrackHeadless(claim); }
            // The deadline starts before any backend effect, so start and delivery are bounded too.
            using var jobTimeout = claim.Job.TimeoutSeconds is int seconds ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds)) : null;
            using var deadline = jobTimeout is null
                ? CancellationTokenSource.CreateLinkedTokenSource(daemonLifetime, stopRequested.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(daemonLifetime, stopRequested.Token, jobTimeout.Token);
            // Interactive launch and native transcript confirmation can exceed the fake
            // backend's short default runtime on a loaded desktop.
            // Interactive builders legitimately work for hours: without an explicit timeout_s they get the 24h cap.
            var runtime = TurnRuntime(Interactive(backends.Resolve(claim.Job.Backend)), limits, InteractiveTurnLimit);
            if (jobTimeout is null) { deadline.CancelAfter(runtime); }
            if (recovered is null) { checkpoints.Hit(DurabilityCheckpoints.AttemptAfterCommit); }

            // A job timeout ends the attempt through the same cancel path as a stop.
            using var onTimeout = jobTimeout?.Token.Register(() => CancelOwned(run.JobId, "timeout"));

            // A stop may have committed after claim but before this task was scheduled.
            if (RetryBusy(() => store.GetJob(run.JobId))?.Status == JobStatus.Cancelled)
            {
                RetryBusy(() => store.ReconcileStoppedJob(run.JobId)); // No backend effect occurred.
                return;
            }

            deadline.Token.ThrowIfCancellationRequested();

            backendRun = recovered;
            if (backendRun is null)
            {
                if (!TryPrepare(claim.Job, out var backend, out var resumeSessionId, out var notStarted))
                {
                    End(run, JobStatus.Failed, notStarted);
                    return;
                }
                WorktreeRefusal? refusal;
                try { refusal = PrepareWorkspace(claim.Job, deadline.Token); }
                catch (WorkspaceCheckIncompleteException ex)
                {
                    // A slow git on a loaded machine proves nothing about the worktree: no backend effect occurred, so try again.
                    if (RetryBusy(() => store.RequeueUnstarted(run, WorkspaceCheckIncomplete, WorkspaceCheckTries)))
                    {
                        log($"{run.JobId}: workspace check incomplete, requeued: {ex.Message}");
                        return;
                    }
                    refusal = new(JobWorktree.Unavailable, $"git did not answer in time ({WorkspaceCheckTries} tries): {ex.Message}");
                }
                if (refusal is not null)
                {
                    var reason = claim.Job.WorktreePath is not null && SandboxedWorktrees.Tampered(claim.Job.WorktreePath)
                        ? SandboxedWorktrees.TamperedReason : refusal.Reason;
                    log($"{run.JobId}: {reason}: {refusal.Detail}");
                    End(run, JobStatus.Failed, reason, refusal.Plain ? refusal.Detail : WorktreeRecovery(claim.Job, refusal));
                    // A stop or timeout during the check already ended the job; no backend ran, so its session fence is released.
                    ReconcileIfStopped(run.JobId);
                    return;
                }
                var workingDirectory = JobWorktree.WorkingDirectory(claim.Job);
                var sandboxed = JobSafety.Read(claim.Job.Options).EffectiveSandboxed;
                if (sandboxed && Interactive(backend))
                {
                    // The decision was stored under another launch mode (the daemon was reconfigured, or a session is resumed under a new one).
                    // An interactive launch is never sandboxed, and a job that reports sandboxed must not run without the sandbox.
                    End(run, JobStatus.Failed, SafetyDowngrade.Unavailable, "the job was accepted as sandboxed but this daemon launches interactively");
                    return;
                }
                if (sandboxed && claim.Job.WorktreePath is { } worktreeRoot)
                {
                    // A subdirectory the agent replaced with a link would make the sandbox grant whatever it points at.
                    workingDirectory = SandboxedWorktrees.ContainedWorkingDirectory(worktreeRoot, workingDirectory);
                    if (workingDirectory is null)
                    {
                        End(run, JobStatus.Failed, SandboxedWorktrees.TamperedReason, "the working directory resolves outside the job worktree");
                        return;
                    }
                }
                var request = new BackendRequest(claim.Job.JobId, claim.Correlation, claim.Job.Instruction, claim.Job.Options)
                {
                    DisplayName = claim.Job.TargetAgent,
                    StartupProgress = phase =>
                    {
                        try { store.RecordStartup(run, phase); }
                        catch (StorageException) { }
                    },
                    ResumeSessionId = resumeSessionId,
                    WorkingDirectory = workingDirectory,
                    LongPaths = GitLongPaths.AppliesTo(stateRoot, workingDirectory),
                    Output = jobLogs?.BeginRun(claim.Job.JobId, claim.RunId, claim.Job.Backend),
                };
                request = childContext?.Prepare(request) ?? request;
                if (sandboxed)
                {
                    try
                    {
                        var launchDirectory = request.WorkingDirectory ?? Environment.CurrentDirectory;
                        // Every launch that gets a writable worktree admin dir is recorded, so daemon git there is validated and pinned.
                        var layout = GitLayout.Find(launchDirectory);
                        // The agent must not be able to write ATF's database, registry, settings or tokens.
                        if (SandboxLaunch.OverlapsState(stateRoot, launchDirectory, layout))
                        {
                            End(run, JobStatus.Failed, "sandbox_state_overlap", "a writable root contains or reaches into the ATF state directory");
                            return;
                        }
                        var untrusted = SandboxedWorktrees.BindLaunch(launchDirectory, layout) ?? SandboxedWorktrees.Validate(launchDirectory);
                        if (untrusted is not null)
                        {
                            End(run, JobStatus.Failed, SandboxedWorktrees.TamperedReason, untrusted);
                            return;
                        }
                        string? mockup = null;
                        try { mockup = ApprovedMockup(claim.Job.JobId); }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            // The mockup never fails a job: the agent starts without the read permission.
                            log($"job {claim.Job.JobId} approved mockup lookup failed: {ex.Message}");
                        }
                        request = request with
                        {
                            Sandbox = SandboxLaunch.Create(launchDirectory, claim.Job.Backend, sandboxDirectory, claim.Job.JobId, trustedLayout: layout,
                                settings: SandboxSettings(), stateRoot: stateRoot, approvedMockup: mockup)
                        };
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        End(run, JobStatus.Failed, "sandbox_setup_failed", ex.Message);
                        return;
                    }
                }
                if (claim.Job.Backend == BackendCatalog.Pi && request.ManagedMcpConfig is not null && !PiMcpAdapter.IsInstalled(piHome))
                {
                    End(run, JobStatus.Failed, "pi_mcp_adapter_missing", PiMcpAdapter.InstallHint);
                    return;
                }
                // A stop or timeout during worktree preparation must not launch an agent.
                deadline.Token.ThrowIfCancellationRequested();
                var starting = Task.Run(() => backend.Start(request), CancellationToken.None);
                try
                {
                    backendRun = await BackendCall(() => starting.WaitAsync(deadline.Token), "launch_failed");
                    // From here an agent runs in the worktree: daemon git there waits until it has ended.
                    if (request.Sandbox is not null) { liveRoot = SandboxedWorktrees.MarkLive(request.WorkingDirectory ?? Environment.CurrentDirectory); }
                }
                catch (OperationCanceledException)
                {
                    TerminateLateStart(starting, run, daemonLifetime.IsCancellationRequested
                        && Interactive(backend));
                    if (!daemonLifetime.IsCancellationRequested && !stopRequested.IsCancellationRequested)
                    {
                        End(run, PastDeadline(claim.Job), "backend_start_timeout");
                    }
                    return;
                }
            }
            Volatile.Write(ref active.BackendRun, backendRun);
            deadline.Token.ThrowIfCancellationRequested();
            if (recovered is null)
            {
                TryRecord(run, backendRun.ProcessId, acked: false);
                // Restart recovery queues a message again only if its write never started, so this record must not be lost.
                var message = claim.Job.Options.Contains(";hold_native=1", StringComparison.Ordinal);
                if (message) { RetryBusy(() => store.RecordPrompt(run, sent: false)); }
                await BackendCall(async () =>
                {
                    await backendRun.DeliverAsync(deadline.Token).WaitAsync(deadline.Token);
                    return true;
                }, "backend_failed");
                if (message && !backendRun.DeliveryFailed) { RetryBusy(() => store.RecordPrompt(run, sent: true)); }
            }
            var evidenceReader = await BackendCall(
                () => Task.FromResult(backendRun.ReadEvidenceAsync(deadline.Token).GetAsyncEnumerator(deadline.Token)), "backend_failed");
            try
            {
                while (await BackendCall(() => evidenceReader.MoveNextAsync().AsTask(), "backend_failed"))
                {
                    var evidence = evidenceReader.Current;
                    switch (evidence)
                    {
                        case BackendEvidence.Ack ack when ack.Correlation == claim.Correlation:
                            TryRecord(run, null, acked: true);
                            break;
                        case BackendEvidence.Session session when session.Correlation == claim.Correlation:
                            TryRecordSession(run, session.SessionId);
                            break;
                        case BackendEvidence.Result result when result.Correlation == claim.Correlation:
                            // A sandboxed agent can rewrite its worktree's git admin files; a job whose worktree no longer validates is not a result.
                            if (claim.Job.WorktreePath is { } sandboxedPath && JobSafety.Read(claim.Job.Options).EffectiveSandboxed
                                && SandboxedWorktrees.Tampered(sandboxedPath))
                            {
                                End(run, JobStatus.Failed, SandboxedWorktrees.TamperedReason);
                                return;
                            }
                            Complete(run, Interactive(backends.Resolve(claim.Job.Backend)) ? InteractiveResult(claim.Job, result.Output) : result.Output);
                            return;
                        case BackendEvidence.Ack or BackendEvidence.Result or BackendEvidence.Session:
                            log($"ignored stale/mismatched backend evidence for {run.RunId}");
                            break;
                        case BackendEvidence.ProtocolError error:
                            End(run, error.Code == JobErrors.SessionExpired ? JobStatus.Failed : JobStatus.NeedsReconciliation, error.Code, error.Details);
                            return;
                        case BackendEvidence.AgentError error:
                            End(run, JobStatus.Failed, error.Code, string.IsNullOrWhiteSpace(error.Details) ? null : FailureText.Clean(error.Details), error.TurnEnded);
                            ObserveAgentError(claim.Job.JobId, error.Code, error.LimitText ?? error.Details);
                            return;
                        case BackendEvidence.AccountLimit limit:
                            if (TryWrite(run, "account limit", () => store.RecordAccountLimit(run, limit.Details)))
                            {
                                ObserveAgentError(claim.Job.JobId, "agent_rate_limited", limit.Details);
                                // The live TUI can resume after the reset, so the turn deadline restarts
                                // there; a TUI that never resumes is still quarantined (unknown or far
                                // resets wait at most MaxAllowedRuntime).
                                var wait = AccountLimitDetector.ResetIn(limit.Details) is { } reset
                                    ? reset - DateTimeOffset.UtcNow : MaxAllowedRuntime;
                                if (jobTimeout is null)
                                {
                                    deadline.CancelAfter(TimeSpan.FromTicks(Math.Clamp(wait.Ticks, 0, MaxAllowedRuntime.Ticks)) + runtime);
                                }
                            }
                            break;
                        case BackendEvidence.AgentBlocked blocked:
                            // Informational only: a prompt wait counts against the turn's runtime/timeout_s.
                            TryRecordWaiting(run, "interactive_agent_blocked", blocked.Blocked);
                            break;
                        case BackendEvidence.TurnObservation observation:
                            if (TryWrite(run, "turn observation", () => store.ObserveTurn(run.JobId, run.Correlation, observation.LastActivityAt, observation.Waiting))
                                && observation.Waiting is not null)
                            {
                                var diagnostic = $"{observation.Waiting}: native completion not observed; last_activity_at={observation.LastActivityAt:O}";
                                log($"{run.JobId}: {diagnostic}");
                                jobLogs?.WriteDiagnostic(run.JobId, diagnostic);
                            }
                            break;
                        case BackendEvidence.BackgroundWait wait:
                            // Informational only, like a prompt wait: the turn stays running until the task reports back.
                            waitsOnMonitor = wait.OnMonitor;
                            TryRecordWaiting(run, JobWaiting.BackgroundTaskReason, wait.Waiting);
                            break;
                        case BackendEvidence.NotStarted rejected:
                            // Like a failed preflight, a start refused inside the backend names its reason in daemon.log.
                            log($"backend failure for {run.RunId}: job {run.JobId}: backend_not_started: {rejected.Details}");
                            End(run, JobStatus.Failed, "backend_not_started", rejected.Details);
                            return;
                        case BackendEvidence.LaunchFailed failed:
                            log($"backend failure for {run.RunId}: job {run.JobId}: launch_failed: {failed.Details}");
                            End(run, JobStatus.Failed, "launch_failed", failed.Details);
                            return;
                        case BackendEvidence.EndOfOutput:
                            End(run, JobStatus.NeedsReconciliation, "backend_eof");
                            return;
                        case BackendEvidence.PromptNotSent notSent:
                            EndNotSent(run, notSent.Code, notSent.Details, notSent.TabUncertain);
                            return;
                    }
                }
            }
            finally
            {
                await BackendCall(async () =>
                {
                    await evidenceReader.DisposeAsync();
                    return true;
                }, "backend_failed");
            }

            End(run, JobStatus.NeedsReconciliation, "backend_eof");
        }
        catch (OperationCanceledException) when (stopRequested.IsCancellationRequested)
        {
            active.TerminateOnce(backend => TryTerminate(backend, run.JobId));
        }
        catch (OperationCanceledException) when (daemonLifetime.IsCancellationRequested)
        {
            // Interactive terminal sessions outlive the daemon; restart quarantines them.
            if (!Interactive(backends.Resolve(claim.Job.Backend)))
            {
                active.TerminateOnce(backend => TryTerminate(backend, run.JobId));
            }
        }
        catch (OperationCanceledException)
        {
            // Spike-only policy: kill our own direct child through its held handle.
            // A possible surviving child or failed kill stays uncertain, never retried.
            // Once-only, so a concurrent interrupt keeps its live interactive tab.
            var closed = false;
            active.TerminateOnce(backend => closed = TryTerminate(backend, run.JobId));
            if (waitsOnMonitor && closed)
            {
                // The transcript shows that the agent ended its turn and its tab is closed, so nothing is uncertain.
                End(run, JobStatus.Failed, "backend_timeout",
                    "The agent ended its turn on a background task that did not report back before the time limit of the turn.",
                    turnEnded: true);
            }
            else
            {
                End(run, PastDeadline(claim.Job), "backend_timeout");
            }
        }
        catch (BackendCallException ex)
        {
            var blocked = ex.InnerException as AgentStartupBlockedException;
            var noEffects = blocked is not null || ex.InnerException is BackendNotStartedException && backendRun is null;
            var notSentRefusal = backendRun is null && ex.InnerException is BackendNotStartedException { PromptNotSent: true };
            var reason = blocked?.Reason ?? (notSentRefusal ? JobErrors.PromptNotSent : noEffects ? "backend_not_started" : ex.Reason);
            var message = ex.InnerException!.Message;
            if (ex.InnerException.InnerException is not null && !message.Contains(ex.InnerException.GetBaseException().Message, StringComparison.Ordinal))
            {
                message += ": " + ex.InnerException.GetBaseException().Message;
            }
            log($"backend failure for {run.RunId}: job {run.JobId}: {reason}: {message}");
            active.TerminateOnce(backend => TryTerminate(backend, run.JobId));
            if (notSentRefusal) { EndNotSent(run, reason, message, tabUncertain: false); }
            else
            {
                End(run, noEffects ? JobStatus.Failed : JobStatus.NeedsReconciliation, reason,
                    message);
            }
            if (noEffects) { ReconcileIfStopped(run.JobId); }
        }
        catch (Exception) when (stopRequested.IsCancellationRequested)
        {
            // Killing the owned child can surface as a stream or process error.
            active.TerminateOnce(backend => TryTerminate(backend, run.JobId));
        }
        catch (StorageException ex) when (ex.Failure == StorageFailure.Busy)
        {
            // Lock contention outlasted the retries. Nothing was committed by the failed step, so the job
            // fails retryably (a follow-up or resubmit runs it again) and dispatch goes on. A native codex
            // turn may already sit in the agent's queue, so that one stays quarantined (still without a halt).
            log($"storage busy for {run.RunId}: job {run.JobId}: retries exhausted");
            active.TerminateOnce(backend => TryTerminate(backend, run.JobId));
            End(run, enteredNative ? JobStatus.NeedsReconciliation : JobStatus.Failed, JobErrors.StorageBusy, JobErrors.StorageDetail(ex));
        }
        catch (Exception ex)
        {
            // Unanticipated fault after the attempt commit: the effect is unknown, so
            // quarantine (never failed, never requeued) and stop claiming work.
            log($"dispatcher fault for {run.RunId}: {ex.GetType().Name}: {ex.Message}");
            active.TerminateOnce(backend => TryTerminate(backend, run.JobId));
            End(run, JobStatus.NeedsReconciliation, "dispatcher_fault");
            Halt("dispatcher_fault");
        }
        finally
        {
            if (nativeCarrier && !enteredNative) { ReleaseNativeTurn(BackendCatalog.Codex, claim.Job.SessionId!); }
            // An interrupt kills before it cancels, so the turn can end first.
            if (headless is null && (stopRequested.IsCancellationRequested || active.Terminated))
            {
                // Descendants reparented away from the owned child escape a tree kill;
                // this run's unique marker still identifies them.
                OrphanedBackendProcess.TerminateMarked([run.Correlation]);
            }

            if (OperatingSystem.IsWindows() && backendRun is { OwnedChildAlive: true }
                && RetryBusy(() => store.GetJob(run.JobId))?.Status == JobStatus.NeedsReconciliation)
            {
                // Windows cannot re-prove a terminal job's PID after its Process
                // handle is disposed. Retain that handle for an explicit stop.
                _reconciledWindows[run.JobId] = backendRun;
            }
            else { await DisposeQuietly(backendRun); }
            if (headless is not null) { ReapHeadless(headless); }
            if (liveRoot is not null)
            {
                // No process of a sandboxed headless run may outlive it: the daemon's git must not race a helper writing git metadata.
                if (headless is not null) { OrphanedBackendProcess.TerminateMarked([run.Correlation]); }
                SandboxedWorktrees.ClearLive(liveRoot);
            }
            _running.TryRemove(run.JobId, out _);
            if (backendRun?.OwnedSessionStopped == true)
            {
                try { RetryBusy(() => store.ReconcileStoppedJob(run.JobId)); }
                catch (StorageException ex) when (ex.Failure == StorageFailure.Busy)
                {
                    // The stop itself is committed; a restart reconciles the session if this never succeeds.
                    log($"session reconciliation skipped for {run.JobId}: {ex.Failure}: {ex.Message}");
                }
                catch (StorageException ex)
                {
                    log($"session reconciliation failed for {run.JobId}: {ex.Failure}: {ex.Message}");
                    Halt("terminal_write_failed");
                }
            }
        }
    }

    public void ReleaseNativeTurn(string backend, string sessionId)
    {
        if (backends.Resolve(backend) is IInteractiveSessionStop interactive) { interactive.ReleaseNativeTurn(sessionId); }
    }

    void RememberNativeTurn(string backend, string sessionId, bool pinned = false)
    {
        switch (backends.Resolve(backend))
        {
            case HerdrInteractiveBackend herdr: herdr.RememberNativeTurn(sessionId, pinned); break;
            case var other when TabBackend(other) is { } wt: wt.RememberNativeTurn(sessionId); break;
        }
    }

    internal void ReconcileNativeCodex()
    {
        foreach (var attempt in store.UnresolvedNativeAttempts()) { TrySettleNativeCodex(attempt); }
    }

    bool TrySettleNativeCodex(NativeCodexAttempt attempt)
    {
        if (store.PendingNativeInterrupt(attempt.JobId) is { } intent)
        {
            QueueNativeInterrupt(attempt.JobId, attempt.ThreadId, intent,
                () => InteractiveTranscriptReader.ReadCodexThread(attempt.CodexHome, attempt.ThreadId, attempt.Correlation));
            return false;
        }
        var receipt = InteractiveTranscriptReader.ReadCodexThread(attempt.CodexHome, attempt.ThreadId, attempt.Correlation);
        if (receipt is not null) { store.RecordNativeReceipt(attempt.JobId, attempt.Correlation); }
        if (receipt is null || !(receipt.Completed || receipt.Interrupted || receipt.Superseded || receipt.ApiError?.TurnEnded == true))
        {
            ObserveNativeTurn(attempt.JobId, attempt.Correlation, attempt.ThreadId, receipt);
            return false;
        }
        var (status, reason, result) = NativeTurnOutcome(store.GetJob(attempt.JobId), receipt);
        checkpoints.Hit(DurabilityCheckpoints.NativeReconcileBeforeSettlement);
        var settled = store.SettleNativeAttempt(attempt.JobId, attempt.Correlation, result, status, reason);
        if (settled) { RememberNativeTurn(BackendCatalog.Codex, attempt.ThreadId); Signal(); }
        return settled;
    }

    internal void ReconcileNativeClaude()
    {
        foreach (var attempt in store.UnresolvedNativeClaudeAttempts()) { TrySettleNativeClaude(attempt); }
    }

    bool TrySettleNativeClaude(NativeClaudeAttempt attempt)
    {
        if (store.PendingNativeInterrupt(attempt.JobId) is { } intent)
        {
            QueueNativeInterrupt(attempt.JobId, attempt.SessionId, intent,
                () => InteractiveTranscriptReader.ReadClaudeSession(attempt.ClaudeHome, attempt.SessionId, attempt.Correlation));
            return false;
        }
        var receipt = InteractiveTranscriptReader.ReadClaudeSession(attempt.ClaudeHome, attempt.SessionId, attempt.Correlation);
        if (receipt is not null) { store.RecordNativeClaudeReceipt(attempt.JobId, attempt.Correlation); }
        if (receipt is null || !(receipt.Completed || receipt.Interrupted || receipt.Superseded || receipt.ApiError?.TurnEnded == true))
        {
            if (NativeBackgroundWaitExpired(attempt.JobId, attempt.Correlation, receipt) is { } expired)
            {
                // The turn ended on a task that never reported back. The agent stays in its pane, which is
                // kept out of idle close in case the task still runs; the next follow-up reaches it there.
                if (!store.SettleNativeClaudeAttempt(attempt.JobId, attempt.Correlation, expired.Details, JobStatus.Failed, expired.Code)) { return false; }
                _nativeBackgroundWaits.TryRemove(attempt.Correlation, out _);
                RememberNativeTurn(BackendCatalog.Claude, attempt.SessionId, pinned: true);
                Signal();
                return true;
            }
            ObserveNativeTurn(attempt.JobId, attempt.Correlation, attempt.SessionId, receipt);
            return false;
        }
        _nativeBackgroundWaits.TryRemove(attempt.Correlation, out _);
        var (status, reason, result) = NativeTurnOutcome(store.GetJob(attempt.JobId), receipt);
        checkpoints.Hit(DurabilityCheckpoints.NativeReconcileBeforeSettlement);
        if (!store.SettleNativeClaudeAttempt(attempt.JobId, attempt.Correlation, result, status, reason)) { return false; }
        RememberNativeTurn(BackendCatalog.Claude, attempt.SessionId);
        Signal();
        return true;
    }

    void QueueNativeInterrupt(string jobId, string session, NativeInterruptIntent intent, Func<InteractiveTranscript?> read)
    {
        var driver = new Task<Task>(async () =>
        {
            try { await DriveNativeInterruptAsync(jobId, session, intent, read); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log($"{jobId}: native interrupt unconfirmed: {ex.Message}");
                if (store.PendingNativeInterrupt(jobId) is { } current)
                {
                    store.AdvanceNativeInterrupt(jobId, current.RunId, current.Phase, "native_interrupt_unconfirmed");
                }
            }
            finally { _nativeInterruptDrivers.TryRemove(intent.RunId, out _); }
        });
        if (_nativeInterruptDrivers.TryAdd(intent.RunId, driver.Unwrap())) { driver.Start(TaskScheduler.Default); }
    }

    async Task DriveNativeInterruptAsync(string jobId, string session, NativeInterruptIntent intent, Func<InteractiveTranscript?> read)
    {
        var job = store.GetJob(jobId)!;
        var receipt = read();
        if (receipt is not null)
        {
            if (job.Backend == BackendCatalog.Claude) { store.RecordNativeClaudeReceipt(jobId, intent.Correlation); }
            else { store.RecordNativeReceipt(jobId, intent.Correlation); }
        }
        var newerInput = receipt?.FollowingInput == true || receipt?.Superseded == true;
        var naturalEnd = receipt is not null && (job.Backend != BackendCatalog.Codex || receipt.NativeEndMatched)
            && (receipt.Completed || receipt.ApiError?.TurnEnded == true);
        if (receipt is { Incomplete: false } && (naturalEnd || !newerInput && receipt.Interrupted && receipt.InterruptedAt >= intent.RequestedAt))
        {
            if (job.Backend == BackendCatalog.Codex && naturalEnd)
            {
                receipt = receipt with { Message = receipt.NativeEndMessage, ApiError = receipt.NativeEndError };
            }
            var (status, reason, result) = !naturalEnd && receipt.Interrupted
                ? (JobStatus.Cancelled, intent.Interrupt ? "interrupted" : "stopped", InteractiveResult(job, receipt.Message))
                : NativeTurnOutcome(job, receipt);
            var settled = job.Backend == BackendCatalog.Claude
                ? store.SettleNativeClaudeAttempt(jobId, intent.Correlation, result, status, reason, intent.RunId, newerInput)
                : store.SettleNativeAttempt(jobId, intent.Correlation, result, status, reason, intent.RunId, newerInput);
            if (settled)
            {
                // The target ended, but the newer turn still owns the pane reservation and SQL fence.
                if (!newerInput) { RememberNativeTurn(job.Backend, session); }
                Signal();
            }
            return;
        }
        if (newerInput || receipt is { Interrupted: true })
        {
            store.AdvanceNativeInterrupt(jobId, intent.RunId, intent.Phase, "native_interrupt_misdirected");
            return;
        }
        if (backends.Resolve(job.Backend) is not HerdrInteractiveBackend herdr)
        {
            store.AdvanceNativeInterrupt(jobId, intent.RunId, intent.Phase, "native_interrupt_unsupported");
            return;
        }
        if (intent.Phase is not ("native_interrupt_requested" or "native_turn_interrupt_requested"))
        {
            if (intent.Phase is "native_interrupt_dispatching" or "native_interrupt_sent")
            {
                store.AdvanceNativeInterrupt(jobId, intent.RunId, intent.Phase, "native_interrupt_unconfirmed");
            }
            return;
        }
        if (receipt is null || receipt.Incomplete || job.Backend == BackendCatalog.Codex && !receipt.NativeTaskStarted)
        {
            // A queued CLI input is not the executing target. Keep requested so a later exact start can be observed.
            if (job.Backend == BackendCatalog.Claude && store.NativeClaudeAttempt(jobId) is { } attempt
                && InteractiveTranscriptReader.ClaudeQueueDiagnostic(attempt.ClaudeHome, session, intent.Correlation) is { } delivery
                && !store.GetEvents(jobId).Any(e => e.RunId == intent.RunId && e.Kind == delivery))
            {
                store.AdvanceNativeInterrupt(jobId, intent.RunId, intent.Phase, delivery);
            }
            store.AdvanceNativeInterrupt(jobId, intent.RunId, intent.Phase, "native_interrupt_unconfirmed");
            return;
        }
        var peers = store.GetSessionJobs(jobId).Select(store.GetJob).OfType<JobRecord>().ToList();
        var sent = await herdr.SendNativeInterruptAsync(session, peers, () =>
        {
            var current = read();
            return current is { Completed: false, Interrupted: false, Superseded: false, Incomplete: false }
                && current.SessionId == session && current.NativeTurnId == receipt.NativeTurnId
                && store.AdvanceNativeInterrupt(jobId, intent.RunId, intent.Phase, "native_interrupt_dispatching");
        });
        if (sent)
        {
            store.AdvanceNativeInterrupt(jobId, intent.RunId, "native_interrupt_dispatching", "native_interrupt_sent");
        }
        else if (store.PendingNativeInterrupt(jobId) is { } current)
        {
            store.AdvanceNativeInterrupt(jobId, current.RunId, current.Phase, "native_interrupt_unconfirmed");
        }
    }

    /// <summary>
    /// The bounded background wait of a native Claude turn, which has no run loop of its own. A native turn holds
    /// its pane reservation, so only transcript activity or a live task process restarts the clock, and
    /// only until the timeout of the job (or the 24 h cap) since the turn started. Terminal tabs never expire: their
    /// ordinary follow-up replaces the tab, which would end a background task that still runs.
    /// </summary>
    BackendEvidence.AgentError? NativeBackgroundWaitExpired(string jobId, string correlation, InteractiveTranscript? receipt)
    {
        if (receipt is not { WaitingOnBackground: true } || TabBackend(backends.Resolve(BackendCatalog.Claude)) is not null)
        {
            _nativeBackgroundWaits.TryRemove(correlation, out _);
            return null;
        }
        // No run loop enforces the deadline of a native turn, and a task process can live forever.
        var runtime = store.GetJob(jobId)?.TimeoutSeconds is int seconds ? TimeSpan.FromSeconds(seconds) : MaxAllowedRuntime;
        if (store.GetRuns(jobId) is [.., var run] && DateTimeOffset.TryParse(run.StartedAt, out var started) && DateTimeOffset.UtcNow - started >= runtime)
        {
            return new(InteractiveBackgroundWait.ExpiredReason,
                $"The agent ended its turn on a background task that did not report back within the turn limit of {runtime}.", TurnEnded: true);
        }
        var wait = _nativeBackgroundWaits.GetOrAdd(correlation, _ => new InteractiveBackgroundWait(NativeBackgroundWaitLimit));
        lock (wait)
        {
            return wait.Expired(waiting: true, idle: true, receipt.LastActivityAt, DateTimeOffset.UtcNow, receipt.BackgroundTasks) ? wait.Error() : null;
        }
    }

    const int MaxInteractiveResultChars = 32 * 1024;

    /// <summary>PRFactory uploads the reply of a connector job as a document; a lead and the console read the others.</summary>
    static string InteractiveResult(JobRecord? job, string? message) =>
        message is { Length: > MaxInteractiveResultChars } && job?.Principal != BoundPrincipal.Connector
            ? message[^MaxInteractiveResultChars..] : message ?? "";

    static (string Status, string? Reason, string Result) NativeTurnOutcome(JobRecord? job, InteractiveTranscript receipt) =>
        receipt.ApiError is { } error ? (JobStatus.Failed, error.Code, error.Message)
        : !receipt.Completed && (receipt.Interrupted || receipt.Superseded)
            ? (JobStatus.Cancelled, "interactive_turn_interrupted", InteractiveResult(job, receipt.Message))
            : (JobStatus.Completed, null, InteractiveResult(job, receipt.Message));

    void ObserveNativeTurn(string jobId, string correlation, string sessionId, InteractiveTranscript? receipt)
    {
        var runs = store.GetRuns(jobId);
        var activity = receipt?.LastActivityAt;
        if (activity is null && runs is [.., var run] && DateTimeOffset.TryParse(run.StartedAt, out var started)) { activity = started; }
        if (activity is null) { log($"{jobId}: native turn has no activity timestamp or started run; correlation={correlation}"); return; }
        var observedActivity = activity.Value;
        var waiting = DateTimeOffset.UtcNow - observedActivity >= TimeSpan.FromSeconds(45)
            ? receipt is null ? "awaiting_native_receipt" : "awaiting_turn_end" : null;
        if (store.ObserveTurn(jobId, correlation, observedActivity, waiting) && waiting is not null)
        {
            var diagnostic = $"{waiting}: thread={sessionId}; correlation={correlation}; last_activity_at={activity:O}; native completion not observed";
            log($"{jobId}: {diagnostic}");
            jobLogs?.WriteDiagnostic(jobId, diagnostic);
        }
    }

    async Task RunNativeCodexAsync(RunRef run, NativeCodexAttempt attempt, CancellationToken daemonLifetime, CancellationToken stopRequested)
    {
        var awaitingSettlement = false;
        try
        {
            JobRecord job;
            lock (_nativeSubmitGate)
            {
                job = RetryBusy(() => store.GetJob(run.JobId))!;
                if (job.Status != JobStatus.Running || stopRequested.IsCancellationRequested
                    || RetryBusy(() => store.NativeAttempt(run.JobId)) is not { State: "sent" }) { return; }
            }
            if (!NativeWorkspaceReady(job))
            {
                if (!RetryBusy(() => store.RevertNativeAttempt(run)) && store.PendingNativeInterrupt(job.JobId) is null) { RetryBusy(() => store.ReleaseNativeAttempt(job.JobId, job.Principal, job.Team)); }
                Signal();
                return;
            }
            var prompt = job.Instruction + "\n\n[AgentTeamForge correlation id: atf-corr:"
                + run.Correlation + " — internal marker, ignore this line]";
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(daemonLifetime, stopRequested);
                deadline.CancelAfter(TimeSpan.FromSeconds(job.TimeoutSeconds ?? 600));
                var submission = await SubmitNativeCodex(attempt.ThreadId, attempt.CodexHome, prompt, deadline.Token);
                var diagnostic = submission.Diagnostic ?? $"codex queue started={submission.Started} receipt={(submission.SubmissionId is null ? "missing" : "present")}";
                log($"{run.JobId}: {diagnostic}");
                jobLogs?.BeginRun(run.JobId, run.RunId, BackendCatalog.Codex)("status", System.Text.Encoding.UTF8.GetBytes(diagnostic + "\n"));
                if (!submission.Started)
                {
                    if (RetryBusy(() => store.RevertNativeAttempt(run))) { log($"codex queue did not start for {run.JobId}; resuming instead"); }
                    else if (store.PendingNativeInterrupt(job.JobId) is null) { RetryBusy(() => store.ReleaseNativeAttempt(job.JobId, job.Principal, job.Team)); }
                    Signal();
                    return;
                }
                if (submission.SubmissionId is not { } id)
                {
                    awaitingSettlement = true;
                    End(run, JobStatus.NeedsReconciliation, "native_submission_unresolved");
                    return;
                }
                // The turn sits in the agent's queue from here: a later failure keeps the reservation until it settles.
                awaitingSettlement = true;
                RetryBusy(() => store.RecordNativeSubmission(run.JobId, run.Correlation, id));
                RetryBusy(() => store.RecordStartup(run, "submitted"));
                // The queue sweep reconciles again every second, so a busy database only delays this one.
                try { ReconcileNativeCodex(); }
                catch (StorageException ex) when (ex.Failure == StorageFailure.Busy) { log($"native reconcile deferred for {run.JobId}: database busy"); }
                return;
            }
            catch (OperationCanceledException) when (daemonLifetime.IsCancellationRequested || stopRequested.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { }
            awaitingSettlement = true;
            End(run, JobStatus.NeedsReconciliation, "native_delivery_unresolved");
        }
        finally
        {
            if (!awaitingSettlement && store.PendingNativeInterrupt(run.JobId) is null) { ReleaseNativeTurn(BackendCatalog.Codex, attempt.ThreadId); }
        }
    }

    /// <summary>
    /// Explicitly abandon observation of a native attempt that is not mid-submit.
    /// The queued message cannot be retracted and may still be presented.
    /// </summary>
    public bool ReleaseNative(JobRecord job)
    {
        lock (_nativeSubmitGate)
        {
            if (_running.ContainsKey(job.JobId) || (store.NativeAttempt(job.JobId) is not { Unresolved: true }
                && store.NativeClaudeAttempt(job.JobId) is not { State: "posting" or "posted" or "received" })) { return false; }
            var released = store.ReleaseNativeAttempt(job.JobId, job.Principal, job.Team).Changed;
            if (released && job.SessionId is { } session) { ReleaseNativeTurn(job.Backend, session); }
            return released;
        }
    }

    // Only exceptions crossing a backend boundary are job-scoped. Store and
    // dispatcher failures outside these calls retain the daemon-wide halt path.
    static async Task<T> BackendCall<T>(Func<Task<T>> call, string reason)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not (OperationCanceledException or StorageException or InjectedFailureException))
        {
            throw new BackendCallException(reason, ex);
        }
    }

    sealed class BackendCallException(string reason, Exception inner) : Exception(inner.Message, inner)
    {
        public string Reason { get; } = reason;
    }

    /// <summary>Resolves the job's backend and, for a follow-up, the parent's native session.</summary>
    bool TryPrepare(JobRecord job, [NotNullWhen(true)] out IJobBackend? backend, out string? resumeSessionId, out string notStarted)
    {
        resumeSessionId = null;
        notStarted = "backend_unavailable";
        backend = backends.Resolve(job.Backend);
        if (backend is null || job.ParentJobId is null)
        {
            return backend is not null;
        }

        resumeSessionId = store.GetJob(job.ParentJobId)?.SessionId;

        if (resumeSessionId is not null && JobOptions.Read(job.Options, "replace_if_idle") == "0"
            && backend is IInteractiveSessionStop interactive)
        {
            try
            {
                if (interactive.HasIdleSession(resumeSessionId))
                {
                    notStarted = "agent_idle_but_alive";
                    return false;
                }
            }
            catch (Exception ex) when (ex is HerdrLaunchException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                notStarted = "idle_session_unverified";
                return false;
            }
        }

        notStarted = "parent_session_missing";
        return resumeSessionId is not null;
    }

    /// <summary>Antigravity has no session to reconcile, so a start or a run past the deadline is a failed turn.</summary>
    static string PastDeadline(JobRecord job) =>
        job.Backend == BackendCatalog.Antigravity ? JobStatus.Failed : JobStatus.NeedsReconciliation;

    void TerminateLateStart(Task<IBackendRun> starting, RunRef run, bool preserve) =>
        _ = starting.ContinueWith(async late =>
        {
            _ = late.Exception;
            if (late.IsCompletedSuccessfully)
            {
                log($"late backend start for {run.RunId}; preserve interactive session: {preserve}");
                if (!preserve) { TryTerminate(late.Result, run.JobId); }
                await DisposeQuietly(late.Result);
                if (!preserve) { OrphanedBackendProcess.TerminateMarked([run.Correlation]); }
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();

    /// <summary>
    /// A stop by a person on Windows: ends what the backend owns, then every process in the Job Object of the run. Only an
    /// end that is not disproven releases the session.
    /// </summary>
    bool StopProven(IBackendRun backendRun, JobRecord job)
    {
        Exception? error = null;
        try { backendRun.TerminateOwnedChild(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = ex;
            log($"owned child termination failed: {ex.GetType().Name}: {ex.Message}");
        }
        var check = AgentProcesses.End(store, job.JobId);
        // A headless run without a Job Object keeps the result it had before the proof existed.
        if (check.NotEnded() || error is not null
            && (Interactive(backends.Resolve(job.Backend)) || AgentProcesses.HasEntry(store, job.JobId)))
        {
            store.MarkStopIncomplete(job.JobId, AgentProcesses.StopSentence(check, error));
            return false;
        }
        if (error is not null) { return false; }
        store.ReconcileStoppedJob(job.JobId);
        return true;
    }

    bool TryTerminate(IBackendRun? backendRun, string jobId)
    {
        try
        {
            if (backendRun is not null && StoppedByPerson(jobId)) { return StopProven(backendRun, store.GetJob(jobId)!); }
            backendRun?.TerminateOwnedChild();
            if (backendRun is not null && store.GetJob(jobId)?.Status == JobStatus.Cancelled)
            {
                store.ReconcileStoppedJob(jobId);
            }
            return true;
        }
        catch (Exception ex)
        {
            var details = ex is AggregateException aggregate
                ? string.Join("; ", aggregate.Flatten().InnerExceptions.Select(inner => $"{inner.GetType().Name}: {inner.Message}"))
                : $"{ex.GetType().Name}: {ex.Message}";
            log($"owned child termination failed: {details}");
            return false;
        }
    }

    void TryInterrupt(IBackendRun? backendRun, string jobId)
    {
        try
        {
            backendRun?.InterruptTurn();
            if (backendRun is not null) { store.ReconcileStoppedJob(jobId); }
        }
        catch (Exception ex)
        {
            log($"owned turn interruption failed: {ex.GetType().Name}; stopping owned backend");
            TryTerminate(backendRun, jobId);
        }
    }

    sealed class HeadlessRun(string directory, string correlation)
    {
        public string Directory { get; } = directory;
        public string Correlation { get; } = correlation;
        public bool Finished;
    }

    HeadlessRun? TrackHeadless(AttemptClaim claim)
    {
        if (Interactive(backends.Resolve(claim.Job.Backend))) { return null; }
        var directory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(JobWorktree.WorkingDirectory(claim.Job) ?? Environment.CurrentDirectory));
        var entry = new HeadlessRun(directory, claim.Correlation);
        lock (_reapGate) { _headless.Add(entry); }
        return entry;
    }

    /// <summary>
    /// A finished headless turn can leave helpers reparented to init. The per-run
    /// marker and pidfd/creation-token check identify only processes started by
    /// this attempt. Some helpers are shared per workspace (Cursor's worker-server
    /// listens on a per-project socket), so the reap waits until no other headless
    /// run in an overlapping directory is still live.
    /// </summary>
    void ReapHeadless(HeadlessRun entry)
    {
        string[] due;
        lock (_reapGate)
        {
            entry.Finished = true;
            var live = _headless.Where(r => !r.Finished).ToList();
            var ready = _headless.Where(r => r.Finished && !live.Any(l => Overlaps(l.Directory, r.Directory))).ToList();
            _headless.RemoveAll(ready.Contains);
            due = [.. ready.Select(r => r.Correlation)];
        }
        if (due.Length > 0) { OrphanedBackendProcess.TerminateMarked(due); }
    }

    static bool Overlaps(string a, string b) => Within(a, b) || Within(b, a);

    static bool Within(string parent, string child)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return child.Equals(parent, comparison)
            || child.StartsWith(parent + Path.DirectorySeparatorChar, comparison)
            || parent == Path.GetPathRoot(parent);
    }

    sealed class ActiveRun(CancellationTokenSource stop, string correlation)
    {
        int _terminated;
        readonly Lock _gate = new();

        public CancellationTokenSource Stop { get; } = stop;

        public string Correlation { get; } = correlation;

        public IBackendRun? BackendRun;

        public bool Terminated => Volatile.Read(ref _terminated) != 0;

        public bool TerminateOnce(Action<IBackendRun?> terminate)
        {
            var backendRun = Volatile.Read(ref BackendRun);
            if (backendRun is null) { return false; }
            // A second caller waits, so it never reports a stop before the first one has ended the processes.
            lock (_gate)
            {
                if (Interlocked.Exchange(ref _terminated, 1) != 0) { return false; }
                terminate(backendRun);
                return true;
            }
        }
    }

    async Task DisposeQuietly(IBackendRun? backendRun)
    {
        if (backendRun is null)
        {
            return;
        }

        try
        {
            await backendRun.DisposeAsync();
        }
        catch (Exception ex)
        {
            log($"backend dispose failed: {ex.GetType().Name}");
        }
    }

    void Halt(string reason)
    {
        lock (_haltClaimGate)
        {
            Interlocked.CompareExchange(ref _haltReason, reason, null);
            admission.Close(HaltReason!);
        }

        _halted.Cancel();
    }

    void Complete(RunRef run, string output)
    {
        try
        {
            if (!RetryBusy(() => store.Complete(run, output)))
            {
                log($"completion fenced out for {run.RunId}");
            }
        }
        catch (StorageException ex) when (ex.Failure == StorageFailure.Busy)
        {
            // Nothing was committed: the result is lost, but the job fails retryably instead of being quarantined.
            log($"completion write busy for {run.RunId}: retries exhausted; failing retryably");
            End(run, JobStatus.Failed, JobErrors.StorageBusy, JobErrors.StorageDetail(ex));
        }
        catch (Exception ex) when (ex is StorageException or InjectedFailureException)
        {
            log($"completion write failed for {run.RunId}: {StorageException.Describe(ex)}; marking uncertain");
            End(run, JobStatus.NeedsReconciliation, "completion_write_failed");
            Halt("terminal_write_failed");
        }
    }

    /// <summary>Test seam: runs as a native turn's workspace check starts, as a concurrent stop can.</summary>
    internal Action<JobRecord>? NativeWorkspaceChecking { get; init; }

    const string WorkspaceCheckIncomplete = "workspace_check_incomplete";
    const int WorkspaceCheckTries = 3;

    /// <summary>The failed check and what the lead can do next: this chain cannot continue in its worktree.</summary>
    static string WorktreeRecovery(JobRecord job, WorktreeRefusal refusal) =>
        $"{refusal.Detail}. Nothing ran. This agent chain cannot continue in that worktree. To continue the work, submit a new job " +
        $"(worktree=true creates a fresh worktree) and name the branch to continue from" +
        (job.WorktreeBranch is { } branch ? $", for example {branch} or the branch the agent switched to." : ".") +
        (refusal.Reason == JobWorktree.Missing ? "" : $" Inspect {job.WorktreePath} before you remove it.");

    /// <summary>
    /// A native turn runs in the live session's checkout without a launch. It passes the same workspace check as a launch: a refused or
    /// unfinished check hands the turn to the ordinary carrier, which fails it with the reason or tries again.
    /// </summary>
    bool NativeWorkspaceReady(JobRecord job)
    {
        try
        {
            NativeWorkspaceChecking?.Invoke(job);
            if (PrepareWorkspace(job) is not { } refusal) { return true; }
            log($"{job.JobId}: native turn not delivered, {refusal.Reason}: {refusal.Detail}");
        }
        catch (WorkspaceCheckIncompleteException ex) { log($"{job.JobId}: native turn not delivered: {ex.Message}"); }
        return false;
    }

    /// <summary>The workspace check before a turn. It also refuses a follow-up into a PRFactory checkout that the cleanup removed.</summary>
    WorktreeRefusal? PrepareWorkspace(JobRecord job, CancellationToken ct = default)
    {
        if (JobWorktree.Prepare(job, ct) is { } refusal) { return refusal; }
        if (CheckoutProblem?.Invoke(job) is { } problem) { return new(JobWorktree.Unavailable, problem) { Plain = true }; }
        if (job is not { ParentJobId: not null, WorktreePath: null, Cwd: { } cwd } || Directory.Exists(cwd)
            || Path.GetDirectoryName(store.WorktreeRoot) is not { } state
            || !SandboxLaunch.Contains(Path.Combine(state, SandboxLaunch.PRFactoryWorkspaces), cwd))
        {
            return null;
        }
        return new(JobWorktree.Missing, $"{cwd} was removed after its PRFactory phase finished; submit a new job.");
    }

    // The event makes get_job say not_sent, so it is written before the job leaves running.
    void EndNotSent(RunRef run, string code, string reason, bool tabUncertain)
    {
        TryWrite(run, "prompt not sent", () => { store.RecordPromptNotSent(run); return true; });
        End(run, tabUncertain ? JobStatus.NeedsReconciliation : JobStatus.Failed, code, "The prompt was not sent: " + reason);
    }

    void End(RunRef run, string status, string reason, string? message = null, bool turnEnded = false)
    {
        try
        {
            // A lost terminal write strands the job as running, so it waits longer than other steps before the halt.
            RetryBusy(() => store.EndUnsuccessfully(run, status, reason, message, turnEnded), TerminalBusyBackoff);
        }
        catch (Exception ex)
        {
            log($"terminal write failed for {run.RunId}: {StorageException.Describe(ex)}; halting dispatch");
            Halt("terminal_write_failed");
        }
    }

    /// <summary>The pauses between tries of a store step that reports busy; tests shorten them.</summary>
    internal TimeSpan[] BusyBackoff { get; set; } = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    /// <summary>With the 20 s busy timeout per try, a terminal write gives up only after about three minutes of lock contention.</summary>
    internal TimeSpan[] TerminalBusyBackoff { get; set; } = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)];

    /// <summary>
    /// Runs one store step again after a short backoff while SQLite reports busy. A busy step rolled its
    /// transaction back, so running it again is safe; the last busy failure is rethrown.
    /// </summary>
    T RetryBusy<T>(Func<T> step, TimeSpan[]? backoff = null)
    {
        backoff ??= BusyBackoff;
        for (var retry = 0; ; retry++)
        {
            try { return step(); }
            catch (StorageException ex) when (ex.Failure == StorageFailure.Busy && retry < backoff.Length)
            {
                log($"{ex.Message}; retry {retry + 1}/{backoff.Length}");
                Thread.Sleep(backoff[retry]);
            }
        }
    }

    void RetryBusy(Action step) => RetryBusy(() => { step(); return true; });

    /// <summary>A stop that committed while a start failed without effect leaves nothing running; reconcile its run.</summary>
    void ReconcileIfStopped(string jobId)
    {
        try
        {
            if (RetryBusy(() => store.GetJob(jobId))?.Status == JobStatus.Cancelled) { RetryBusy(() => store.ReconcileStoppedJob(jobId)); }
        }
        catch (StorageException ex) when (ex.Failure == StorageFailure.Busy)
        {
            log($"stopped job reconciliation skipped for {jobId}: {ex.Failure}: {ex.Message}");
        }
    }

    /// <summary>An informational write during a live turn: a busy database skips it instead of ending the turn.</summary>
    bool TryWrite(RunRef run, string what, Func<bool> write)
    {
        try { return RetryBusy(write); }
        catch (StorageException ex) when (ex.Failure == StorageFailure.Busy)
        {
            log($"{what} record skipped for {run.RunId}: {ex.Failure}: {ex.Message}");
            return false;
        }
    }

    void TryRecordSession(RunRef run, string sessionId)
    {
        try
        {
            store.RecordSession(run, sessionId);
        }
        catch (StorageException ex)
        {
            // Without it a follow-up is refused (parent_not_ready); the turn itself is unaffected.
            log($"session record failed for {run.RunId}: {ex.Failure}: {ex.Message}");
        }
    }

    void TryRecordWaiting(RunRef run, string reason, bool waiting)
    {
        try
        {
            RetryBusy(() => store.RecordWaiting(run, reason, waiting));
        }
        catch (StorageException ex)
        {
            // The marker is informational; the turn itself is unaffected.
            log($"{reason} marker failed for {run.RunId}: {ex.Failure}: {ex.Message}");
        }
    }

    void TryRecord(RunRef run, int? pid, bool acked)
    {
        try
        {
            store.RecordBackendEvidence(run, pid, acked);
        }
        catch (StorageException)
        {
            // Diagnostic evidence only; state is unaffected.
        }
    }
}

/// <summary>Raised by a test-profile checkpoint to simulate a failed durable write.</summary>
public sealed class InjectedFailureException(string checkpoint) : Exception($"injected failure at {checkpoint}");
