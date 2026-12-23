using AgentTeamForge.Business.Features.Agents.Backends;

namespace AgentTeamForge.Business.Features.Agents.Terminals;

/// <summary>
/// Bounds an interactive turn that ended on a background task. A task that never reports back (or a
/// missed notification) must not hold the turn and its queued follow-ups for the 24h cap.
/// </summary>
internal sealed class InteractiveBackgroundWait(TimeSpan limit)
{
    internal const string ExpiredReason = "background_wait_expired";

    DateTimeOffset? _quietSince;
    DateTimeOffset? _activity;

    /// <summary>How long an idle agent may wait on its background task (ATF_BACKGROUND_WAIT_MINUTES, default 45).</summary>
    internal static TimeSpan DefaultLimit =>
        int.TryParse(Environment.GetEnvironmentVariable("ATF_BACKGROUND_WAIT_MINUTES"), out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes) : TimeSpan.FromMinutes(45);

    /// <summary>
    /// True when the agent waited on a background task without transcript activity, and with an idle
    /// terminal, for longer than the limit. Any activity, a busy terminal or a task whose process still
    /// runs restarts the clock.
    /// </summary>
    public bool Expired(bool waiting, bool idle, DateTimeOffset? activity, DateTimeOffset now, IReadOnlyCollection<string> tasks)
    {
        if (!waiting || !idle || activity != _activity || _quietSince is null)
        {
            _activity = activity;
            _quietSince = waiting && idle ? now : null;
            return false;
        }
        if (now - _quietSince < limit) { return false; }
        if (!TaskRuns(tasks)) { return true; }
        _quietSince = now;
        return false;
    }

    /// <summary>
    /// Claude sends the output of background command <c>ID</c> to <c>.../tasks/ID.output</c>, so a process with that file as its
    /// standard output is the live task. Linux only; elsewhere, and for a background agent, there is no such proof.
    /// </summary>
    static bool TaskRuns(IReadOnlyCollection<string> tasks)
    {
        if (!OperatingSystem.IsLinux() || tasks.Count == 0) { return false; }
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out _)) { continue; }
            try
            {
                if (new FileInfo($"{directory}/fd/1").LinkTarget is { } output
                    && tasks.Any(id => output.EndsWith($"/tasks/{id}.output", StringComparison.Ordinal))) { return true; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // Exited, or not ours.
        }
        return false;
    }

    // The agent ended its turn, so the failure carries turn_ended and a queued follow-up can run.
    public BackendEvidence.AgentError Error() => new(ExpiredReason,
        $"The agent ended its turn on a background task and was idle for {limit.TotalMinutes:0} min without a task notification.",
        TurnEnded: true);
}
