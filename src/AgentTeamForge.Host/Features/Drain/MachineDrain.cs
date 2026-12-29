using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Transport;

namespace AgentTeamForge.Host.Features.Drain;

/// <summary>
/// The connected PRFactory server, for the handover of its tickets. <c>Adapter</c> gives a new adapter with its own client:
/// these classes are not safe for parallel use.
/// </summary>
internal sealed record DrainConnection(string Server, Func<PRFactoryWorkItems> Adapter, IDisposable? Owned = null);

/// <summary>
/// The daemon side of <c>atf drain</c>: reports the work on the machine and, at the time limit of the command, hands it over.
/// The command renews a lease with each poll. All state is in memory.
/// </summary>
internal sealed class MachineDrain(MachineWork work, PRFactoryTeamStore teams, HumanWaitStore waits,
    Func<string, JobRecord?> getJob, Func<bool> intakeOff, Func<IDisposable> pauseClaims, Action signal,
    Func<JobRecord, JobResult> stop, Func<string, bool> executionStopped, Func<DrainConnection?> connect,
    Func<string?> connectedServer, Func<Guid, bool>? confirmed, Action<string> log,
    TimeSpan? totalLimit = null, TimeProvider? clock = null) : IDisposable
{
    static readonly TimeSpan Lease = TimeSpan.FromSeconds(10);
    static readonly TimeSpan StopRetry = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan Unwind = TimeSpan.FromSeconds(5);
    const string Stopped = "not finished at the time limit; ATF stopped it";
    const string Unconfirmed = "not finished at the time limit; the stop is not confirmed";

    readonly TimeSpan totalLimit = totalLimit ?? new TimeSpan(0, 4, 20);
    readonly TimeProvider clock = clock ?? TimeProvider.System;
    readonly SemaphoreSlim connectorGate = new(1, 1);
    readonly Lock sync = new();
    readonly CancellationTokenSource shutdown = new();
    CancellationTokenSource? tick;
    volatile bool intakeTick;
    Run? current;

    sealed class Run(string id)
    {
        public string Id => id;
        public readonly Dictionary<(string Kind, string Server, string Id), (DrainWork Work, string Step)> Items = [];
        public string Phase = DrainState.Handover;
        public long LastPoll;
        public volatile bool Active;
        public volatile bool Superseded;
        public Task Task = Task.CompletedTask;
    }

    /// <summary>While true no turn starts and no connector tick runs.</summary>
    public bool Active
    {
        get { lock (sync) { return current?.Active == true; } }
    }

    /// <summary>Runs one connector tick, unless a handover owns the connector. A handover cancels the tick in progress.</summary>
    public async Task TickAsync(Func<bool, CancellationToken, Task> connectorTick, bool intake, CancellationToken ct)
    {
        if (!await connectorGate.WaitAsync(0, ct)) { return; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            lock (sync)
            {
                if (current?.Active == true) { return; }
                tick = linked;
            }
            if (intake)
            {
                // Set before the file is read: once the file exists and no tick has this mark, no claim is in progress.
                intakeTick = true;
                if (intakeOff()) { intakeTick = intake = false; }
            }
            using (JobWorktree.StopGitWith(linked.Token))
            {
                await connectorTick(intake, linked.Token);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested) { }
        finally
        {
            intakeTick = false;
            lock (sync) { tick = null; }
            connectorGate.Release();
        }
    }

    public IpcResponse Handle(IpcRequest request)
    {
        if (request.Op == IpcProtocol.DrainStatus)
        {
            return new IpcResponse(true, Outcome: "drain") { Drain = Status(request.DrainRun) };
        }
        if (!Guid.TryParse(request.DrainRun, out _)) { return new IpcResponse(false, JobErrors.InvalidRequest); }
        if (!intakeOff()) { return new IpcResponse(false, IpcProtocol.IntakeOn); }
        return new IpcResponse(true, Outcome: "drain") { Drain = Handover(request.DrainRun!) };
    }

    /// <summary>The view of the run that the caller names, else the work that is on the machine now.</summary>
    public DrainState Status(string? runId)
    {
        lock (sync)
        {
            if (runId is not null && current?.Id == runId) { return View(current); }
        }
        return new DrainState(DrainState.Waiting, null, !intakeTick, [.. Snapshot().Select(e => e.Work)]);
    }

    public DrainState Handover(string runId)
    {
        var start = Snapshot();
        lock (sync)
        {
            if (current?.Id == runId) { return View(current); }
            var previous = current;
            var run = new Run(runId) { LastPoll = clock.GetTimestamp() };
            foreach (var (server, item) in start) { run.Items[(item.Kind, server, item.Id)] = (item, "starting"); }
            if (previous is not null) { previous.Superseded = true; }
            current = run;
            run.Task = Task.Run(() => RunAsync(run, previous));
            return View(run);
        }
    }

    public async Task StopAsync()
    {
        Run? run;
        lock (sync) { run = current; }
        await shutdown.CancelAsync();
        if (run is not null) { await run.Task; }
    }

    public void Dispose()
    {
        connectorGate.Dispose();
        shutdown.Dispose();
    }

    // Call under the lock.
    DrainState View(Run run)
    {
        run.LastPoll = clock.GetTimestamp();
        var items = run.Items.Values.Select(v => v.Work).Where(w => run.Phase != DrainState.Done || w.Reason is not null);
        return new DrainState(run.Phase, run.Id, !intakeTick, [.. items]);
    }

    bool Abandoned(Run run)
    {
        lock (sync) { return run.Superseded || clock.GetElapsedTime(run.LastPoll) > Lease; }
    }

    async Task RunAsync(Run run, Run? previous)
    {
        using var total = new CancellationTokenSource(totalLimit, clock);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(total.Token, shutdown.Token);
        var gateHeld = false;
        DrainConnection? connection = null;
        try
        {
            if (previous is not null) { await previous.Task.WaitAsync(limit.Token); }
            using (pauseClaims())
            {
                run.Active = true;
            }
            lock (sync) { tick?.Cancel(); }
            await connectorGate.WaitAsync(limit.Token);
            gateHeld = true;
            // A claim that the cancelled tick committed is part of the work too.
            var found = Snapshot();
            KeyValuePair<(string Kind, string Server, string Id), (DrainWork Work, string Step)>[] items;
            lock (sync)
            {
                foreach (var (server, item) in found) { run.Items.TryAdd((item.Kind, server, item.Id), (item, "starting")); }
                items = [.. run.Items];
            }
            try { connection = items.Any(i => i.Key.Kind == DrainWork.Ticket) ? connect() : null; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The tickets are reported as not connected; the local jobs must still stop.
                log($"drain could not connect to PRFactory: {ex.Message}");
            }
            var all = Task.WhenAll(items.Select(i => Task.Run(() => i.Key.Kind == DrainWork.Ticket
                ? TicketAsync(run, i.Key, connection, limit.Token)
                : LocalJobAsync(run, i.Key, limit.Token))));
            try { await all.WaitAsync(limit.Token); }
            catch (OperationCanceledException) when (limit.IsCancellationRequested)
            {
                // The cancellation also kills the git commands that still run; give the tasks a moment to end.
                try { await all.WaitAsync(Unwind); }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
                Unfinished(run, step => $"the handover did not finish in the total limit ({step})");
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            Unfinished(run, step => $"the handover did not finish in the total limit ({step})");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"drain failed: {ex}");
            Unfinished(run, _ => $"the handover failed: {ex.Message}");
        }
        lock (sync) { run.Phase = DrainState.Done; }
        // The launch gate stays closed while the command still asks: it stops the daemon next.
        while (!shutdown.IsCancellationRequested && !Abandoned(run))
        {
            await Task.Delay(100);
        }
        run.Active = false;
        if (gateHeld) { connectorGate.Release(); }
        connection?.Owned?.Dispose();
        signal();
    }

    void Unfinished(Run run, Func<string, string> reason)
    {
        lock (sync)
        {
            foreach (var (key, (item, step)) in run.Items.ToArray())
            {
                if (item.Reason is not null && key.Kind == DrainWork.Ticket) { continue; }
                if (item.Reason == Stopped) { continue; }
                Set(run, key, item.Reason ?? reason(step));
            }
        }
    }

    // Call under the lock.
    void Set(Run run, (string Kind, string Server, string Id) key, string reason)
    {
        var (item, step) = run.Items[key];
        if (item.Reason != reason) { log($"drain: {item.Kind} {item.Id} {reason}"); }
        run.Items[key] = (item with { Reason = reason }, step);
    }

    async Task TicketAsync(Run run, (string Kind, string Server, string Id) key, DrainConnection? connection, CancellationToken ct)
    {
        using var git = JobWorktree.StopGitWith(ct);
        try
        {
            if (connection is null || connection.Server != key.Server)
            {
                lock (sync) { Set(run, key, $"ATF is not connected to {key.Server}, so it cannot hand the ticket over"); }
                return;
            }
            var id = Guid.Parse(key.Id);
            var reason = await connection.Adapter().DrainAsync(id, new DrainTicketRun(
                () => work.TicketJobs(key.Server, id), stop, executionStopped, step =>
                {
                    if (Abandoned(run)) { throw new DrainRunEndedException(); }
                    lock (sync) { run.Items[key] = (run.Items[key].Work, step); }
                }), ct);
            lock (sync)
            {
                if (reason is null) { run.Items.Remove(key); }
                // A total limit that ended this task has already written its reason.
                else if (!ct.IsCancellationRequested) { Set(run, key, reason); }
            }
        }
        catch (DrainRunEndedException) { } // No caller waits for a result; the next tick continues the work.
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            log($"drain failed for ticket {key.Id}: {ex}");
            lock (sync) { Set(run, key, $"the handover failed: {ex.Message}"); }
        }
    }

    async Task LocalJobAsync(Run run, (string Kind, string Server, string Id) key, CancellationToken ct)
    {
        if (getJob(key.Id) is not { Status: JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation } job)
        {
            lock (sync) { run.Items.Remove(key); }
            return;
        }
        lock (sync) { Set(run, key, Unconfirmed); }
        while (true)
        {
            string? error;
            try
            {
                var result = await Task.Run(() => stop(job), CancellationToken.None).WaitAsync(ct);
                error = result.Error ?? (executionStopped(job.JobId) ? null : "the run has not ended");
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException)) { error = ex.Message; }
            lock (sync) { Set(run, key, error is null ? Stopped : $"{Unconfirmed}: {error}"); }
            if (error is null) { return; }
            await Task.Delay(StopRetry, ct);
        }
    }

    IReadOnlyList<(string Server, DrainWork Work)> Snapshot() =>
        Snapshot(work, teams, waits, getJob, connectedServer(), confirmed);

    /// <summary>The stored work of this machine with the state of each item.</summary>
    public static IReadOnlyList<(string Server, DrainWork Work)> Snapshot(MachineWork work, PRFactoryTeamStore teams,
        HumanWaitStore waits, Func<string, JobRecord?> getJob, string? connected, Func<Guid, bool>? confirmed)
    {
        var items = new List<(string, DrainWork)>();
        foreach (var ticket in work.Tickets())
        {
            var name = JsonSerializer.Deserialize(ticket.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)?.TicketKey;
            var (state, holds) = TicketState(ticket, teams, waits, getJob, connected, confirmed);
            items.Add((ticket.Server, new(DrainWork.Ticket, ticket.WorkItemId.ToString("D"),
                string.IsNullOrWhiteSpace(name) ? null : name, state, holds)));
        }
        foreach (var job in work.LocalJobs())
        {
            var uncertain = job.Status == JobStatus.NeedsReconciliation;
            var state = uncertain ? $"needs reconciliation ({job.ReasonCode})" : "is " + job.Status;
            items.Add(("", new(DrainWork.LocalJob, job.JobId, job.TargetAgent, state, !uncertain)));
        }
        return items;
    }

    static (string State, bool Holds) TicketState(MachineTicket ticket, PRFactoryTeamStore teams, HumanWaitStore waits,
        Func<string, JobRecord?> getJob, string? connected, Func<Guid, bool>? confirmed)
    {
        var (server, id) = (ticket.Server, ticket.WorkItemId);
        if (ticket.AcceptanceState == "reconciliation_needed") { return ("needs reconciliation", false); }
        if (server != connected) { return ($"ATF is not connected to {server}", false); }
        var members = teams.ManagedMembers(server, id).GroupBy(m => m.Member)
            .Select(g => (Member: g.Key, Job: getJob(g.Last().JobId)!)).Where(m => m.Job is not null).ToList();
        if (members.Any(m => m.Job.SessionId is null && teams.StoppedByDrain(m.Job.JobId)
            && (m.Job.Status == JobStatus.Cancelled
                || m.Job is { Status: JobStatus.Failed, ReasonCode: PRFactoryWorkItems.DaemonRestartAgentGone })))
        {
            return ("the stopped turn has no saved session", false);
        }
        if (waits.ForTeam(server, id).Any(w => w.Status is not ("applied" or "failed" or "cancelled")))
        {
            return ("waits for an answer from a person", true);
        }
        if (members.FirstOrDefault(m => m.Job.Status == JobStatus.NeedsReconciliation) is { Job: not null } stuck)
        {
            return ($"{stuck.Member} needs reconciliation ({stuck.Job.ReasonCode})", true);
        }
        foreach (var status in (string[])[JobStatus.Running, JobStatus.Queued])
        {
            if (members.FirstOrDefault(m => m.Job.Status == status) is { Job: not null } busy)
            {
                return ($"{busy.Member} is {status}", true);
            }
        }
        if (members.Any(m => PRFactoryWorkItems.RemembersWaitingReport(m.Job.JobId))) { return ("uncommitted work holds the step", true); }
        if (confirmed?.Invoke(id) == false) { return ("PRFactory does not answer; ATF tries again", true); }
        return (members.Count == 0 ? "the ticket has not started" : "the step is not complete", true);
    }
}
