using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Features.Wake;
using AgentTeamForge.DAL.Sqlite;

namespace AgentTeamForge.Business.Features.Wake;

public interface IWakePoster
{
    Task<bool> PostAsync(WakeRegistration target, string notice, CancellationToken cancellationToken);

    /// <summary>A <see cref="WakePost"/> value: ok, or why the post was rejected.</summary>
    async Task<string> PostWithReasonAsync(WakeRegistration target, string notice, CancellationToken cancellationToken) =>
        await PostAsync(target, notice, cancellationToken) ? WakePost.Ok : WakePost.Rejected;
}

public static class WakePost
{
    public const string Ok = "ok";
    /// <summary>No bridge relay polled recently. Transient: this does not establish that the lead is dead.</summary>
    public const string NoRelay = "no_relay";
    public const string Timeout = "timeout";
    public const string RelayFailed = "relay_failed";
    public const string Rejected = "rejected";
}

public sealed class WakeBackoff
{
    public TimeSpan Delay { get; private set; }
    public DateTimeOffset Until { get; private set; }
    public void Failed(DateTimeOffset now)
    {
        Delay = TimeSpan.FromSeconds(Math.Min(300, Delay == TimeSpan.Zero ? 2 : Delay.TotalSeconds * 2));
        Until = now + Delay;
    }
    public void Reset() { Delay = TimeSpan.Zero; Until = default; }
}

/// <summary>Polls committed terminal rows, unacknowledged interactive parks and blocked follow-ups.</summary>
public sealed class WakeCoordinator(WakeStore store, IWakePoster poster, Action<string> log,
    Func<DateTimeOffset>? clock = null, TimeSpan? coalesce = null, TimeSpan? renotify = null,
    Func<WakeRegistration, bool>? claudeGone = null,
    Func<string, string, string, bool>? pendingNativeInterrupt = null, TimeSpan? blocked = null)
{
    sealed class State(long generation)
    {
        public long Generation = generation;
        public DateTimeOffset? FirstNew;
        public WakeBackoff Backoff = new();
        public int Renotifies;
        public bool Held;
        public long LatestSeq;
    }
    static readonly TimeSpan MaxRenotify = TimeSpan.FromMinutes(60);
    readonly Dictionary<string, State> states = [];
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    readonly TimeSpan coalesceWindow = coalesce ?? TimeSpan.FromSeconds(2);
    readonly TimeSpan renotifyWindow = renotify ?? TimeSpan.FromMinutes(5);
    // A job can need reconciliation for a short time, for example until ATF attaches again after a restart.
    readonly TimeSpan blockedWindow = blocked ?? TimeSpan.FromSeconds(15);
    readonly Func<WakeRegistration, bool> gone = claudeGone ?? (target => ClaudeTargetGone(target));
    readonly Dictionary<string, string> rejections = [];
    DateTimeOffset nextPrune;

    /// <summary>Unix (Linux/macOS): the channel socket file is missing and the owning pid, if recorded, has exited.
    /// Windows: the owning pid has exited; the named pipe dies with it and posts require that exact server pid.
    /// Any doubt (access denied, unknown platform, Windows without a pid) counts as alive.</summary>
    public static bool ClaudeTargetGone(WakeRegistration target, string? platform = null)
    {
        var transport = ClaudeChannel.Transport(platform ?? ClaudeChannel.Platform);
        if (transport is null || transport == "unix" && File.Exists(target.Address)) { return false; }
        if (!int.TryParse(target.Home, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid) || pid <= 0)
        {
            return transport == "unix";
        }
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await TickAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"wake scan failed: {StorageException.Describe(ex)}");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    static string JobNotice(WakeSnapshot snapshot, bool reminder)
    {
        var needsAction = snapshot.NeedsAction;
        var finished = snapshot.Unread - needsAction;
        var counts = new List<string>();
        if (finished > 0) { counts.Add($"{finished} job(s) finished"); }
        if (needsAction > 0) { counts.Add($"{needsAction} job(s) need action ({JobStatus.NeedsReconciliation})"); }
        return "[AgentTeamForge wake] "
            + (reminder ? "Reminder: nothing new happened since the last wake message. Still unread: " : "")
            + $"{string.Join(", ", counts)} (job revision {snapshot.LatestSeq}). "
            // A fixed reason code and a number: still no result content.
            + (snapshot.PolicyBlocked > 0
                ? $"{snapshot.PolicyBlocked} of the finished job(s) stopped with {JobReasons.ProviderPolicyBlock}: select a different backend, do not retry. " : "")
            + (needsAction > 0
                ? $"To list the jobs that need action, call mcp__agentteamforge__list_jobs with status={JobStatus.NeedsReconciliation} and unread=true. " : "")
            + (finished > 0 ? "To list all unread jobs, call mcp__agentteamforge__list_jobs with unread=true. " : "")
            + "Then call get_job.";
    }

    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        if (now() >= nextPrune)
        {
            nextPrune = now() + TimeSpan.FromMinutes(10);
            foreach (var key in store.PruneDead(now(), gone))
            {
                log($"wake target pruned: target={key}");
            }
        }
        var pending = store.Pending().Concat(store.PendingExternal()).Concat(store.PendingParks()).Concat(store.PendingBlocked());
        var active = new HashSet<string>(StringComparer.Ordinal);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in pending)
        {
            var target = snapshot.Target;
            var stateKey = target.Key + (snapshot.BlockedJobId is not null ? ":blocked:" + snapshot.BlockedJobId
                : snapshot.ParkJobId is not null ? ":park:" + snapshot.ParkJobId : snapshot.External ? ":external" : ":jobs");
            active.Add(stateKey);
            targets.Add(target.Key);
            if (!states.TryGetValue(stateKey, out var state) || state.Generation != target.Generation)
            {
                state = new State(target.Generation);
                states[stateKey] = state;
            }
            var current = now();
            // Codex and Claude Code queue notices until the turn ends. While the member has read nothing since the last
            // post, that queued notice already covers newer revisions; only the doubling reminder posts again.
            var held = target.Kind is "codex" or "claude" && snapshot.External && snapshot.ParkJobId is null && snapshot.LastSuccess is not null && !snapshot.ReadSincePost;
            if (snapshot.LatestSeq > state.LatestSeq && !held || state.Held && !held)
            {
                // A newly finished job must not wait behind retry/reminder backoff earned by older ones.
                state.LatestSeq = snapshot.LatestSeq;
                state.Backoff.Reset();
                state.Renotifies = 0;
                state.FirstNew = current;
            }
            else if (snapshot.LatestSeq > state.LatestSeq)
            {
                state.LatestSeq = snapshot.LatestSeq;
            }
            state.Held = held;
            if (current < state.Backoff.Until)
            {
                continue;
            }

            // A newly finished job wakes after the coalesce window; an unchanged unread set is
            // reminded at doubling intervals (renotify, 2x, 4x ... capped at an hour).
            var isNew = !held && snapshot.LatestSeq > snapshot.NotifiedSeq;
            var interval = TimeSpan.FromTicks(Math.Min(MaxRenotify.Ticks, renotifyWindow.Ticks << Math.Min(state.Renotifies, 8)));
            var expired = snapshot.ParkJobId is null && snapshot.BlockedJobId is null && !isNew && snapshot.LastSuccess is not null && current - snapshot.LastSuccess >= interval;
            if (!isNew && !expired)
            {
                continue;
            }

            state.FirstNew ??= current;
            if (current - state.FirstNew < (snapshot.BlockedJobId is not null ? blockedWindow : coalesceWindow))
            {
                continue;
            }

            using var routing = await WakeRoutingGate.EnterAsync(cancellationToken);
            if (!store.IsCurrent(target)) { continue; }
            // A read between the scan and this check consumed the notice; do not announce an empty inbox. Reads do not
            // take the gate, so a read after this check or a notice already queued in the host can still arrive late.
            if (snapshot.External && snapshot.ParkJobId is null && !store.HasUnreadExternal(target.Key)) { continue; }
            if (pendingNativeInterrupt?.Invoke(target.Kind, target.Address, target.Home) == true)
            {
                state.Backoff.Failed(now());
                continue;
            }
            // Checked last: the block can have ended, and another job can hold it now.
            string? blocker = null;
            if (snapshot.BlockedJobId is { } followUp && (blocker = store.BlockingJob(followUp)) is null) { continue; }
            // Notice-only: result content stays in get_job, and only a blocked follow-up names job IDs. The external notice carries the inbox
            // revision because Claude Code silently drops a channel message repeating the previous body within 30s. The job
            // notice carries its latest event number for the same reason: different jobs can give the same counts.
            var notice = snapshot.BlockedJobId is not null
                ? $"[AgentTeamForge wake] Follow-up {snapshot.BlockedJobId} is accepted but blocked by job {blocker} ({JobReasons.ParentNeedsReconciliation}). "
                    + $"Call mcp__agentteamforge__get_job with job_id={blocker}. To release the session, call mcp__agentteamforge__stop_job with job_id={blocker}; "
                    + "this also cancels queued follow-ups that were sent to that job."
                : snapshot.ParkJobId is not null
                ? "[AgentTeamForge wake] An interactive agent is idle without a native completion. Call mcp__agentteamforge__list_jobs and mcp__agentteamforge__get_job."
                : snapshot.External
                ? $"[AgentTeamForge wake] {snapshot.Unread} external message(s) await reading (inbox revision {snapshot.LatestSeq}). Call mcp__agentteamforge__external_read or mcp__agentteamforge__read_messages."
                : JobNotice(snapshot, reminder: !isNew);
            string reason;
            try { reason = await poster.PostWithReasonAsync(target, notice, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                reason = "exception:" + ex.GetType().Name;
            }
            var posted = reason == WakePost.Ok;
            if (posted) { rejections.Remove(target.Key); }
            if (posted && store.MarkNotified(snapshot, now()))
            {
                state.Backoff.Reset();
                state.FirstNew = null;
                state.Renotifies = isNew ? 0 : state.Renotifies + 1;
            }
            else
            {
                // Logged once per target and reason; the backoff keeps retrying quietly.
                if (!posted && (!rejections.TryGetValue(target.Key, out var last) || last != reason))
                {
                    rejections[target.Key] = reason;
                    log($"wake post rejected: kind={target.Kind} target={target.Key} source={(snapshot.BlockedJobId is not null ? "blocked" : snapshot.ParkJobId is not null ? "park" : snapshot.External ? "external" : "jobs")} reason={reason}");
                }
                state.Backoff.Failed(now());
            }
        }
        foreach (var key in states.Keys.Except(active).ToArray())
        {
            states.Remove(key);
        }
        foreach (var key in rejections.Keys.Except(targets).ToArray())
        {
            rejections.Remove(key);
        }
    }
}
