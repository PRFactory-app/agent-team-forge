using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>The Windows proof that the processes of a job ended. Every other platform has none here.</summary>
internal static class AgentProcesses
{
    public static RunCheck Check(JobStore store, params IEnumerable<string> jobIds) =>
        OperatingSystem.IsWindows() ? WindowsRunJobs.Check(Correlations(store, jobIds)) : new(RunProof.None, []);

    public static RunCheck End(JobStore store, params IEnumerable<string> jobIds) =>
        OperatingSystem.IsWindows() ? WindowsRunJobs.End(Correlations(store, jobIds)) : new(RunProof.None, []);

    /// <summary>Whether this daemon holds a Job Object, or held one, for a run of the job.</summary>
    public static bool HasEntry(JobStore store, string jobId) =>
        OperatingSystem.IsWindows() && Correlations(store, [jobId]).Any(WindowsRunJobs.Has);

    public static bool NotEnded(this RunCheck check) => check.Proof is RunProof.Live or RunProof.Unreadable;

    /// <summary>The answer for a stop that is not complete, also shown on the job.</summary>
    public static string StopSentence(RunCheck check, Exception? error = null)
    {
        var live = check.Processes.Count > 0 ? $" These processes still run: {string.Join(", ", check.Processes)}." : "";
        var cause = error is not null ? $" An error occurred while ATF ended the processes: {error.Message.TrimEnd('.')}.{live}"
            : check.Proof == RunProof.Unreadable ? " The check of the processes failed." : live;
        return "The stop is not complete." + cause + " Stop the agent again.";
    }

    /// <summary>Keeps the reason code and the fencing job of <paramref name="refusal"/>.</summary>
    public static JobResult StillRuns(JobResult refusal, string jobId, RunCheck check) => refusal with
    {
        Detail = $"Processes of job {jobId} still run: {string.Join(", ", check.Processes)}. stop_agent({{\"job_id\":\"{jobId}\"}}), then retry.",
        Recovery = new JobRecovery("stop_agent", new(jobId)),
    };

    // A native turn runs in the tab of another job of its session, so only the runs of all of those prove its end.
    static List<string> Correlations(JobStore store, IEnumerable<string> jobIds)
    {
        var own = jobIds.SelectMany(id => IsNative(store, id) ? store.GetSessionJobs(id).Where(peer => !IsNative(store, peer)) : [id]);
        return [.. own.Distinct().SelectMany(store.GetRuns).Select(run => run.Correlation)];
    }

    static bool IsNative(JobStore store, string jobId) =>
        store.NativeAttempt(jobId) is not null || store.NativeClaudeAttempt(jobId) is not null;
}
