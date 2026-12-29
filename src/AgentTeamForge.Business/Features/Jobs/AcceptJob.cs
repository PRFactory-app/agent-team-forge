using System.Security.Cryptography;
using System.Text;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>
/// Validates a submission, derives its semantic fingerprint, and durably
/// accepts it (or resolves the same key) before any acknowledgment. Nothing is
/// read or written once the admission gate is closed.
/// </summary>
public sealed class AcceptJob(JobStore store, BoundPrincipal principal, SpikeLimits limits, bool testProfile, AdmissionGate admission,
    IReadOnlyCollection<string>? backends = null, Func<string, IReadOnlyCollection<string>>? discoverModels = null, TierMap? tierMap = null,
    HerdrPlacement? herdrPlacement = null, Func<string, string?>? checkHerdrSession = null, string? launchMode = null,
    string? defaultSafetyMode = null, SandboxProbe? sandboxProbe = null, string? stateRoot = null)
{
    public const string Operation = "job_submit";

    const int MaxCwdChars = 4_096;

    readonly SandboxProbe _sandboxProbe = sandboxProbe ?? SandboxCapability.Default;

    readonly IReadOnlyCollection<string> _backends = backends ?? [BackendCatalog.Fake];

    /// <summary>Whether a submission with this key was accepted before, also when the caller never got the answer.</summary>
    public bool HasAccepted(SubmitJobRequest request) => store.HasAcceptedKey(principal.Principal, principal.Team, Operation,
        request.LeadSessionId is null ? request.IdempotencyKey : request.LeadSessionId + ":" + request.IdempotencyKey);

    public JobResult Execute(SubmitJobRequest request)
    {
        var behavior = request.Behavior ?? FakeBehavior.Complete;
        var backend = request.Backend ?? BackendCatalog.Fake;
        if (request.Instruction is { } instruction && InstructionError(instruction, backend) is { } instructionError)
        {
            return instructionError;
        }
        var invalid = KeyOrInstructionError(request.IdempotencyKey, request.Instruction)
            ?? (!FakeBehavior.All.Contains(behavior) || ((request.Hold || behavior != FakeBehavior.Complete) && !testProfile)
                ? "Invalid behavior: fake behaviors and hold are test-profile controls." : null)
            ?? LimitsError(request.TimeoutSeconds, request.QueueTtlSeconds)
            ?? (request.ExpectedOutputs is { } outputs && (outputs.Length > 100 || outputs.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 4096))
                ? "Invalid expected_outputs: at most 100 non-blank paths of at most 4096 characters." : null)
            ?? OptionError("model", request.Model) ?? OptionError("effort", request.Effort)
            ?? (request.SafetyMode is not null && !SafetyMode.Valid(request.SafetyMode) ? "Invalid safety_mode: expected sandboxed or fullAccess." : null)
            ?? (request.TargetAgent is not null && !ValidAgentName(request.TargetAgent)
                ? "Invalid name: 1 to 64 letters, digits, '-' or '_', starting with a letter or digit." : null);
        string? cwd = null;
        if (invalid is null && !TryNormalizeCwd(request.Cwd, out cwd))
        {
            invalid = "Invalid cwd: must be an existing absolute directory of at most 4096 characters.";
        }
        if (invalid is not null)
        {
            return JobResult.Fail(JobErrors.InvalidRequest, invalid);
        }

        if (!_backends.Contains(backend))
        {
            return JobResult.Fail(JobErrors.BackendUnavailable);
        }
        if (backend is BackendCatalog.Cursor or BackendCatalog.Droid && launchMode is not null and not "headless")
        {
            return JobResult.Fail($"{backend} is headless-only in ATF; choose --mode headless to run it");
        }

        var baseCommit = request.Worktree && cwd is not null ? JobWorktree.Head(cwd) : null;
        // The repository the worktree will belong to: a follow-up proves identity with it after the cwd is gone.
        var commonDir = baseCommit is not null ? JobWorktree.CommonDir(cwd!) : null;
        if (request.Worktree && (baseCommit is null || commonDir is null))
        {
            return JobResult.Fail(JobErrors.CwdNotGitRepo);
        }

        (string? model, string? effort) selection;
        try
        {
            selection = ResolveModel(backend, request.Model, request.Effort);
        }
        catch (ArgumentException ex)
        {
            return JobResult.Fail(ex.Message);
        }

        var options = $"behavior={behavior};hold={(request.Hold ? 1 : 0)};worktree={(request.Worktree ? 1 : 0)}";
        // A child started by a sandboxed agent inherits sandboxed and cannot lower it (ADR 0013, accepted containment limit).
        var requestedMode = request.InheritedSafetyMode == SafetyMode.Sandboxed ? SafetyMode.Sandboxed
            : request.SafetyMode ?? defaultSafetyMode ?? SafetyMode.FullAccess;
        options += JobSafety.Decide(requestedMode, backend, cwd, launchMode, Probe(request)).ToOptions();
        if (request.UnattendedGit) { options += ";" + UnattendedGit.Option; }
        if (request.ExpectedOutputs is { Length: > 0 } paths)
        {
            options += ";expected_outputs=" + string.Join(",", paths.Select(p => Convert.ToBase64String(Encoding.UTF8.GetBytes(p))));
        }

        if (selection.model is not null)
        {
            options += $";model={selection.model}";
        }

        if (selection.effort is not null)
        {
            options += $";effort={selection.effort}";
        }

        if (backend is BackendCatalog.Claude or BackendCatalog.Codex or BackendCatalog.Pi && herdrPlacement is not null)
        {
            if (request.HerdrPlacement == "own-session") { return JobResult.Fail("herdr_placement own-session was removed; omit it to use the shared default session"); }
            string placement;
            try { placement = herdrPlacement.Resolve(request.HerdrPlacement); }
            catch (ArgumentException e) { return JobResult.Fail(e.Message); }
            if (placement.StartsWith("herdr-session:", StringComparison.Ordinal) && checkHerdrSession?.Invoke(placement[14..]) is { } problem)
            {
                return JobResult.Fail(problem);
            }
            options += ";herdr_placement=" + placement;
        }
        else if (request.HerdrPlacement is not null) { return JobResult.Fail("Herdr placement requires Herdr launch mode"); }

        return Admit(Operation, request.IdempotencyKey, request.Instruction, options, backend,
            cwd, null, request.WakeKey, request.WakeGeneration, request.Worktree, baseCommit, worktreeCommonDir: commonDir,
            timeoutSeconds: request.TimeoutSeconds, queueTtlSeconds: request.QueueTtlSeconds, leadSessionId: request.LeadSessionId,
            targetAgent: request.TargetAgent, defaultAgent: backend + "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.IdempotencyKey)))[..8]);
    }

    /// <summary>
    /// Why a Sandboxed job on this backend would run with full access here, or null when the sandbox is enforced. The PRFactory connector
    /// reports it on acceptance, before any job exists; the job itself is decided by the same probe.
    /// </summary>
    public string? SandboxDowngrade(string backend, string? cwd) => _sandboxProbe(backend, cwd, launchMode);

    /// <summary>The capability probe plus the state-dir overlap rule: a writable root that contains or reaches into ATF's own state is not enforceable.</summary>
    SandboxProbe Probe(SubmitJobRequest request) => (backend, cwd, mode) =>
        _sandboxProbe(backend, cwd, mode) ?? (!request.Worktree && cwd is not null && SandboxLaunch.OverlapsState(stateRoot, cwd) ? SafetyDowngrade.Unavailable : null);

    /// <summary>Optional job timeout and queue TTL: whole seconds, at most one day. Named as the MCP tools name them.</summary>
    internal static string? LimitsError(int? timeoutSeconds, int? queueTtlSeconds) =>
        timeoutSeconds is not (null or (>= 1 and <= MaxLimitSeconds)) ? "Invalid timeout_s: must be an integer from 1 to 86400."
        : queueTtlSeconds is not (null or (>= 1 and <= MaxLimitSeconds)) ? "Invalid queue_ttl_s: must be an integer from 1 to 86400."
        : null;

    const int MaxLimitSeconds = 86_400;

    internal static string? OptionError(string field, string? value) => ValidOption(value) ? null
        : $"Invalid {field}: 1 to 128 characters, not starting with '-', without control or shell metacharacters.";

    // These values become CLI arguments (and on Windows may pass through a command shim).
    public static bool ValidOption(string? value) => value is null ||
        (value.Length is > 0 and <= 128 && value[0] != '-' && !value.Any(c => char.IsControl(c) || c is ';' or '=' or '"' or '\'' or '`' or '$' or '&' or '|' or '<' or '>'));

    public static bool ValidAgentName(string name) => name.Length is > 0 and <= 64 && char.IsAsciiLetterOrDigit(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal (string? model, string? effort) ResolveModel(string backend, string? model, string? effort) =>
        ModelSelection.Resolve(backend, model, effort, discoverModels, tierMap);

    internal string? KeyOrInstructionError(string? key, string? instruction) =>
        string.IsNullOrWhiteSpace(key) || key.Length > limits.MaxIdempotencyKeyChars
            ? $"Invalid idempotency_key: must be 1 to {limits.MaxIdempotencyKeyChars} characters and not blank."
        : string.IsNullOrEmpty(instruction) ? "Invalid instruction: must not be empty."
        : null;

    const int MaxArgumentPromptBytes = 120 * 1024;

    /// <summary>The size rejection for this instruction, or null; a null backend checks only the character limit.</summary>
    internal JobResult? InstructionError(string instruction, string? backend)
    {
        if (instruction.Length > limits.MaxInstructionChars)
        {
            return JobResult.Fail(JobErrors.InstructionTooLong,
                JobErrors.InstructionSizeDetail(instruction.Length, limits.MaxInstructionChars, "UTF-16 code units"));
        }
        // Herdr and the macOS tabs pass the prompt as one CLI argument. Linux limits one argument to 128 KiB;
        // macOS limits only the total of arguments and environment, but gets the same conservative limit.
        // Leave room for the correlation marker appended by the interactive backend.
        // Headless backends read stdin, and Windows tabs hand an over-long prompt over as a private file.
        if (backend is BackendCatalog.Claude or BackendCatalog.Codex or BackendCatalog.Pi
            && (herdrPlacement is not null || launchMode == "terminal")
            && Encoding.UTF8.GetByteCount(instruction) is > MaxArgumentPromptBytes and var bytes)
        {
            return JobResult.Fail(herdrPlacement is not null ? JobErrors.HerdrPromptTooLarge : JobErrors.InstructionTooLong,
                JobErrors.InstructionSizeDetail(bytes, MaxArgumentPromptBytes, "UTF-8 bytes"));
        }
        return null;
    }

    /// <summary>Durable acceptance shared by submit and follow-up; one admission-gated transaction.</summary>
    internal JobResult Admit(string operation, string key, string instruction, string options, string backend, string? cwd, string? parentJobId,
        string? wakeKey = null, long? wakeGeneration = null, bool createWorktree = false, string? worktreeBase = null,
        string? worktreePath = null, string? worktreeBranch = null, int? timeoutSeconds = null, int? queueTtlSeconds = null,
        bool interruptParent = false, Action<string>? cancelRunning = null, string? leadSessionId = null, string? targetAgent = null, string? defaultAgent = null, bool deferParent = false, bool queueFirst = false,
        string? worktreeCommonDir = null)
    {
        if (!admission.TryEnter())
        {
            return JobResult.Fail(JobErrors.DaemonUnhealthy);
        }

        try
        {
            // Unnamed jobs keep the principal in the fingerprint so retries of jobs accepted before derived names still match.
            var agent = targetAgent ?? defaultAgent ?? principal.Agent;
            string[] fields = [targetAgent ?? principal.Agent, instruction, options, backend, cwd ?? string.Empty, parentJobId ?? string.Empty];
            if (timeoutSeconds is not null || queueTtlSeconds is not null)
            {
                // Only when set, so fingerprints of jobs accepted before these limits existed are unchanged.
                fields = [.. fields, $"timeout={timeoutSeconds};queue_ttl={queueTtlSeconds}"];
            }

            var job = new NewJob(principal.Principal, principal.Team, agent, operation, leadSessionId is null ? key : leadSessionId + ":" + key, Fingerprint(fields), instruction, options)
            {
                TimeoutSeconds = timeoutSeconds,
                QueueTtlSeconds = queueTtlSeconds,
                Backend = backend,
                Cwd = cwd,
                ParentJobId = parentJobId,
                InterruptParent = interruptParent,
                DeferParent = deferParent,
                QueueFirst = queueFirst && deferParent,
                CreateWorktree = createWorktree,
                WorktreeBase = worktreeBase,
                WorktreeCommonDir = worktreeCommonDir,
                WorktreePath = worktreePath,
                WorktreeBranch = worktreeBranch,
                LeadSessionId = leadSessionId,
                WakeTargetKey = wakeKey,
                WakeGeneration = wakeGeneration,
            };

            AcceptOutcome outcome;
            try
            {
                outcome = store.AcceptOrGet(job, limits.QueueLimit);
            }
            catch (StorageException ex)
            {
                return JobResult.Fail(JobErrors.FromStorage(ex));
            }

            if (outcome is Accepted { InterruptedJobId: { } interrupted })
            {
                // The cancellation and child intent are already durable. The
                // daemon holds the claim gate until this owned run is stopped.
                cancelRunning?.Invoke(interrupted);
            }

            return outcome switch
            {
                Accepted accepted => JobResult.Ok(GetJob.ToView(accepted.Job) with { Queue = JobQueue.From(accepted.Queue) }, "accepted"),
                Existing existing => JobResult.Ok(GetJob.ToView(existing.Job) with { Queue = JobQueue.From(existing.Queue) }, "existing"),
                Conflict => JobResult.Fail(JobErrors.IdempotencyConflict),
                ParentNotReady => parentJobId is null ? JobResult.Fail(JobErrors.ParentNotReady) : JobErrors.ParentNotReadyResult(store, parentJobId),
                ParentNotFound => JobResult.Fail(JobErrors.NotFound),
                QueueFull => JobResult.Fail(JobErrors.QueueFull),
            };
        }
        finally
        {
            admission.Exit();
        }
    }

    static bool TryNormalizeCwd(string? cwd, out string? normalized)
    {
        normalized = null;
        if (cwd is null)
        {
            return true;
        }

        if (cwd.Length > MaxCwdChars || !Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd))
        {
            return false;
        }

        normalized = Path.GetFullPath(cwd);
        return true;
    }

    /// <summary>
    /// Stable hash of validated semantic fields only (target, instruction,
    /// execution options, backend, cwd, parent), length-prefixed so field
    /// boundaries cannot collide. Transport request IDs and JSON property order never participate.
    /// </summary>
    internal static string Fingerprint(params string[] fields)
    {
        var canonical = new StringBuilder("v1");
        foreach (var field in fields)
        {
            canonical.Append('|').Append(field.Length).Append(':').Append(field);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }
}
