namespace AgentTeamForge.Business.Features.Agents.Backends;

public sealed record BackendRequest(string JobId, string Correlation, string Instruction, string Options)
{
    public string? DisplayName { get; init; }
    public Action<string>? StartupProgress { get; init; }
    public string? ManagedMcpConfig { get; init; }
    /// <summary>Native session to resume for a follow-up; null starts a new session.</summary>
    public string? ResumeSessionId { get; init; }

    /// <summary>Working directory for the agent; null uses the daemon default.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>The agent's git commands get core.longpaths through the environment (Windows, PRFactory workspaces).</summary>
    public bool LongPaths { get; init; }

    /// <summary>The sandboxed launch (ADR 0013); null launches with the bypass flags of ADR 0006.</summary>
    public SandboxLaunch? Sandbox { get; init; }

    /// <summary>Receives each raw stdout/stderr read as soon as it arrives.</summary>
    public Action<string, ReadOnlyMemory<byte>>? Output { get; init; }
}

/// <summary>Evidence observed from a backend; Business alone decides what it means.</summary>
public abstract record BackendEvidence
{
    public sealed record Ack(string Correlation) : BackendEvidence;

    public sealed record Session(string Correlation, string SessionId) : BackendEvidence;

    public sealed record Result(string Correlation, string Output) : BackendEvidence;

    /// <summary>
    /// The agent ended its turn with a reported API failure. Empty <c>Details</c> means that the backend gave no message.
    /// <c>LimitText</c>, when set, is what the account observer reads in place of <c>Details</c>; it is not stored, logged or sent.
    /// </summary>
    public sealed record AgentError(string Code, string Details, bool TurnEnded = false, string? LimitText = null) : BackendEvidence;

    /// <summary>A live interactive agent is waiting for its account limit to reset; its turn is still running.</summary>
    public sealed record AccountLimit(string Details) : BackendEvidence;

    /// <summary>A live interactive agent waits on a prompt (e.g. a permission request); its turn is still running.</summary>
    public sealed record AgentBlocked(bool Blocked) : BackendEvidence;

    /// <summary>A live interactive agent ended its turn on a pending background task and waits for it; the turn is still running.</summary>
    public sealed record TurnObservation(DateTimeOffset LastActivityAt, string? Waiting) : BackendEvidence;
    public sealed record BackgroundWait(bool Waiting, bool OnMonitor = false) : BackendEvidence;

    public sealed record ProtocolError(string Code, string? Details = null) : BackendEvidence;

    /// <summary>CLI rejected its arguments before a turn began; no job effect occurred.</summary>
    public sealed record NotStarted(string Details) : BackendEvidence;

    /// <summary>The owned interactive wrapper exited before the agent acknowledged this turn.</summary>
    public sealed record LaunchFailed(string Details) : BackendEvidence;

    public sealed record EndOfOutput : BackendEvidence;

    /// <summary>Proof that the prompt was not sent. <paramref name="TabUncertain"/>: a new tab possibly remains.</summary>
    public sealed record PromptNotSent(string Code, string Details, bool TabUncertain = false) : BackendEvidence;
}

/// <summary>Thrown only when the backend provably never started or its owned launch effects were fully cleaned up.</summary>
public sealed class BackendNotStartedException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>A follow-up to an open tab was refused before its prompt was sent.</summary>
    public bool PromptNotSent { get; init; }
}

public interface IJobBackend
{
    /// <summary>
    /// Starts the backend without delivering the request. Throws
    /// <see cref="BackendNotStartedException"/> only if nothing started or owned launch effects were fully cleaned up. OS
    /// process start is not cancellable; the caller bounds how long it waits
    /// and terminates a run that returns after its deadline.
    /// </summary>
    IBackendRun Start(BackendRequest request);
}

public interface IBackendRun : IAsyncDisposable
{
    int? ProcessId { get; }

    /// <summary>
    /// Where this run's process tree hangs, under which run marker; null means <see cref="ProcessId"/> under the
    /// attempt's correlation (headless runs). Used by <see cref="RunProcessSnapshots"/> on macOS.
    /// </summary>
    ProcessSnapshotRoot? SnapshotRoot => null;

    /// <summary>Whether this run's held process handle still identifies a live child.</summary>
    bool OwnedChildAlive => false;

    /// <summary>Positive proof that this run's owned interactive session was stopped.</summary>
    bool OwnedSessionStopped => false;

    /// <summary>
    /// Delivers the request given to Start. May not observe cancellation
    /// promptly (a blocked pipe write); once called, delivery is uncertain.
    /// </summary>
    Task DeliverAsync(CancellationToken cancellationToken);

    /// <summary>True when the write of the prompt failed, although <see cref="DeliverAsync"/> returned.</summary>
    bool DeliveryFailed => false;

    /// <summary>False while a stop of this turn would leave no session to resume.</summary>
    bool Resumable => true;

    IAsyncEnumerable<BackendEvidence> ReadEvidenceAsync(CancellationToken cancellationToken);

    /// <summary>Terminates the process tree of the child this run started, via its held handle.</summary>
    void TerminateOwnedChild();

    /// <summary>Interrupts this turn. Headless runs terminate; interactive runs may keep their agent alive.</summary>
    void InterruptTurn() => TerminateOwnedChild();
}
