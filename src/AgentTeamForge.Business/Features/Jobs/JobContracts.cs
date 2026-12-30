using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>Deterministic fake-backend behaviours (spike test profile surface).</summary>
public static class FakeBehavior
{
    public const string Complete = "complete";
    public const string EofAfterAck = "eof_after_ack";
    public const string ExitAfterReceipt = "exit_after_receipt";
    public const string MismatchedCorrelation = "mismatched_correlation";
    public const string Hang = "hang";
    public const string StallBeforeRead = "stall_before_read";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string>(StringComparer.Ordinal) { Complete, EofAfterAck, ExitAfterReceipt, MismatchedCorrelation, Hang, StallBeforeRead };
}

public sealed record SubmitJobRequest(string IdempotencyKey, string Instruction, string? Behavior, bool Hold)
{
    /// <summary>Backend name from <see cref="Agents.Backends.BackendCatalog"/>; null means fake.</summary>
    public string? Backend { get; init; }
    public string? TargetAgent { get; init; }
    public string[]? ExpectedOutputs { get; init; }

    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? HerdrPlacement { get; init; }

    /// <summary>The job rebases without a person: see <see cref="UnattendedGit"/>.</summary>
    public bool UnattendedGit { get; init; }

    /// <summary>Requested launch mode (<see cref="SafetyMode"/>); null uses the profile default.</summary>
    public string? SafetyMode { get; init; }

    /// <summary>Requested mode of the sandboxed agent that submits this job over MCP, set by the daemon; it cannot be lowered here.</summary>
    public string? InheritedSafetyMode { get; init; }

    /// <summary>Absolute existing directory the agent runs in; null uses the daemon default.</summary>
    public string? Cwd { get; init; }

    public bool Worktree { get; init; }

    /// <summary>Cancel the job with reason <c>timeout</c> this long after its attempt starts.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Cancel the job with reason <c>queue_ttl</c> if it has not started this long after acceptance.</summary>
    public int? QueueTtlSeconds { get; init; }

    /// <summary>Registered wake target of the submitting bridge; bound in the accept transaction.</summary>
    public string? LeadSessionId { get; init; }
    public string? WakeKey { get; init; }
    public long? WakeGeneration { get; init; }
}

/// <summary>A new turn in the parent job's native session, on the same backend and cwd.</summary>
public sealed record FollowUpRequest(string ParentJobId, string Instruction, string IdempotencyKey)
{
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public bool Interrupt { get; init; }
    public bool Defer { get; init; }
    /// <summary>With <see cref="Defer"/>: run before the ordinary turns that already wait.</summary>
    public bool QueueFirst { get; init; }
    /// <summary>Keep the turn in ATF's queue while the session runs, instead of handing it to Codex's own queue.</summary>
    public bool HoldNative { get; init; }
    /// <summary>The text is the user's own words: never deliver it through a Claude session's message socket.</summary>
    public bool AsUserInput { get; init; }
    public bool ReplaceIfIdle { get; init; } = true;
    public int? TimeoutSeconds { get; init; }
    public int? QueueTtlSeconds { get; init; }

    public string? LeadSessionId { get; init; }
    public string? WakeKey { get; init; }
    public long? WakeGeneration { get; init; }
}

/// <summary>Stable machine-readable error codes; English messages are not contract.</summary>
public static class JobErrors
{
    public const string InvalidRequest = "invalid_request";
    public const string InstructionTooLong = "instruction_too_long";
    public const string HerdrPromptTooLarge = "herdr_prompt_exceeds_120k_utf8_bytes";
    public const string IdempotencyConflict = "idempotency_conflict";
    public const string QueueFull = "queue_full";
    public const string StorageBusy = "storage_busy";
    public const string StorageUnavailable = "storage_unavailable";
    public const string NotFound = "not_found";
    public const string DaemonUnhealthy = "daemon_unhealthy";
    public const string BackendUnavailable = "backend_unavailable";
    public const string OwnershipNotProven = "owned_agent_not_verified";
    public const string NativeReleaseUnavailable = "native_release_unavailable";
    public const string ParentNotReady = "parent_not_ready";
    public const string SessionExpired = "session_expired";
    public const string CwdNotGitRepo = "cwd_not_git_repo";
    public const string NoWorktree = "no_worktree";
    public const string SessionOwned = "session_owned";
    public const string PruneRunning = "prune_running";
    public const string SessionNotRecoverable = "session_not_recoverable";
    public const string PromptNotSent = "prompt_not_sent";

    public static string InstructionSizeDetail(int actual, int limit, string unit) => $"Instruction has {actual} {unit}; the limit is {limit}.";

    public static string FromStorage(StorageException ex) => ex.Failure == StorageFailure.Busy ? StorageBusy : StorageUnavailable;

    /// <summary>Names the job blocking a follow-up: the session's fencing peer if any, else the parent itself.
    /// <paramref name="parentUnproven"/>: the refusal is that the parent itself is not proven idle.</summary>
    public static JobResult ParentNotReadyResult(JobStore store, string parentJobId, bool parentUnproven = false)
    {
        var peer = store.FencingPeer(parentJobId);
        var jobId = peer?.JobId ?? parentJobId;
        var recovery = new JobRecovery("stop_job", new(jobId));
        var detail = peer is { } fenced
            ? $"Session fenced by {jobId} ({fenced.Status}{(fenced.ReasonCode is null ? "" : ": " + fenced.ReasonCode)}); stop_job({{\"job_id\":\"{jobId}\"}}), then retry."
            : $"Parent {parentJobId} is not idle; wait for it to finish or stop_job({{\"job_id\":\"{jobId}\"}}), then retry.";
        if (store.PendingNativeInterrupt(jobId) is not null)
        {
            detail = $"Native interrupt for {jobId} is not confirmed; the agent may still run. Poll get_job; stop_agent explicitly closes its session, or release observation explicitly. Follow-up remains fenced.";
        }
        else if (peer is { Status: JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled }
            && (store.NativeClaudeAttempt(jobId) is { State: "settled" } || store.NativeAttempt(jobId) is { State: "settled" }))
        {
            recovery = new JobRecovery("stop_agent", new(jobId));
            detail = $"Session remains fenced after native job {jobId} ended; newer input may still be running. stop_agent({{\"job_id\":\"{jobId}\"}}) explicitly closes its session, then retry. The recorded result is preserved.";
        }
        // Read the parent again: the idle checks can have settled it after the caller's read.
        var blocker = peer is { Status: JobStatus.NeedsReconciliation } ? peer.Value.JobId
            : peer is null && parentUnproven && store.GetJob(parentJobId)?.Status == JobStatus.NeedsReconciliation ? parentJobId
            : null;
        return JobResult.Fail(ParentNotReady, detail) with
        {
            FencingJobId = blocker ?? peer?.JobId,
            Recovery = recovery,
            ReasonCode = blocker is null ? null : JobReasons.ParentNeedsReconciliation,
        };
    }

    public static string StorageDetail(StorageException ex) => ex.Failure == StorageFailure.Busy ? "Database busy; retry." : "Job database unavailable.";
}

/// <summary>Why a running job is not progressing on its own; derived from its informational reason_code.</summary>
public static class JobWaiting
{
    public const string BackgroundTaskReason = "waiting_background_task";

    public static string? From(string status, string? reasonCode) =>
        status != JobStatus.Running ? null : reasonCode switch
        {
            BackgroundTaskReason => "background_task",
            "awaiting_turn_end" or "awaiting_native_receipt" => reasonCode,
            _ => null,
        };
}

/// <summary>Why a queued job waits behind other turns of its agent; "unknown" when its place could not be read.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711", Justification = "The type is the public queue member of a job.")]
public sealed record JobQueue(string State, int? Position, string? JobInFront)
{
    public static JobQueue? From(QueuePlace? place) => place switch
    {
        null => null,
        { Position: null } => new("unknown", null, null),
        _ => new("waiting", place.Position, place.JobInFront),
    };
}

/// <summary>The public view of a job. Never a raw storage record.</summary>
public sealed record JobView(string JobId, string Status, string? Result, string? ReasonCode, int Attempts)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public long Revision { get; init; }
    public string[]? ExpectedOutputs { get; init; }
    /// <summary>"background_task" while a running turn waits on its agent's background task; otherwise null.</summary>
    public string? Waiting => JobWaiting.From(Status, ReasonCode);
    /// <summary>Set for a follow-up or a single-job read while turns of the same agent are in front; never in lists.</summary>
    public JobQueue? Queue { get; init; }
    public bool? AgentLive { get; init; }
    public bool ReleaseAvailable { get; init; }
    /// <summary>Why the last stop was not complete, with the processes that still ran. Only the single-job read fills it.</summary>
    public string? StopIncomplete { get; init; }
    public JobDelivery? Delivery { get; init; }
    public StartupProgress? Startup { get; init; }
    public string? LastActivityAt { get; init; }
    public string? Backend { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? HerdrPlacement { get; init; }
    public string? HerdrSession { get; init; }
    public string? HerdrTab { get; init; }
    public string? HerdrTabLabel { get; init; }

    /// <summary>What the submitter asked for (<see cref="Jobs.SafetyMode"/>); fullAccess for jobs without the option.</summary>
    public string? RequestedSafetyMode { get; init; }

    /// <summary>What the worker enforces; differs from the requested mode only with <see cref="SafetyDowngradeReason"/>.</summary>
    public string? EffectiveSafetyMode { get; init; }

    public string? SafetyDowngradeReason { get; init; }

    /// <summary>Raw instruction of this turn; only the single-job read fills it (web console), never lists or action responses.</summary>
    public string? Instruction { get; init; }

    public string? SessionId { get; init; }

    public string? ParentJobId { get; init; }

    public string? Cwd { get; init; }

    public string? WorktreePath { get; init; }
    public string? WorktreeBranch { get; init; }
}

public sealed record JobDelivery(string State, string? RunId, string? SubmittedAt, string? AcknowledgedAt)
{
    public string? NativeSubmissionId { get; init; }
}

public sealed record JobRecovery(string Tool, JobRecoveryArguments Arguments);
public sealed record JobRecoveryArguments(string? JobId)
{
    public string? SessionId { get; init; }
    public bool? Force { get; init; }
}

public sealed record JobResult(JobView? Job, string? Outcome, string? Error)
{
    public IReadOnlyList<JobView>? Jobs { get; init; }

    public string? Detail { get; init; }
    public string? FencingJobId { get; init; }
    public string? ReasonCode { get; init; }
    public JobRecovery? Recovery { get; init; }

    public static JobResult Ok(JobView job, string outcome) => new(job, outcome, null);

    public static JobResult Fail(string error, string? detail = null) => new(null, null, error) { Detail = detail };
}
