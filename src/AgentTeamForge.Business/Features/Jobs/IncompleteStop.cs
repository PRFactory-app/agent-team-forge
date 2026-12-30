using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>Stores a stop that could not be proven complete, with the processes that still run.</summary>
public static class IncompleteStop
{
    public const string Outcome = "stop_incomplete";

    /// <summary>Records the failed stop before it is reported; returns the names.</summary>
    public static string Record(JobStore store, JobRecord job, Exception error)
    {
        var names = error is AgentProcessSurvivedException survived ? survived.Names : Survivors(store, job);
        if (names.Length == 0) { names = "agent process not verified: " + error.Message; }
        store.MarkStopIncomplete(job.JobId, names);
        return names;
    }

    static string Survivors(JobStore store, JobRecord job)
    {
        try { return string.Join(", ", OrphanedBackendProcess.Survivors([.. store.GetRuns(job.JobId).Select(r => r.Correlation)])); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return ""; }
    }

    public static string Detail(string names) =>
        $"A process that the agent started still runs: {names}. The stop is not complete; stop the agent again.";
}
