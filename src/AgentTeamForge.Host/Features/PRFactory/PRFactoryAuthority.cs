using System.Net;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>
/// One instance per connector. All turn creation (including generic follow-up), dispatch and
/// publication must use RunAsync. The gate orders admission against durable fencing; already
/// started remote operations cannot be undone. Persist their receipts and recheck before completion.
/// </summary>
public sealed class PRFactoryAuthority(
    string server, PRFactoryAuthorityStore store, PRFactoryTeamStore teams,
    Func<string, JobResult> cancelAndClose,
    Func<string, string, bool> revokeMember, Func<string, bool> executionStopped) : IDisposable
{
    readonly SemaphoreSlim gate = new(1, 1);
    // One stop pass at a time. A slow agent stop holds this and not the gate, so it delays no answer of the server.
    readonly SemaphoreSlim stops = new(1, 1);
    readonly HashSet<Guid> confirmed = [];
    readonly Dictionary<Guid, int> inFlight = [];
    // A rejected token fences every owned claim one by one; true until each one has its durable stop intent.
    bool tokenFencePending;
    public bool IntakeBlocked { get; private set; }
    public string Server => server;

    public void Dispose()
    {
        gate.Dispose();
        stops.Dispose();
    }

    /// <summary>Dispatcher admission for a queued owned turn: only while this instance holds fresh confirmation.</summary>
    public bool MayLaunch(Guid id)
    {
        lock (confirmed) { return confirmed.Contains(id); }
    }

    public bool IsFenced(Guid id) => store.Disposition(server, id) == "reconciliation-needed";

    public async Task SuspendAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try { lock (confirmed) { confirmed.Clear(); } }
        finally { gate.Release(); }
        await RetryStopsAsync(ct);
    }

    public async Task<bool> RunAsync(Guid id, Func<Task> effect, CancellationToken ct = default)
    {
        Task pending;
        await gate.WaitAsync(ct);
        try
        {
            if (IntakeBlocked || !MayLaunch(id) || store.Read(server).SingleOrDefault(r => r.WorkItemId == id)?.Disposition != "accepted")
            {
                return false;
            }
            pending = effect();
            inFlight[id] = inFlight.GetValueOrDefault(id) + 1;
        }
        finally { gate.Release(); }
        try { await pending; }
        finally
        {
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                if (--inFlight[id] == 0) { inFlight.Remove(id); }
            }
            finally { gate.Release(); }
            // A submit may have persisted its member mapping after the initial stop scan.
            await RetryStopsAsync(CancellationToken.None);
        }
        return true;
    }

    public async Task ObserveAsync(Guid id, string disposition, string? reason = null, CancellationToken ct = default)
    {
        await RecordAsync(id, disposition, reason, ct);
        await RetryStopsAsync(ct);
    }

    /// <summary>Writes the disposition and its durable stop intent only; the caller runs the stops with <see cref="RetryStopsAsync"/>.</summary>
    public async Task RecordAsync(Guid id, string disposition, string? reason = null, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            WriteTokenFence(); // An answer must not confirm a claim that an unfinished token fence still covers.
            store.Set(server, id, disposition, reason);
            lock (confirmed)
            {
                if (disposition == "accepted" && store.Read(server).Single(r => r.WorkItemId == id).Disposition == "accepted")
                {
                    confirmed.Add(id);
                }
                else { confirmed.Remove(id); }
            }
        }
        finally { gate.Release(); }
    }

    public async Task TransportFailureAsync(Guid id, HttpStatusCode? status, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            lock (confirmed) { confirmed.Remove(id); } // Outage preserves ownership but requires fresh confirmation for mutations.
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                IntakeBlocked = true;
                lock (confirmed) { confirmed.Clear(); }
                tokenFencePending = true; // Written with the stops below, and by each later pass until it succeeds.
            }
            else if (status == HttpStatusCode.NotFound)
            {
                store.Set(server, id, "reconciliation-needed", "accepted_item_missing");
            }
        }
        finally { gate.Release(); }
        await RetryStopsAsync(ct);
    }

    // Under the gate. Blocked intake keeps the set of claims stable, and a claim that is already fenced keeps its row.
    void WriteTokenFence()
    {
        if (!tokenFencePending) { return; }
        var owned = teams.Pending(server).Select(t => t.WorkItemId)
            .Concat(store.Read(server).Where(r => r.Disposition == "accepted").Select(r => r.WorkItemId)).Distinct();
        foreach (var item in owned)
        {
            store.Set(server, item, "reconciliation-needed", "token_rejected");
        }
        tokenFencePending = false;
    }

    public async Task RetryStopsAsync(CancellationToken ct = default)
    {
        await stops.WaitAsync(ct);
        try
        {
            // Each tick comes here first, so a reconnect cannot continue a claim whose token fence was not written.
            // The stops that are already recorded do not wait for that write.
            try
            {
                await gate.WaitAsync(ct);
                try { WriteTokenFence(); }
                finally { gate.Release(); }
            }
            finally { await StopFencedAsync(ct); }
        }
        finally { stops.Release(); }
    }

    async Task StopFencedAsync(CancellationToken ct)
    {
        foreach (var row in store.Read(server).Where(r => r.Stopping))
        {
            // Read before the scan: a recorded fence admits no new effect, and a finished one has persisted its turns.
            await gate.WaitAsync(ct);
            bool complete;
            try { complete = !inFlight.ContainsKey(row.WorkItemId); }
            finally { gate.Release(); }
            // Enumerate descendants too: deferred deliveries may not yet have a member mapping.
            foreach (var job in store.OwnedTurns(server, row.WorkItemId))
            {
                try
                {
                    var closed = cancelAndClose(job);
                    complete &= closed.Error is null && executionStopped(job);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    complete = false;
                }
            }
            foreach (var member in teams.ExternalMembers(server, row.WorkItemId).Where(m => !m.Closed))
            {
                // Existing revocation invalidates tickets/mailbox access; never touches a human PID.
                if (revokeMember(member.TeamId, member.ActualName))
                {
                    teams.MarkExternalClosed(server, row.WorkItemId, member.Member);
                }
                else { complete = false; }
            }
            if (complete) { store.Stopped(server, row.WorkItemId); }
        }
    }
}
