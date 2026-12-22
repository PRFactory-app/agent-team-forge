namespace AgentTeamForge.Business;

/// <summary>
/// The one configured operator principal/team/agent this spike daemon serves.
/// Identity is bound by configuration, never taken from request payloads.
/// </summary>
public sealed record BoundPrincipal(string Principal, string Team, string Agent)
{
    /// <summary>The principal that owns the jobs of the PRFactory connector.</summary>
    public const string Connector = "prfactory";
}

/// <summary>All spike bounds in one place; recorded in evidence manifests.</summary>
public sealed record SpikeLimits
{
    // Room for a max-size result even if every char is JSON-escaped (6 bytes).
    public int MaxFrameBytes { get; init; } = 2 * 1024 * 1024;
    public int MaxIdempotencyKeyChars { get; init; } = 128;
    // UTF-16 code units. An ASCII instruction of this size also fits the UTF-8 byte limit of the argv launch modes.
    public const int DefaultMaxInstructionChars = 120 * 1024;
    public int MaxInstructionChars { get; init; } = DefaultMaxInstructionChars;
    public int MaxResultChars { get; init; } = 256 * 1024;
    public int MaxBackendLineBytes { get; init; } = 2 * 1024 * 1024;
    public int QueueLimit { get; init; } = 64;
    public int MaxConcurrentJobs { get; init; } = 16;
    public TimeSpan MaxFakeRuntime { get; init; } = TimeSpan.FromSeconds(60);
    // A loaded desktop can hold a write transaction for seconds; a short timeout turns that into storage faults.
    public TimeSpan BusyTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan FrameReadTimeout { get; init; } = TimeSpan.FromSeconds(5);
}
