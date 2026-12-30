using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>Stops an owned interactive session after its turn, including quarantined restart ownership.</summary>
public sealed class StopAgent(JobStore store, BoundPrincipal principal, BackendCatalog backends,
    Func<JobRecord, bool>? settleCompletedInteractive = null, TimeSpan? settleWait = null,
    Action<string>? cancelRunning = null, Func<string, bool>? executionStopped = null,
    Func<IReadOnlyCollection<string>, IReadOnlyCollection<int>, bool>? endProcesses = null,
    Func<IReadOnlyCollection<string>, IReadOnlyList<string>>? survivors = null)
{
    readonly Func<IReadOnlyCollection<string>, IReadOnlyCollection<int>, bool> endProcesses = endProcesses ?? OrphanedBackendProcess.End;
    readonly Func<IReadOnlyCollection<string>, IReadOnlyList<string>> survivors = survivors ?? OrphanedBackendProcess.Survivors;
    readonly TimeSpan settleWait = settleWait ?? TimeSpan.FromSeconds(5);

    /// <summary>Connector authority and KillAgent explicitly close execution, including active native turns.</summary>
    public JobResult CancelAndClose(string jobId)
    {
        try
        {
            var job = store.GetJob(jobId);
            if (job is null || job.Principal != principal.Principal || job.Team != principal.Team) { return JobResult.Fail(JobErrors.NotFound); }
            var backend = backends.Resolve(job.Backend);
            if (backend is HerdrInteractiveBackend herdr)
            {
                lock (herdr.SessionStopGate) { return Close(job, backend); }
            }
            return Close(job, backend);
        }
        catch (StorageException ex) { return JobResult.Fail(JobErrors.FromStorage(ex), JobErrors.StorageDetail(ex)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or HerdrLaunchException)
        { return Failed(jobId, ex); }
    }

    /// <summary>Records the incomplete stop before the failure is returned.</summary>
    JobResult Failed(string jobId, Exception error)
    {
        try
        {
            return JobResult.Fail(JobErrors.OwnershipNotProven,
                IncompleteStop.Detail(IncompleteStop.Record(store, store.GetJob(jobId)!, error)));
        }
        catch (StorageException ex) { return JobResult.Fail(JobErrors.FromStorage(ex), JobErrors.StorageDetail(ex)); }
    }

    /// <summary>Ends the processes of every turn of the session; true when that is proven.</summary>
    bool EndSession(IReadOnlyList<string> peers)
    {
        var runs = peers.SelectMany(store.GetRuns).ToList();
        return runs.Count == 0 || endProcesses([.. runs.Select(r => r.Correlation)],
            [.. runs.Where(r => r.BackendPid.HasValue).Select(r => r.BackendPid!.Value)]);
    }

    /// <summary>After a proven stop: cancels the turns in reconciliation and lifts the session fence.</summary>
    void Reconciled(string jobId, IReadOnlyList<string> peers)
    {
        foreach (var peer in peers)
        {
            if (store.GetJob(peer)?.Status == JobStatus.NeedsReconciliation)
            {
                store.CancelReconciled(peer, principal.Principal, principal.Team);
            }
        }
        store.ReconcileStoppedSession(jobId);
    }

    JobResult Close(JobRecord job, IJobBackend? backend)
    {
        var peers = store.GetSessionJobs(job.JobId);
        if (peers.Select(store.GetJob).OfType<JobRecord>().Any(peer => peer.Principal != principal.Principal || peer.Team != principal.Team))
        { return JobResult.Fail(JobErrors.OwnershipNotProven); }
        store.FenceSessionForClose(job.JobId);
        bool closed;
        if (backend is HerdrInteractiveBackend herdr)
        {
            closed = herdr.StopOwnedJobs(peers) || executionStopped is not null && peers.All(executionStopped);
        }
        else if ((backend as WtInteractiveBackend ?? (backend as MacInteractiveBackend)?.Tabs) is { } tabs)
        {
            closed = false;
            foreach (var peer in peers) { closed |= tabs.StopOwnedJob(peer); }
            closed &= !peers.Any(tabs.OwnsLiveJob);
        }
        else if (job.SessionId is { } session && backend is IInteractiveSessionStop interactive)
        {
            closed = interactive.StopIdleSession(session) || executionStopped is not null && peers.All(executionStopped);
        }
        else
        {
            foreach (var peer in peers)
            {
                store.Cancel(peer, principal.Principal, principal.Team);
                cancelRunning?.Invoke(peer);
            }
            if (EndSession(peers))
            {
                foreach (var peer in peers.Where(p => store.GetJob(p)?.ReasonCode == JobReasons.StopIncomplete))
                {
                    store.CancelReconciled(peer, principal.Principal, principal.Team);
                }
            }
            closed = executionStopped is not null && peers.All(executionStopped);
        }
        if (!closed) { return JobResult.Fail(JobErrors.OwnershipNotProven, "Session close is unconfirmed; execution remains fenced. Retry stop_agent."); }
        store.ConfirmSessionClosed(job.JobId);
        // Retire owned observers and in-flight queue calls after the explicit logical stop commits.
        foreach (var peer in peers) { cancelRunning?.Invoke(peer); }
        if (backend is HerdrInteractiveBackend stopped) { stopped.ForgetStoppedJobs(peers); }
        return JobResult.Ok(GetJob.ToView(store.GetJob(job.JobId)!), "agent_stopped");
    }

    /// <summary>
    /// Bulk-cleanup stop: under the same gate ordinary stop uses, fences the session atomically (refused if any peer is
    /// not finished or the session is already fenced), re-proves the pane idle, then runs the ordinary stop.
    /// If no close was attempted (the ordinary stop writes its stop_fenced marker just before issuing one) the
    /// reservation is released; once a close was attempted the marker and fence stay, whatever the outcome.
    /// </summary>
    public JobResult ExecuteBulk(string jobId, Func<bool> finalIdleCheck)
    {
        try
        {
            var job = store.GetJob(jobId);
            if (job is null || job.Principal != principal.Principal || job.Team != principal.Team) { return JobResult.Fail(JobErrors.NotFound, $"No job {jobId} for this principal/team."); }
            if (backends.Resolve(job.Backend) is HerdrInteractiveBackend herdr)
            {
                lock (herdr.SessionStopGate) { return Bulk(job, finalIdleCheck); }
            }
            return Bulk(job, finalIdleCheck);
        }
        catch (StorageException ex)
        {
            return JobResult.Fail(JobErrors.FromStorage(ex), JobErrors.StorageDetail(ex));
        }
    }

    JobResult Bulk(JobRecord job, Func<bool> finalIdleCheck)
    {
        var before = store.GetEvents(job.JobId).Select(e => e.Seq).DefaultIfEmpty(0).Max();
        if (!store.TryFenceSessionForBulkStop(job.JobId)) { return JobResult.Fail(JobErrors.ParentNotReady, "The session has unfinished or fenced work; nothing was stopped."); }
        JobResult result;
        try { result = finalIdleCheck() ? Execute(job.JobId) : JobResult.Fail(JobErrors.ParentNotReady, "The pane is no longer proven idle; nothing was stopped."); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { result = JobResult.Fail(JobErrors.BackendUnavailable, ex.Message); }
        var closeAttempted = store.GetEvents(job.JobId).Any(e => e.Seq > before && e.Kind == "stop_fenced");
        if (result.Outcome != "agent_stopped" && !closeAttempted) { store.ReconcileStoppedJob(job.JobId); }
        return result;
    }

    public JobResult Execute(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || jobId.Length > 64)
        {
            return JobResult.Fail(JobErrors.InvalidRequest, "job_id is required (at most 64 characters).");
        }

        try
        {
            var job = store.GetJob(jobId);
            if (job is null || job.Principal != principal.Principal || job.Team != principal.Team)
            {
                return JobResult.Fail(JobErrors.NotFound, $"No job {jobId} for this principal/team.");
            }
            if (store.PendingNativeInterrupt(jobId) is not null) { return CancelAndClose(jobId); }
            if (job.Status == JobStatus.Queued)
            {
                return JobResult.Fail(JobErrors.InvalidRequest, $"Job {jobId} is queued and has no agent yet; use stop_job to cancel it.");
            }
            if (job.Status == JobStatus.Running)
            {
                // A lead often stops right after the agent's DONE message, before the run loop records the turn.
                // Wait (holding nothing) for the normal settle path to complete the job; never cancel a running turn here.
                var deadline = DateTimeOffset.UtcNow + settleWait;
                while (store.GetJob(jobId)?.Status == JobStatus.Running
                       && settleCompletedInteractive?.Invoke(job) != true && DateTimeOffset.UtcNow < deadline)
                {
                    Thread.Sleep(250);
                }
                job = store.GetJob(jobId)!;
                if (job.Status is JobStatus.Running or JobStatus.Queued)
                {
                    // Queued: a failed native follow-up delivery was reverted while waiting.
                    return JobResult.Fail(JobErrors.InvalidRequest, $"Job {jobId} is still {(job.Status == JobStatus.Running ? "running (its agent turn has not finished or the result is not recorded yet)" : "in flight (queued again)")}; "
                        + "retry stop_agent after the turn ends. Native stop_job interrupts a turn and keeps its session; stop_agent closes it.");
                }
            }
            // The whole session closes, so no deferred turn of any job on it may start afterwards.
            foreach (var peer in store.GetSessionJobs(job.JobId).Append(job.JobId).Distinct()) { store.CancelDeferredChildren(peer); }
            var backend = backends.Resolve(job.Backend);
            var stopped = false;
            if (backend is HerdrInteractiveBackend herdr)
            {
                lock (herdr.SessionStopGate)
                {
                    var peers = store.GetSessionJobs(job.JobId);
                    if (!herdr.HasOwnedJobs(peers))
                    {
                        if (job.Status == JobStatus.NeedsReconciliation)
                        {
                            var resolved = store.CancelReconciled(job.JobId, principal.Principal, principal.Team, requireIdlePeers: true);
                            return resolved.PeerActive
                                ? JobResult.Fail(JobErrors.ParentNotReady)
                                : JobResult.Ok(GetJob.ToView(resolved.Job!), "agent_not_running");
                        }
                        return store.IsSessionFenced(job.JobId)
                            ? JobResult.Fail(JobErrors.BackendUnavailable, "The session is fenced after a daemon restart and ATF no longer owns a Herdr pane for it; there is no agent to close.")
                            : JobResult.Ok(GetJob.ToView(job), "agent_not_running");
                    }
                    if (!store.TryFenceSessionForStop(job.JobId))
                    {
                        return JobResult.Fail(JobErrors.ParentNotReady, "Another turn in this agent session started; stop that job (stop_job) or retry stop_agent after it ends.");
                    }
                    stopped = herdr.StopOwnedJobs(peers);
                    if (stopped)
                    {
                        foreach (var peerId in peers)
                        {
                            if (store.GetJob(peerId)?.Status == JobStatus.NeedsReconciliation)
                            {
                                store.CancelReconciled(peerId, principal.Principal, principal.Team);
                            }
                        }
                        store.ReconcileStoppedSession(job.JobId);
                        herdr.ForgetStoppedJobs(peers);
                    }
                }
            }
            else
            {
                stopped = job.SessionId is { } sessionId
                    && backend is IInteractiveSessionStop interactive && interactive.StopIdleSession(sessionId);
                var peers = store.GetSessionJobs(job.JobId);
                var tabs = backend as WtInteractiveBackend ?? (backend as MacInteractiveBackend)?.Tabs;
                var pending = job.Status == JobStatus.NeedsReconciliation
                    || tabs is null && job.Status is JobStatus.Completed or JobStatus.Failed
                        && (peers.Any(p => store.StopSurvivors(p) is not null)
                            || survivors([.. peers.SelectMany(store.GetRuns).Select(r => r.Correlation)]).Count > 0);
                var tabsStopped = false;
                if (tabs is not null && !peers.Any(p => store.GetJob(p)?.Status == JobStatus.Running))
                {
                    // The retained sidecar lets a retry find the tab again.
                    foreach (var peer in peers) { tabsStopped |= tabs.StopOwnedJob(peer); }
                    tabsStopped &= !peers.Any(tabs.OwnsLiveJob);
                    stopped |= tabsStopped;
                    pending |= peers.Any(p => store.StopSurvivors(p) is not null);
                }
                if (pending)
                {
                    if (!store.TryFenceSessionForStop(job.JobId))
                    {
                        return JobResult.Fail(JobErrors.ParentNotReady, "Another turn in this agent session started; stop that job (stop_job) or retry stop_agent after it ends.");
                    }
                    // A stopped terminal tab is its own proof; a headless agent needs the proof of its processes.
                    if (!EndSession(peers) && !tabsStopped)
                    {
                        return JobResult.Fail(JobErrors.OwnershipNotProven, "A marked backend process survived termination; the job was left fenced.");
                    }
                    Reconciled(job.JobId, peers);
                    stopped = true;
                }
            }
            return JobResult.Ok(GetJob.ToView(store.GetJob(jobId)!), stopped ? "agent_stopped" : "agent_not_running");
        }
        catch (StorageException ex)
        {
            return JobResult.Fail(JobErrors.FromStorage(ex), JobErrors.StorageDetail(ex));
        }
        catch (InvalidOperationException ex) { return Failed(jobId, ex); }
        catch (Exception ex) when (ex is HerdrLaunchException or IOException or UnauthorizedAccessException)
        {
            return JobResult.Fail(JobErrors.BackendUnavailable, $"Herdr control failed: {ex.Message}");
        }
    }
}
