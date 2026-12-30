using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Business.Features.Agents.Backends;
using System.Text;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>
/// Accepts a new job that resumes the parent's recorded native session on the
/// parent's backend and cwd. An interrupt cancels a running parent in the same
/// transaction that accepts the new turn.
/// </summary>
public sealed class FollowUpJob(JobStore store, BoundPrincipal principal, AcceptJob accept, Action<string>? cancelRunning = null,
    Func<int, byte[]>? readProcessEnvironment = null, Func<JobRecord, bool>? reconcileIdleInteractive = null,
    Func<JobRecord, bool>? hasIdleInteractive = null, Func<JobRecord, bool>? settleCompletedInteractive = null)
{
    public const string Operation = "job_follow_up";

    public JobResult Execute(FollowUpRequest request)
    {
        if (request.Instruction is { } instruction && accept.InstructionError(instruction, null) is { } instructionError)
        {
            return instructionError;
        }
        var invalid = (string.IsNullOrWhiteSpace(request.ParentJobId) || request.ParentJobId.Length > 64
                ? "Invalid job_id: must be 1 to 64 characters." : null)
            ?? accept.KeyOrInstructionError(request.IdempotencyKey, request.Instruction)
            ?? AcceptJob.LimitsError(request.TimeoutSeconds, request.QueueTtlSeconds)
            ?? AcceptJob.OptionError("model", request.Model) ?? AcceptJob.OptionError("effort", request.Effort);
        if (invalid is not null)
        {
            return JobResult.Fail(JobErrors.InvalidRequest, invalid);
        }

        JobRecord? parent;
        try
        {
            parent = store.GetJob(request.ParentJobId);
        }
        catch (StorageException ex)
        {
            return JobResult.Fail(JobErrors.FromStorage(ex));
        }

        if (parent is null || parent.Principal != principal.Principal || parent.Team != principal.Team)
        {
            return JobResult.Fail(JobErrors.NotFound);
        }

        if (accept.InstructionError(request.Instruction, parent.Backend) is { } deliveryError)
        {
            return deliveryError;
        }

        // A ticket-page message is offered again after a crash. Its delivery options can differ by then, for example
        // because the session is bound now, so the accepted job is found by its key and its immutable inputs.
        if (request.HoldNative && request.LeadSessionId is null)
        {
            try
            {
                if (store.FindByKey(principal.Principal, principal.Team, Operation, request.IdempotencyKey) is { } accepted)
                {
                    return accepted.Instruction == request.Instruction && accepted.TargetAgent == parent.TargetAgent
                        && accepted.Options.Contains(";queue_first=1", StringComparison.Ordinal) == (request.QueueFirst && request.Defer)
                        && store.GetSessionJobs(parent.JobId).Contains(accepted.JobId)
                        ? JobResult.Ok(GetJob.ToView(accepted), "existing")
                        : JobResult.Fail(JobErrors.IdempotencyConflict);
                }
            }
            catch (StorageException ex) { return JobResult.Fail(JobErrors.FromStorage(ex)); }
        }

        // Queued descendants have no own session yet; inherit native delivery
        // capability from the chain, while retaining the addressed job for idempotency.
        string? sessionId;
        try
        {
            sessionId = parent.SessionId ?? store.GetSessionJobs(parent.JobId)
                .Select(store.GetJob).FirstOrDefault(j => j?.SessionId is not null)?.SessionId;
        }
        catch (StorageException ex) { return JobResult.Fail(JobErrors.FromStorage(ex)); }
        var nativeCodex = parent.Backend == BackendCatalog.Codex && sessionId is not null
            && !request.Interrupt && request.ReplaceIfIdle && Encoding.UTF8.GetByteCount(request.Instruction) <= 16 * 1024
            && request.Model is null && request.Effort is null;
        // Leave room for the fixed correlation marker in Claude's 16 KiB inbox line.
        var nativeClaude = parent.Backend == BackendCatalog.Claude && sessionId is not null
            && !request.AsUserInput && !request.Interrupt && request.ReplaceIfIdle && Encoding.UTF8.GetByteCount(request.Instruction) <= 16 * 1024 - 256
            && request.Model is null && request.Effort is null;
        var defer = request.Defer;

        // Ctrl+C can leave the durable run active after Codex has returned to its
        // input editor. `codex queue` acknowledges that stale turn but never
        // presents its queued prompt. A follow-up replaces this verified idle turn.
        bool interruptRunning;
        try
        {
            var interruptedInTui = nativeCodex && parent.Status == JobStatus.Running
                && hasIdleInteractive?.Invoke(parent) == true;
            if (interruptedInTui && settleCompletedInteractive?.Invoke(parent) == true)
            {
                // It finished normally before the sweep recorded it: keep its result, never cancel it.
                interruptedInTui = false;
                parent = store.GetJob(parent.JobId) ?? parent;
            }
            interruptRunning = parent.Status == JobStatus.Running && (request.Interrupt || interruptedInTui);
            // Retry lookup must precede mutable readiness checks: accepted work may
            // now be running, or fenced after a daemon crash. Admit still checks the fingerprint.
            if (!store.HasAcceptedKey(principal.Principal, principal.Team, Operation,
                request.LeadSessionId is null ? request.IdempotencyKey : request.LeadSessionId + ":" + request.IdempotencyKey))
            {
                // Resuming a session that is still in a turn would race the running agent;
                // defer waits for its terminal state; interrupt cancels it atomically.
                var deferred = defer && !interruptRunning && parent.Status is JobStatus.Queued or JobStatus.Running;
                if (!deferred && (parent.SessionId is null || parent.Status is not (JobStatus.Completed or JobStatus.Cancelled or JobStatus.Failed or JobStatus.NeedsReconciliation)
                    && !interruptRunning))
                {
                    return JobErrors.ParentNotReadyResult(store, parent.JobId);
                }

                if (interruptRunning && cancelRunning is null)
                {
                    return JobResult.Fail(JobErrors.DaemonUnhealthy);
                }

                var runs = interruptRunning || deferred ? [] : store.GetRuns(parent.JobId);
                // A headless sibling may have ended before recording its own session.
                // Reconcile only terminal runs with owned process evidence, never TUIs.
                foreach (var peerId in store.GetSessionJobs(parent.JobId))
                {
                    if (store.GetJob(peerId) is not { } peer) { continue; } // Concurrent prune.
                    if (peer.Status == JobStatus.NeedsReconciliation
                        && reconcileIdleInteractive?.Invoke(peer) == true) { continue; }
                    var peerRuns = store.GetRuns(peerId);
                    if (peer.Status is JobStatus.NeedsReconciliation or JobStatus.Cancelled && peerRuns.Count > 0
                        && peerRuns.All(r => r.State != "started")
                        && (OperatingSystem.IsWindows() ? AgentProcesses.Check(store, peerId).Proof == RunProof.Ended
                            : peerRuns[^1].BackendPid is not null
                                && !OrphanedBackendProcess.HasMarkedProcess([.. peerRuns.Select(r => r.Correlation)],
                                    [.. peerRuns.Where(r => r.BackendPid.HasValue).Select(r => r.BackendPid!.Value)], readProcessEnvironment)))
                    {
                        store.ReconcileStoppedJob(peerId);
                        store.RecordStopVerified(peerId);
                    }
                }
                if (store.IsSessionFenced(parent.JobId))
                {
                    return NotReady(parent.JobId);
                }
                // A needs_reconciliation row can be committed before its child exits. Only
                // a terminal run with no live marked process proves this session is idle.
                // A run without a daemon-owned pid (a Herdr TUI, or a start that never
                // reported) carries no marker we can scan, so it proves nothing.
                if (runs.Any(r => r.State == "started")
                    || (parent.Status is JobStatus.Failed or JobStatus.NeedsReconciliation
                        && (runs.Count == 0
                            || (OperatingSystem.IsWindows() ? AgentProcesses.Check(store, parent.JobId).Proof != RunProof.Ended
                                : OrphanedBackendProcess.HasMarkedProcess([.. runs.Select(r => r.Correlation)],
                                    [.. runs.Where(r => r.BackendPid.HasValue).Select(r => r.BackendPid!.Value)], readProcessEnvironment))))
                    || (parent.Status == JobStatus.Completed && store.IncompleteStop(parent.JobId) is not null
                        && AgentProcesses.Check(store, parent.JobId).Proof == RunProof.Live))
                {
                    return NotReady(parent.JobId, parentUnproven: true);
                }

            }
        }
        catch (StorageException ex)
        {
            return JobResult.Fail(JobErrors.FromStorage(ex));
        }

        // A new turn keeps the parent's concrete selection unless the caller changes it.
        var inheritedModel = JobOptions.Read(parent.Options, "model");
        var inheritedEffort = JobOptions.Read(parent.Options, "effort");
        (string? model, string? effort) selection;
        try
        {
            selection = request.Model is null && request.Effort is null
                ? (inheritedModel, inheritedEffort)
                : accept.ResolveModel(parent.Backend, request.Model ?? inheritedModel, request.Effort ?? inheritedEffort);
        }
        catch (ArgumentException ex)
        {
            return JobResult.Fail(ex.Message);
        }
        var options = "behavior=complete;hold=0" + (request.Interrupt ? ";interrupt=1" : "")
            + (defer ? ";defer=1" : "") + (request.QueueFirst && defer ? ";queue_first=1" : "")
            + (request.HoldNative ? ";hold_native=1" : "") + (nativeCodex ? ";native_codex=1" : "")
            + (nativeClaude ? ";native_claude=1" : "")
            + (!request.ReplaceIfIdle ? ";replace_if_idle=0" : "");
        if (selection.model is not null)
        {
            options += ";model=" + selection.model;
        }
        if (selection.effort is not null)
        {
            options += ";effort=" + selection.effort;
        }
        // The session keeps the mode it started in; a follow-up or revive can neither raise nor lower it.
        options += JobSafety.Read(parent.Options).ToOptions();
        if (UnattendedGit.Requested(parent.Options)) { options += ";" + UnattendedGit.Option; }
        if (JobOptions.Read(parent.Options, "herdr_placement") is { } placement)
        {
            options += ";herdr_placement=" + placement;
        }
        return accept.Admit(Operation, request.IdempotencyKey, request.Instruction, options,
            parent.Backend, parent.Cwd, parent.JobId, request.WakeKey, request.WakeGeneration, worktreeBase: parent.WorktreeBase,
            worktreePath: parent.WorktreePath, worktreeBranch: parent.WorktreeBranch, worktreeCommonDir: parent.WorktreeCommonDir,
            timeoutSeconds: request.TimeoutSeconds, queueTtlSeconds: request.QueueTtlSeconds,
            interruptParent: interruptRunning, cancelRunning: cancelRunning, leadSessionId: request.LeadSessionId,
            targetAgent: parent.TargetAgent, deferParent: defer && !interruptRunning, queueFirst: request.QueueFirst);
    }

    /// <summary>Names the processes of the blocking job when the Windows proof shows that some still run.</summary>
    JobResult NotReady(string parentJobId, bool parentUnproven = false)
    {
        var refusal = JobErrors.ParentNotReadyResult(store, parentJobId, parentUnproven);
        var jobId = store.FencingPeer(parentJobId)?.JobId ?? parentJobId;
        if (store.GetJob(jobId) is { } job
            && (job.Status is JobStatus.Failed or JobStatus.NeedsReconciliation
                || job.Status == JobStatus.Completed && store.IncompleteStop(jobId) is not null)
            && AgentProcesses.Check(store, jobId) is { Proof: RunProof.Live } check)
        {
            return AgentProcesses.StillRuns(refusal, jobId, check);
        }
        return refusal;
    }
}
