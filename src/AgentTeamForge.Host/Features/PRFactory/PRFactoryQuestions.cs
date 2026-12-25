using System.Collections.Concurrent;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>
/// Daemon-lived state of the acceptance questions: when each claim was last asked about, and which questions about
/// fenced claims still wait for an answer. Memory only, so a daemon restart permits one immediate question.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The semaphore never creates a wait handle.")]
public sealed class PRFactoryQuestions(TimeProvider? clock = null)
{
    // A fenced item is asked about only to observe a definitive disposition, so rarely.
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    // Interval + this budget leaves 15 seconds of the six minutes in which a server change must close the item locally.
    // A question without a complete answer by then has failed.
    public static readonly TimeSpan AnswerBudget = TimeSpan.FromSeconds(45);

    readonly TimeProvider clock = clock ?? TimeProvider.System;
    // Monotonic start of the last question. Also kept for accepted items, because the question that causes a fence starts its interval.
    readonly ConcurrentDictionary<(string Server, Guid Id), (string JobId, long AskedAt)> asked = new();
    // One question per claim; the ATF job id tells a reclaimed item from the released one.
    readonly ConcurrentDictionary<(string Server, Guid Id, string JobId), Task> waiting = new();
    readonly SemaphoreSlim claims = new(1, 1);
    Rejection? rejection;

    sealed record Rejection(PRFactoryClient Client, WorkerTokenRejectedException Error);

    /// <summary>Orders a claim check and the write that depends on it against new claims and other answers.</summary>
    public async Task<T> ExclusiveAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await claims.WaitAsync(ct);
        try { return await action(); }
        finally { claims.Release(); }
    }

    public void Asked(string server, Guid id, string jobId) => asked[(server, id)] = (jobId, clock.GetTimestamp());

    public void Forget(string server, Guid id) => asked.TryRemove((server, id), out _);

    public bool TooSoon(PRFactoryTeamRecord team) =>
        asked.TryGetValue((team.Server, team.WorkItemId), out var last) && last.JobId == team.AtfJobId && !Expired(last.AskedAt);

    bool Expired(long askedAt) => clock.GetElapsedTime(askedAt) >= Interval;

    /// <summary>Drops times without effect: expired ones, and those of claims that are gone (the release command is another process).</summary>
    public void Retire(string server, IReadOnlyList<PRFactoryTeamRecord> pending)
    {
        var open = pending.ToDictionary(team => team.WorkItemId, team => team.AtfJobId);
        foreach (var entry in asked)
        {
            if (Expired(entry.Value.AskedAt)
                || entry.Key.Server == server && (!open.TryGetValue(entry.Key.Id, out var job) || job != entry.Value.JobId))
            {
                asked.TryRemove(entry); // Only this value: a newer question stays.
            }
        }
    }

    /// <summary>Starts a question that nobody waits for, unless the claim already has one. <paramref name="ask"/> handles its own failures.</summary>
    public void Start(PRFactoryTeamRecord team, Func<Task> ask)
    {
        var key = (team.Server, team.WorkItemId, team.AtfJobId!);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (waiting.TryAdd(key, done.Task)) { _ = RunAsync(); }

        async Task RunAsync()
        {
            try { await ask(); }
            finally
            {
                waiting.TryRemove(key, out _);
                done.SetResult();
            }
        }
    }

    public CancellationTokenSource Budget() => new(AnswerBudget, clock);

    /// <summary>Completes when no started question waits for an answer.</summary>
    public Task IdleAsync() => Task.WhenAll(waiting.Values);

    /// <summary>A token rejection seen by a question; the next tick with the same client reports it to the connector loop.</summary>
    public void Rejected(PRFactoryClient client, WorkerTokenRejectedException error) => Volatile.Write(ref rejection, new(client, error));

    public void ThrowIfRejected(PRFactoryClient client)
    {
        if (Interlocked.Exchange(ref rejection, null) is { } seen && seen.Client == client) { throw seen.Error; }
    }

    /// <summary>For tests: the number of kept times.</summary>
    internal int Count => asked.Count;
}
