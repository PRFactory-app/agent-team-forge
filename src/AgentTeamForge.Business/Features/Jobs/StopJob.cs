using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.DAL.Sqlite;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>What a reconciled stop observed: nothing stopped, an owned agent closed, or no ownership record left.</summary>
public enum ReconcileStop { Refused, Stopped, NoRecord }

/// <summary>Commits cancellation before asking the dispatcher to stop its owned backend run.</summary>
public sealed class StopJob(JobStore store, BoundPrincipal principal, Action<string> cancelRunning, Action<string>? closeUnclaimedFollowUp = null, Func<JobRecord, ReconcileStop>? stopReconciled = null, Action<JobRecord>? forgetReconciledOwnership = null, Action<string>? interruptRunning = null, Func<JobRecord, bool>? releaseNative = null, Action? signal = null, bool interruptOnlyRunning = false)
{
    public const string AbsentOutcome = "stopped_absent";

    public JobResult Execute(string jobId) => Execute(jobId, false);

    /// <summary>Read-only capability; the release operation rechecks and never falls through to closing an agent.</summary>
    internal static bool ReleaseAvailable(JobStore store, string jobId, string status) =>
        (status == JobStatus.NeedsReconciliation || store.PendingNativeInterrupt(jobId) is not null)
        && (store.NativeAttempt(jobId) is { Unresolved: true }
            || store.NativeClaudeAttempt(jobId) is { State: "posting" or "posted" or "received" });

    public JobResult Release(string jobId) => Execute(jobId, false, true);

    public JobResult Execute(string jobId, bool interrupt) => Execute(jobId, interrupt, false);

    JobResult Execute(string jobId, bool interrupt, bool releaseOnly)
    {
        if (string.IsNullOrWhiteSpace(jobId) || jobId.Length > 64)
        {
            return JobResult.Fail(JobErrors.InvalidRequest, "job_id is required (at most 64 characters).");
        }

        try
        {
            var current = store.GetJob(jobId);
            if (current is null || current.Principal != principal.Principal || current.Team != principal.Team)
            {
                return JobResult.Fail(JobErrors.NotFound, $"No job {jobId} for this principal/team.");
            }
            // The connector's interrupt must never become a full stop, which would also cancel the queued turns.
            bool LeaveUncertain(JobRecord job) => interrupt && interruptOnlyRunning && job.Status == JobStatus.NeedsReconciliation;
            if (LeaveUncertain(current)) { return JobResult.Ok(GetJob.ToView(current), "unchanged"); }
            if (releaseOnly && ReleaseAvailable(store, jobId, current.Status) && releaseNative?.Invoke(current) == true)
            {
                return JobResult.Ok(GetJob.ToView(store.GetJob(jobId)!), "native_released") with
                { Detail = "Observation was released without a confirmed stop; the agent may still run. Use stop_agent to close its session." };
            }
            if (releaseOnly)
            {
                return JobResult.Fail(JobErrors.NativeReleaseUnavailable, "This job cannot be released without stopping its agent; refresh its status.");
            }
            if (store.RequestNativeInterrupt(jobId, interrupt))
            {
                signal?.Invoke();
                current = store.GetJob(jobId)!;
                var intent = store.PendingNativeInterrupt(jobId);
                if (intent is null) { return NativeFinished(store.GetJob(jobId)!, cancelledQueued: current.Attempts == 0); }
                var nativeOutcome = current.ReasonCode is "native_interrupt_unconfirmed" or "native_interrupt_misdirected" or "native_interrupt_unsupported"
                    ? current.ReasonCode : "native_interrupt_pending";
                return JobResult.Ok(GetJob.ToView(current), nativeOutcome) with
                { Detail = "No clean stop is confirmed; the agent may still run. The session remains fenced. Use stop_agent to close it, or explicitly release observation." };
            }
            current = store.GetJob(jobId)!;
            if (current.Status is JobStatus.Completed or JobStatus.Cancelled or JobStatus.Failed
                && (store.NativeAttempt(jobId) is not null || store.NativeClaudeAttempt(jobId) is not null))
            {
                return NativeFinished(current);
            }
            if (LeaveUncertain(current)) { return JobResult.Ok(GetJob.ToView(current), "unchanged"); }
            if (current.Status == JobStatus.NeedsReconciliation)
            {
                ReconcileStop observed;
                try { observed = stopReconciled?.Invoke(current) ?? ReconcileStop.Refused; }
                catch (Exception ex) when (ex is HerdrLaunchException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    return Incomplete(jobId, IncompleteStop.Record(store, current, ex));
                }
                if (observed == ReconcileStop.Refused)
                {
                    var survivors = Agents.Backends.OrphanedBackendProcess.Survivors([.. store.GetRuns(jobId).Select(r => r.Correlation)]);
                    if (survivors.Count > 0)
                    {
                        return Incomplete(jobId, IncompleteStop.Record(store, current, new Agents.Backends.AgentProcessSurvivedException(survivors)));
                    }
                    return JobResult.Fail(JobErrors.OwnershipNotProven,
                        "Job needs reconciliation and ATF could not prove it still owns the agent (no owned Herdr pane / marked process); nothing was stopped. Inspect get_job and the pane.");
                }
                // With no ownership record left, or a fence cleared since the owned stop, peers must be checked atomically with the cancel.
                var stopped = store.CancelReconciled(jobId, principal.Principal, principal.Team,
                    requireIdlePeers: observed == ReconcileStop.NoRecord, requireIdlePeersIfUnfenced: true);
                if (stopped.PeerActive)
                {
                    return JobResult.Fail(JobErrors.OwnershipNotProven,
                        "Another turn on this agent session was admitted while it was being stopped; nothing was cancelled or forgotten. Stop that job (stop_job) or retry after it ends.");
                }
                if (stopped.Changed) { forgetReconciledOwnership?.Invoke(current); }
                // "stopped_absent": the stop only cancelled the row because no owned pane or marked process remained (NoRecord).
                return JobResult.Ok(GetJob.ToView(stopped.Job!), !stopped.Changed ? "unchanged" : observed == ReconcileStop.NoRecord ? AbsentOutcome : "stopped");
            }
            if (interrupt && interruptRunning is null) { return JobResult.Fail(JobErrors.BackendUnavailable, "interrupt_job is not supported for this job; use stop_job."); }
            var outcome = store.Cancel(jobId, principal.Principal, principal.Team, interrupt);
            if (outcome.Job is null)
            {
                return JobResult.Fail(JobErrors.NotFound, $"No job {jobId} for this principal/team.");
            }

            if (outcome.WasRunning)
            {
                if (interrupt) { interruptRunning!(jobId); } else { cancelRunning(jobId); }
                if (store.GetJob(jobId) is { ReasonCode: JobReasons.StopIncomplete }) { return Incomplete(jobId, store.StopSurvivors(jobId) ?? ""); }
            }
            else if (outcome.Changed)
            {
                closeUnclaimedFollowUp?.Invoke(jobId);
            }

            return JobResult.Ok(GetJob.ToView(outcome.Job), outcome.Changed ? "stopped" : "unchanged");
        }
        catch (Exception ex) when (ex is HerdrLaunchException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return JobResult.Fail(JobErrors.OwnershipNotProven, $"Could not stop the agent: {ex.Message}");
        }
        catch (StorageException ex)
        {
            return JobResult.Fail(JobErrors.FromStorage(ex), JobErrors.StorageDetail(ex));
        }
    }

    JobResult Incomplete(string jobId, string names) =>
        JobResult.Ok(GetJob.ToView(store.GetJob(jobId)!) with { StopIncomplete = names }, IncompleteStop.Outcome) with
        { Detail = IncompleteStop.Detail(names) };

    JobResult NativeFinished(JobRecord job, bool cancelledQueued = false)
    {
        var resolved = store.NativeInterruptResolved(job.JobId);
        var outcome = (resolved || cancelledQueued) && job.ReasonCode is "stopped" or "interrupted" ? job.ReasonCode : "unchanged";
        return JobResult.Ok(GetJob.ToView(job), outcome) with
        { Detail = resolved && job.Status is JobStatus.Completed or JobStatus.Failed ? "The stop arrived after the turn ended; its actual result is preserved." : null };
    }
}
