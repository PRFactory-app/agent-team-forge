namespace AgentTeamForge.DAL.Features.Jobs;

public static class JobStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string NeedsReconciliation = "needs_reconciliation";
}

/// <summary>Reason codes that both the SQL and the Business layer name.</summary>
public static class JobReasons
{
    /// <summary>The model provider refused the turn; another backend is needed, a retry is not useful.</summary>
    public const string ProviderPolicyBlock = "provider_policy_block";

    /// <summary>A queued follow-up waits behind a job that needs reconciliation.</summary>
    public const string ParentNeedsReconciliation = "parent_needs_reconciliation";

    /// <summary>A stop left a process of the agent running, or could not prove that none is left.</summary>
    public const string StopIncomplete = "stop_incomplete";
}

public sealed record NewJob(
    string Principal,
    string Team,
    string TargetAgent,
    string Operation,
    string IdempotencyKey,
    string Fingerprint,
    string Instruction,
    string Options)
{
    public string Backend { get; init; } = "fake";

    public string? Cwd { get; init; }

    public string? ParentJobId { get; init; }
    public bool InterruptParent { get; init; }
    public bool DeferParent { get; init; }
    /// <summary>With <see cref="DeferParent"/>: the turn goes before the ordinary turns that already wait.</summary>
    public bool QueueFirst { get; init; }

    public string? WorktreePath { get; init; }
    public string? WorktreeBranch { get; init; }
    public string? WorktreeBase { get; init; }

    /// <summary>The absolute git common dir of the job's repository; null on rows accepted before v36.</summary>
    public string? WorktreeCommonDir { get; init; }
    public bool CreateWorktree { get; init; }

    /// <summary>Running time allowed once an attempt starts; null means no job timeout.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Queued time allowed from the acceptance commit; null means no queue TTL.</summary>
    public int? QueueTtlSeconds { get; init; }

    public string? LeadSessionId { get; init; }

    public string? WakeTargetKey { get; init; }

    public long? WakeGeneration { get; init; }
}

public sealed record JobRecord(
    string JobId,
    string Principal,
    string Team,
    string TargetAgent,
    string IdempotencyKey,
    string Instruction,
    string Options,
    string Status,
    string? ReasonCode,
    string? ResultText,
    int Attempts,
    string Backend,
    string? Cwd,
    string? ParentJobId,
    string? SessionId)
{
    public string? WorktreePath { get; init; }
    public string? WorktreeBranch { get; init; }
    public string? WorktreeBase { get; init; }
    public string? WorktreeCommonDir { get; init; }
    public int? TimeoutSeconds { get; init; }

    /// <summary>Latest event sequence when read; a wake acknowledgement must match it to prove the observed state is current.</summary>
    public long Revision { get; init; }
}

/// <summary>The turns in front of a queued job. Null values: the place could not be read.</summary>
public sealed record QueuePlace(int? Position, string? JobInFront)
{
    public static readonly QueuePlace Unknown = new(null, null);
}

public sealed record Accepted(JobRecord Job, string? InterruptedJobId = null, QueuePlace? Queue = null);
public sealed record Existing(JobRecord Job, QueuePlace? Queue = null);
public sealed record Conflict;
public sealed record QueueFull;
public sealed record ParentNotReady;
public sealed record ParentNotFound;

public readonly union AcceptOutcome(Accepted, Existing, Conflict, QueueFull, ParentNotReady, ParentNotFound);

/// <summary>A committed attempt-start: generation and correlation exist before any backend effect.</summary>
public sealed record AttemptClaim(JobRecord Job, string RunId, long Generation, string Correlation);

public sealed record RunRef(string JobId, string RunId, long Generation, string Correlation);

public sealed record NativeCodexAttempt(string JobId, string ThreadId, string CodexHome, string Correlation, string? SubmissionId, string State = "sent")
{
    public bool Unresolved => State is "sent" or "received";
}

public sealed record NativeClaudeAttempt(string JobId, string ChildJobId, string SessionId, string ClaudeHome,
    string Correlation, string State);

public sealed record CancelOutcome(JobRecord? Job, bool WasRunning, bool Changed, bool PeerActive = false);

public sealed record EventRecord(long Seq, string JobId, string? RunId, string Kind);

public sealed record NativeInterruptIntent(string RunId, string Correlation, bool Interrupt, DateTimeOffset RequestedAt, string Phase);

public sealed record RunRecord(string RunId, long Generation, string Correlation, string State, bool Acked, int? BackendPid, string? ReasonCode)
{
    public string? FinishedAt { get; init; }
    public string? StartedAt { get; init; }
    public string? ReadyAt { get; init; }
    public string? SubmittedAt { get; init; }
    public string? AcknowledgedAt { get; init; }
}

/// <summary>Read-only inspection row: committed state only, no instruction or result payload.</summary>
public sealed record JobSummaryRecord(string JobId, string Status, string? ReasonCode, int Attempts, string AcceptedAt, string UpdatedAt)
{
    public bool Unread { get; init; }
    public bool Archived { get; init; }
    public long Revision { get; init; }
    public string? Options { get; init; }
    public string? Backend { get; init; }
    public string? Cwd { get; init; }
    public string? SessionId { get; init; }
    public string? ParentJobId { get; init; }
    public string? WorktreePath { get; init; }
    public string? WorktreeBranch { get; init; }
    public string? LeadSessionId { get; init; }
    public string? LeadName { get; init; }
    public string? LeadWorkspace { get; init; }
    public string? TargetAgent { get; init; }
    public bool Connector { get; init; }
    public string? WorkItemId { get; init; }
}
