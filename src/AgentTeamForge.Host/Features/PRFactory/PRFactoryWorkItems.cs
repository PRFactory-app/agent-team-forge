using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Jobs.Publication;
using AgentTeamForge.Business.Features.External;
using AgentTeamForge.Business.Features.Usage;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using Microsoft.Data.Sqlite;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>Polls claims and reconciles server ownership before dispatch or publication.</summary>
public sealed partial class PRFactoryWorkItems(
    string server, IReadOnlyList<RepositoryMapping> repositories, PRFactoryTeamStore teams,
    PRFactoryClient client, Func<SubmitJobRequest, JobResult> submit, Func<string, JobRecord?> getJob,
    Action onAccepted, Func<string, string?>? leadSessionFor = null, Action<string>? log = null,
    ExternalTeam? externalTeam = null, Func<string, JobResult>? stopJob = null,
    Func<FollowUpRequest, JobResult>? followUp = null, JobLogs? jobLogs = null,
    PRFactoryAuthority? authority = null, PRFactoryWorkspace? workspaces = null, string? workspaceRoot = null,
    AccountAdmission? accounts = null, int maxAcceptedTeams = 10, PRFactoryPublicationStore? publications = null,
    PRFactoryInteraction? interaction = null, HumanWaitStore? humanWaits = null,
    bool allowRepoLess = false, PRFactoryHandoverStore? handovers = null,
    PRFactoryRepositorySet? repositorySets = null, Action<PRFactoryServerLimit?>? onLimit = null,
    PRFactoryPullRequests? pullRequests = null, Func<JobRecord, bool>? reconcileIdleInteractive = null,
    Func<JobRecord, TokenUsage?>? sessionUsage = null, Func<string, string?>? sandboxDowngrade = null,
    Func<string, JobResult>? cancelAndClose = null, TimeProvider? clock = null,
    Func<string, JobResult>? interruptJob = null, Func<JobRecord, string?>? interruptBlock = null, DurabilityCheckpoints? checkpoints = null,
    Func<SubmitJobRequest, bool>? hasAccepted = null, Func<bool>? intakeOff = null,
    Func<string, bool>? isSessionFenced = null)
{
    readonly TimeProvider clock = clock ?? TimeProvider.System;

    // Parked turns share one account binding per backend until configured accounts exist.
    public const string DefaultAccount = "default";

    // Reserved lead turn for the post-integration finalization; command turns continue above it.
    const int FinalizeTurn = 1000;

    public async Task TickAsync(Guid? machineId, CancellationToken ct, bool intake = true)
    {
        if (authority is not null)
        {
            // Unfinished stops survive terminal server dispositions and restarts.
            await authority.RetryStopsAsync(ct);
        }
        var claims = teams.Pending(server);
        RetireQuestions(claims);
        RetireMockups(claims);
        foreach (var pending in claims)
        {
            // Only an accepted item has a server hold that outlasts the backoff; a pending claim or a legacy lease can expire meanwhile.
            var backoff = pending.AcceptanceState == "accepted";
            if (backoff && transportRetry.TryGetValue((server, pending.WorkItemId), out var retry) && DateTimeOffset.UtcNow < retry.NextAt) { continue; }
            await IsolateAsync(pending.WorkItemId, () => AdvanceAsync(pending, ct), ct, backoff);
        }
        if (handovers is not null && workspaces is not null)
        {
            foreach (var key in handovers.ReleasedKeys(server))
            {
                // A removed lead means an earlier cleanup ran; anything left in the root is kept for inspection.
                if (workspaces.Get(key) is not { } released || !Directory.Exists(released.LeadPath)) { continue; }
                var idText = key[(server.Length + 1)..];
                if (!Guid.TryParse(idText, out var id) || teams.Get(server, id) is not { State: not "claimed" }) { continue; }
                if (CleanupRetryAfter.TryGetValue(key, out var next) && next > DateTimeOffset.UtcNow) { continue; }
                await IsolateAsync(id, async () =>
                {
                    var coordinator = new PRFactoryHandover(client, handovers, (_, _, _) => Task.FromResult(false));
                    try
                    {
                        var ownsMockup = PRFactoryUploads.Read(teams, server, id).ApprovedMockup;
                        await coordinator.CleanupReleasedAsync(released,
                            () => teams.MemberJobs(server, id).All(job => getJob(job)?.Status is not
                                (JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation))
                                && teams.ExternalMembers(server, id).All(member => member.Closed), TimeSpan.Zero, ownsMockup);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // A deliberate refusal is stable; retry hourly instead of every tick.
                        CleanupRetryAfter[key] = DateTimeOffset.UtcNow.AddHours(1);
                        log?.Invoke($"PRFactory work item {id:D} cleanup refused: {ex.Message}");
                    }
                }, ct);
            }
        }
        if (!intake || authority?.IntakeBlocked == true || intakeOff?.Invoke() == true)
        {
            return;
        }

        // Accepted-but-unfinished teams are bounded separately from running processes; a full
        // backlog only stops polling, never fails already accepted work.
        // Worker-native pull request work needs no team slot, so polling continues for it when teams are full.
        var free = maxAcceptedTeams - teams.AdmissionCount(server);
        var teamsFull = free <= 0;
        if (teamsFull)
        {
            var parked = teams.ParkedCount(server);
            log?.Invoke($"PRFactory intake paused: {maxAcceptedTeams} accepted-team slots occupied"
                + (parked > 0 ? $"; {parked} account-parked team(s) retain admission capacity" : ""));
        }
        var offered = new List<PRFactoryWorkItem>();
        // Only a poll made in this tick may report the cap; a limit left over from an earlier tick never suppresses polling.
        var capped = false;
        if (repositories.Count > 0)
        {
            offered.AddRange(await client.PollAsync(repositories.Select(r => r.Id), machineId, ct, teamsFull ? 10 : Math.Min(free, 10)));
            capped = NoteLimit();
        }
        if (allowRepoLess && !teamsFull && offered.Count < free && !capped)
        {
            offered.AddRange((await client.PollAsync([], machineId, ct, Math.Min(free - offered.Count, 10)))
                .Where(i => i.RepositoryId is null));
            capped = NoteLimit();
        }
        foreach (var item in offered)
        {
            if (item.Type == nameof(PRFactoryWorkItemType.PullRequestCreate))
            {
                // Worker-native: no team, account or admission slot. A lost completion is retried after lease expiry and is idempotent.
                if (item.Id == Guid.Empty || pullRequests is null) { continue; }
                if (intakeOff?.Invoke() == true) { break; }
                var (claimedPr, prConflict, prRefused) = await client.ClaimAsync(item.Id, machineId, ct);
                if (prRefused)
                {
                    log?.Invoke($"PRFactory claim of {item.Id:D} refused: sandbox_v1_required; skipping this item");
                    continue;
                }
                if (prConflict is not null)
                {
                    log?.Invoke($"PRFactory claim of {item.Id:D} refused (409); stopping claims this tick; server answered {prConflict}");
                    break;
                }
                if (claimedPr is { } pr && pr.Id == item.Id)
                {
                    await IsolateAsync(item.Id, () => pullRequests.HandleAsync(pr, ct), ct);
                }
                continue;
            }
            // Team work waits while the server cap or the accepted-team backlog is full.
            if (capped || teamsFull) { continue; }
            if (item.Id == Guid.Empty || item.RepositoryId is null && !allowRepoLess
                || teams.Get(server, item.Id) is { } known && !ReleaseForRetry(known, item))
            {
                continue;
            }
            // A publish retry starts no agent, so a usage limit of its backend does not apply.
            // Conflict work is claimed too, so that PRFactory gets the reason as a failure.
            if (accounts is not null && !IsPublishRetry(item) && !IsConflictWork(item) && BlockedBackend(item) is { } blocked)
            {
                log?.Invoke($"PRFactory work item {item.Id:D} not claimed: {blocked} default account is blocked by a usage limit");
                continue;
            }
            if (intakeOff?.Invoke() == true) { break; }
            var reservation = accounts?.ReserveClaim(server, maxAcceptedTeams, DateTimeOffset.UtcNow);
            if (accounts is not null && reservation is null)
            {
                log?.Invoke("PRFactory intake paused: accepted-team admission is full (active or account-parked teams)");
                break;
            }
            try
            {
                var (claimed, conflict, refused) = await client.ClaimAsync(item.Id, machineId, ct);
                if (refused)
                {
                    // Only this item needs a capability the server does not see on this worker; other items stay claimable.
                    log?.Invoke($"PRFactory claim of {item.Id:D} refused: sandbox_v1_required; skipping this item");
                    continue;
                }
                if (conflict is not null)
                {
                    // Most likely the server's worker cap; further claims this tick would hit the same refusal.
                    log?.Invoke($"PRFactory claim of {item.Id:D} refused (409); stopping claims this tick; server answered {conflict}");
                    break;
                }
                if (claimed is null || claimed.Id != item.Id)
                {
                    continue;
                }

                var json = JsonSerializer.Serialize(claimed, PRFactoryWorkItemJson.Default.PRFactoryWorkItem);
                teams.CreateIfAbsent(server, claimed.Id, json, machineId); // Commit identity before POST or dispatch.
            }
            finally
            {
                if (reservation is not null) { accounts!.ReleaseClaim(reservation); }
            }
            await IsolateAsync(item.Id, () => AdvanceAsync(teams.Get(server, item.Id)!, ct), ct);
        }
    }

    // Records the server cap from the latest poll; true when it is reached, so this tick claims nothing.
    bool NoteLimit()
    {
        var limit = client.Limit;
        onLimit?.Invoke(limit);
        var capped = limit?.AtCap == true;
        if (LimitPaused.TryGetValue(server, out var was) ? was != capped : capped)
        {
            LimitPaused[server] = capped;
            log?.Invoke(capped
                ? $"PRFactory intake paused: server limit reached ({limit!.Active}/{limit.Max} active work items)"
                : "PRFactory intake resumed: server limit no longer reached");
        }
        return capped;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> LimitPaused = new();

    // A higher attempt of a failed or cancelled item gets a fresh team and session. So does an item that this machine handed
    // over with a drain, and one that comes back after another machine handed it over. Any other known team blocks the claim;
    // that includes the offer that directly follows a handover PRFactory requested, which must move the item away.
    bool ReleaseForRetry(PRFactoryTeamRecord known, PRFactoryWorkItem offered)
    {
        var handedOver = known.State == "completed" && handovers?.Release(WorkspaceKey(offered.Id)) is { ReleaseId: var released }
            && (released.EndsWith(":" + DrainTag, StringComparison.Ordinal)
                || offered.HandoverReleaseId is { Length: > 0 } latest && latest != released);
        if (!handedOver && known.State != "failed") { return false; }
        var previous = JsonSerializer.Deserialize(known.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem);
        if (!handedOver && (previous is null || offered.AttemptCount <= previous.AttemptCount)
            || !teams.ReleaseEnded(server, offered.Id))
        {
            return false;
        }
        lastQuestion.TryRemove(QuestionKey(offered.Id), out _);
        log?.Invoke(handedOver
            ? $"PRFactory work item {offered.Id:D} offered again after a handover; previous team released"
            : $"PRFactory work item {offered.Id:D} attempt {offered.AttemptCount} offered after failed attempt {previous!.AttemptCount}; previous team released");
        return true;
    }

    string? BlockedBackend(PRFactoryWorkItem item)
    {
        var externalNames = repositories.SingleOrDefault(r => r.Id == item.RepositoryId)?.ExternalMembers ?? [];
        var backends = new[] { item.AgentType }.Concat((item.TeamPlan?.Members ?? [])
            .Where(m => !m.IsLead && !externalNames.Contains(m.Name, StringComparer.Ordinal))
            .Select(m => m.Backend ?? item.AgentType));
        return backends.Select(MapBackend).FirstOrDefault(backend => backend is not null
            && !accounts!.CanStart(backend, DefaultAccount, DateTimeOffset.UtcNow));
    }

    // One failing team must not block every other team and new claims; it retries next tick.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> CleanupRetryAfter = new();

    // Daemon-lived: the adapter is rebuilt every tick, and an unavailable server must not be retried every two seconds.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, Guid), (int Failures, DateTimeOffset NextAt)> transportRetry = new();

    // A fenced item is asked about only to observe a definitive disposition, so rarely.
    static readonly TimeSpan FencedQuestionInterval = TimeSpan.FromMinutes(5);

    // Daemon-lived start (monotonic) of the last acceptance question per item; also kept for accepted items, because the question
    // that causes a fence starts its interval. The ATF job id ends the interval when a released item is claimed again.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Database, string Server, Guid Id), (string JobId, long AskedAt)> lastQuestion = new();

    (string Database, string Server, Guid Id) QuestionKey(Guid id) => (teams.DatabasePath, server, id);

    internal static bool RemembersQuestion(string server, Guid id) => lastQuestion.Keys.Any(k => k.Server == server && k.Id == id);

    // The release command runs in another process, so only the missing claim shows that a time has no use any more.
    void RetireQuestions(IReadOnlyList<PRFactoryTeamRecord> claims)
    {
        var open = claims.Select(team => (team.WorkItemId, team.AtfJobId)).ToHashSet();
        foreach (var entry in lastQuestion.Where(q => q.Key.Database == teams.DatabasePath))
        {
            if (clock.GetElapsedTime(entry.Value.AskedAt) >= FencedQuestionInterval
                || entry.Key.Server == server && !open.Contains((entry.Key.Id, entry.Value.JobId)))
            {
                lastQuestion.TryRemove(entry);
            }
        }
    }

    /// <summary>For tests that simulate a daemon restart, which forgets the backoff and the last acceptance question.</summary>
    internal static void ForgetTransportFailures(string server, Guid id)
    {
        transportRetry.TryRemove((server, id), out _);
        foreach (var key in lastQuestion.Keys.Where(k => k.Server == server && k.Id == id)) { lastQuestion.TryRemove(key, out _); }
        foreach (var key in mockups.Keys.Where(k => k.Server == server && k.Id == id)) { DropMockup(key); }
    }

    bool FencedQuestionTooSoon(PRFactoryTeamRecord team) =>
        lastQuestion.TryGetValue(QuestionKey(team.WorkItemId), out var last) && last.JobId == team.AtfJobId
        && clock.GetElapsedTime(last.AskedAt) < FencedQuestionInterval;

    // A rejected worker token fences only the authority row.
    bool IsFenced(PRFactoryTeamRecord team) =>
        team.AcceptanceState == "reconciliation_needed" || authority?.IsFenced(team.WorkItemId) == true;

    /// <summary>Applies a server answer locally. A failed write forgets the question, so the next tick asks again and completes it.</summary>
    async Task WriteAnswerAsync(Guid id, Func<Task> write)
    {
        try { await write(); }
        catch (Exception ex) when (ex is StorageException or SqliteException)
        {
            lastQuestion.TryRemove(QuestionKey(id), out _);
            throw;
        }
    }

    void FinishTeam(Guid id, string state)
    {
        teams.Finish(server, id, state);
        lastQuestion.TryRemove(QuestionKey(id), out _);
        DropMockup(QuestionKey(id));
    }

    /// <summary>The first failure retries on the next tick (a server restart is short); later ones wait 4, 8, 16 and then 30 seconds.</summary>
    internal static TimeSpan TransportDelay(int failures) =>
        failures <= 1 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures, 5)));

    async Task IsolateAsync(Guid id, Func<Task> advance, CancellationToken ct, bool backoff = false)
    {
        try
        {
            await advance();
            transportRetry.TryRemove((server, id), out _);
        }
        catch (Exception ex) when (ex is not (WorkerTokenRejectedException or OutOfMemoryException)
            && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // A 4xx is the server's answer, not a transport failure; only no status or 5xx is.
            var transport = ex is TaskCanceledException or HttpRequestException { StatusCode: null or >= System.Net.HttpStatusCode.InternalServerError };
            var retry = "";
            if (transport && backoff)
            {
                var failures = transportRetry.GetValueOrDefault((server, id)).Failures + 1;
                var delay = TransportDelay(failures);
                transportRetry[(server, id)] = (failures, DateTimeOffset.UtcNow + delay);
                retry = delay == TimeSpan.Zero ? "; retry on the next tick" : $"; retry in {delay.TotalSeconds:0}s";
            }
            // Logged first: the authority update below can fail too when the database is unavailable.
            log?.Invoke($"PRFactory work item {id:D} deferred ({ex.GetType().Name}{(ex is HttpRequestException { StatusCode: { } status } ? " " + (int)status : "")}): {ex.Message}{retry}");
            if (transport && authority is not null)
            {
                // Ownership is retained; further mutations wait for fresh server confirmation.
                await authority.TransportFailureAsync(id, null, CancellationToken.None);
            }
        }
    }

    /// <summary>Admits one remote/local side effect under current server authority.</summary>
    async Task Guard(Guid id, Func<Task> effect, CancellationToken ct)
    {
        if (authority is null)
        {
            await effect();
            return;
        }
        if (!await authority.RunAsync(id, effect, ct))
        {
            throw new PRFactoryFencedException(id);
        }
    }

    Task Observe(Guid id, string disposition, string? reason, CancellationToken ct) =>
        authority?.ObserveAsync(id, disposition, reason, ct) ?? Task.CompletedTask;

    internal static Guid? Lease(PRFactoryTeamRecord team) =>
        JsonSerializer.Deserialize(team.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)?.LeaseToken;

    async Task AdvanceAsync(PRFactoryTeamRecord team, CancellationToken ct)
    {
        try
        {
            client.Protect(Lease(team));
            if (handovers?.Release(WorkspaceKey(team.WorkItemId)) is not null)
            {
                await Observe(team.WorkItemId, "revoked", "handover_released", ct);
                FinishTeam(team.WorkItemId, "completed");
                return;
            }
            if (!await ConfirmAcceptanceAsync(team, ct))
            {
                return;
            }
            team = teams.Get(server, team.WorkItemId)!;
            await AdvanceCoreAsync(team, ct);
        }
        catch (PRFactoryLeaseLostException ex)
        {
            if (team.AcceptanceState != "legacy")
            {
                await FenceAsync(team.WorkItemId, "lease_rejected", ct, answer: ex.Refusal);
                return;
            }
            var externals = teams.ExternalMembers(server, team.WorkItemId);
            if (externals.Count > 0)
            {
                externalTeam!.CloseTeam(externals[0].TeamId);
                teams.MarkExternalClosed(server, team.WorkItemId);
            }
            StopManagedJobs(team.WorkItemId);
            FinishTeam(team.WorkItemId, "failed");
            log?.Invoke($"PRFactory work item {team.WorkItemId:D} lease_lost; local team closed; server answered {ex.Refusal}");
        }
        catch (PRFactoryStreamRejectedException ex)
        {
            log?.Invoke($"PRFactory work item {team.WorkItemId:D} agent-stream rejected ({(int)ex.StatusCode}); reporting failure; server answered {ex.Refusal}");
            var item = JsonSerializer.Deserialize(team.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)!;
            await FinishAsync(team, item, false, $"PRFactory agent-stream rejected with HTTP {(int)ex.StatusCode}", null, ct);
        }
    }

    async Task<bool> ConfirmAcceptanceAsync(PRFactoryTeamRecord team, CancellationToken ct)
    {
        if (team.AcceptanceState == "legacy")
        {
            // Old servers: lease loss surfaces as 404/409 on the next mutation.
            await Observe(team.WorkItemId, "accepted", null, ct);
            return true;
        }
        if (team.MachineId is not Guid machine || team.AtfJobId is not { Length: > 0 } jobId)
        {
            throw new InvalidDataException("PRFactory acceptance identity is missing");
        }
        if (IsFenced(team) && FencedQuestionTooSoon(team)) { return false; }

        var item = JsonSerializer.Deserialize(team.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)
            ?? throw new InvalidDataException("Invalid persisted PRFactory claim");
        // A claim made with sandbox-v1 proves the capability on every acceptance request and reports the enforced mode.
        var sandboxV1 = item.AtfClaimedWithSandboxV1;
        if (team.AcceptanceState is "accepted" or "reconciliation_needed")
        {
            // A fenced team keeps polling only to observe a definitive server disposition.
            lastQuestion[QuestionKey(team.WorkItemId)] = (jobId, clock.GetTimestamp());
            var observed = await client.GetAtfAcceptanceAsync(team.WorkItemId, machine, jobId, ct, sandboxV1);
            return await ApplyAcceptanceAsync(team, observed, ct);
        }

        if (item.LeaseToken is not Guid lease || lease == Guid.Empty)
        {
            await FenceAsync(team.WorkItemId, "lease_missing", ct);
            return false;
        }
        // The report is fixed once: saved with the claim before it is sent, so a retry or a restarted daemon reports the same mode.
        var report = sandboxV1 ? item.AtfReportedSafetyMode is { } saved ? new PRFactorySafetyReport(saved, item.AtfReportedDowngradeReason) : SafetyReport(item) : null;
        if (report is not null && item.AtfReportedSafetyMode is null)
        {
            (item.AtfReportedSafetyMode, item.AtfReportedDowngradeReason) = (report.EffectiveSafetyMode, report.DowngradeReason);
            teams.SetClaimedJson(server, team.WorkItemId, JsonSerializer.Serialize(item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem));
        }
        if (report is { DowngradeReason: { } downgrade })
        {
            log?.Invoke($"PRFactory work item {team.WorkItemId:D} is Sandboxed but runs with full access here: {downgrade}");
        }
        // The GET after a 404 belongs to this same question.
        lastQuestion[QuestionKey(team.WorkItemId)] = (jobId, clock.GetTimestamp());
        var accepted = await client.AcceptAtfAsync(team.WorkItemId, machine, lease, jobId, ct, report);
        SaveMockupVersion(team, item, accepted);
        if (accepted.Result == PRFactoryClient.AcceptanceResult.NotFound)
        {
            var observed = await client.GetAtfAcceptanceAsync(team.WorkItemId, machine, jobId, ct, sandboxV1);
            SaveMockupVersion(team, item, observed);
            if (observed.Result != PRFactoryClient.AcceptanceResult.NotFound)
            {
                return await ApplyAcceptanceAsync(team, observed, ct);
            }
            // Both acceptance routes are absent or the item disappeared. The established lease
            // heartbeat distinguishes a missing feature from a lost claim before dispatch.
            if (await client.ConfirmLegacyLeaseAsync(team.WorkItemId, lease, ct) is { } refusal)
            {
                await FenceAsync(team.WorkItemId, "lease_lost_before_acceptance", ct, answer: refusal);
                return false;
            }
            teams.SetAcceptance(server, team.WorkItemId, "legacy");
            client.LogLegacyOnce(log);
            await Observe(team.WorkItemId, "accepted", null, ct);
            return true;
        }
        return await ApplyAcceptanceAsync(team, accepted, ct);
    }

    async Task<bool> ApplyAcceptanceAsync(PRFactoryTeamRecord team, PRFactoryClient.Acceptance acceptance, CancellationToken ct)
    {
        var id = team.WorkItemId;
        if (acceptance.Disposition == "accepted")
        {
            var claim = JsonSerializer.Deserialize(team.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)!;
            if (claim.HandoverReleaseId != acceptance.HandoverReleaseId
                || claim.HandoverRepositoryId != acceptance.HandoverRepositoryId
                || !string.Equals(claim.HandoverBaseCommitSha, acceptance.HandoverBaseCommitSha,
                    StringComparison.OrdinalIgnoreCase)
                || (claim.HandoverReleaseId is not null && (claim.StartFromBranch != acceptance.StartFromBranch
                    || !string.Equals(claim.StartCommitSha, acceptance.StartCommitSha, StringComparison.OrdinalIgnoreCase))))
            {
                await FenceAsync(id, "handover_acceptance_mismatch", ct, answer: acceptance.Answer);
                return false;
            }
        }
        switch (acceptance.Disposition)
        {
            case "accepted" when team.AcceptanceState != "reconciliation_needed":
                await WriteAnswerAsync(id, () =>
                {
                    teams.SetAcceptance(server, id, "accepted");
                    return Observe(id, "accepted", null, ct);
                });
                return true;
            case "accepted":
                return false; // Fencing is sticky; ordinary acceptance never reopens it.
            case "completed" or "cancelled" or "revoked":
                // Definitive: stop owned execution (retried until quiescent) and close the local team.
                await WriteAnswerAsync(id, async () =>
                {
                    await Observe(id, acceptance.Disposition, acceptance.Reason, ct);
                    FinishTeam(id, acceptance.Disposition == "completed" ? "completed" : "failed");
                });
                log?.Invoke($"PRFactory work item {id:D} {acceptance.Disposition} by server; local execution stopped");
                return false;
            default:
                await FenceAsync(id, acceptance.Reason ?? "reconciliation_needed", ct, team.AcceptanceState == "reconciliation_needed", acceptance.Answer);
                return false;
        }
    }

    // A repeat poll of an already fenced team still retries Observe (the authority write may have failed
    // after SetAcceptance committed) but neither re-sets the state nor logs again.
    async Task FenceAsync(Guid id, string reason, CancellationToken ct, bool alreadyFenced = false, string? answer = null)
    {
        await WriteAnswerAsync(id, () =>
        {
            if (!alreadyFenced) { teams.SetAcceptance(server, id, "reconciliation_needed"); }
            return Observe(id, "reconciliation-needed", answer is null ? reason : $"{reason}; server answered {answer}", ct);
        });
        if (alreadyFenced) { return; }
        log?.Invoke($"PRFactory work item {id:D} reconciliation needed ({reason}); dispatch and publication fenced{(answer is null ? "" : "; server answered " + answer)}");
    }

    async Task AdvanceCoreAsync(PRFactoryTeamRecord team, CancellationToken ct)
    {
        var item = JsonSerializer.Deserialize(team.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)
            ?? throw new InvalidDataException("Invalid persisted PRFactory claim");
        // Conflict work names one repository; its context is not a repository set.
        var multiRepo = !IsConflictWork(item) && PRFactoryRepositorySet.HasSecondaries(item);
        if (multiRepo && (repositorySets is null || !await client.SupportsMultiRepoAsync(ct)))
        {
            await FinishAsync(team, item, false, "multi-repository work items are unsupported", null, ct);
            return;
        }
        var repo = repositories.SingleOrDefault(r => r.Id == item.RepositoryId);
        if (item.RepositoryId is not null && repo is null
            || item.RepositoryId is null && (workspaces is null || workspaceRoot is null
                || !allowRepoLess && workspaces.Get(WorkspaceKey(item.Id)) is null))
        {
            await FinishAsync(team, item, false, "repository has no approved local mapping", null, ct);
            return;
        }
        if (IsPublishRetry(item))
        {
            await FinishAsync(team, item, true, "", null, ct);
            return;
        }
        ConflictStart? conflict = null;
        if (IsConflictWork(item))
        {
            conflict = ConflictStart.Parse(item);
            if (conflict is { Publish: true })
            {
                await PublishApprovedAsync(team, item, repo, conflict, ct);
                return;
            }
            // A frozen failure is only sent again: no agent starts after it.
            if (teams.ArtefactDelivery(server, item.Id)?.Failure is not null)
            {
                await FinishAsync(team, item, false, "", repo?.Directory, ct);
                return;
            }
            if (conflict is null)
            {
                await FinishAsync(team, item, false, "The conflict task is not valid", repo?.Directory, ct);
                return;
            }
            // Covers an unstarted item and a queued turn that the launch gate would hold until the reset.
            var queued = teams.MemberJob(server, item.Id, "lead", 0) is not { } submitted || getJob(submitted)?.Status == JobStatus.Queued;
            if (queued && accounts is not null && BlockedBackend(item) is { } limited)
            {
                await FinishAsync(team, item, false, $"The default account of {limited} is blocked by a usage limit", repo?.Directory, ct);
                return;
            }
        }
        var plan = item.TeamPlan;
        var members = (plan?.Members ?? []).Where(m => !m.IsLead).OrderBy(m => m.Order).ToArray();
        // A repo's external mapping applies only to members this item's recipe declares.
        var externalNames = (repo?.ExternalMembers ?? []).Where(name => members.Any(m => m.Name == name)).ToArray();
        if (members.Any(m => m.Name == "lead") || members.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != members.Length
            || members.Any(m => string.IsNullOrWhiteSpace(m.Name) || m.MaxIterations is < 1)
            || (plan is not null && (plan.MaxConcurrentChildren < 0 || plan.FreeRoomCeiling < 0)))
        {
            await FinishAsync(team, item, false, "invalid team recipe", repo?.Directory, ct);
            return;
        }
        if (MapBackend(item.AgentType) is null || members.Any(m => !externalNames.Contains(m.Name, StringComparer.Ordinal)
            && MapBackend(m.Backend ?? item.AgentType) is null))
        {
            await FinishAsync(team, item, false, "unsupported agent backend", repo?.Directory, ct);
            return;
        }
        if (externalNames.Length > 0 && externalTeam is null)
        {
            await FinishAsync(team, item, false, "external team members are unavailable on this connector", repo?.Directory, ct);
            return;
        }
        // The recipe's free room is reserved for later command-driven turns. This slice submits
        // only declared members. MaxIterations is persisted in the claim and gates later turns.
        var managedMembers = members.Where(m => !externalNames.Contains(m.Name, StringComparer.Ordinal)).ToArray();
        var maxChildren = plan is null ? 0 : Math.Min(plan.MaxConcurrentChildren, managedMembers.Length);
        if (managedMembers.Length > 0 && maxChildren == 0)
        {
            await FinishAsync(team, item, false, "team recipe permits no concurrent children", repo?.Directory, ct);
            return;
        }
        WorkspaceSnapshot? workspace = null;
        // Conflict work has no base check, WIP branch or handover.
        var baseWip = conflict is null && handovers is not null && item.RepositoryId is not null
            && await client.SupportsBaseWipAsync(ct);
        if (!baseWip && handovers is not null
            && (handovers.Refresh(WorkspaceKey(item.Id)) is not null || handovers.Wip(WorkspaceKey(item.Id)) is not null))
        {
            throw new HttpRequestException("PRFactory base-wip-v1 capability disappeared during accepted work.");
        }
        async Task<bool> PrepareCheckoutsAsync()
        {
            try
            {
                if (workspaces is not null)
                {
                    if (multiRepo)
                    {
                        _ = await PRFactoryRepositorySet.ParseAsync(item, repositories, WorkspaceKey(item.Id));
                    }
                    try { await Guard(item.Id, async () => workspace = await PrepareWorkspaceAsync(item, repo, managedMembers, baseWip, conflict, ct), ct); }
                    catch (WorkspacePreparationException ex) when (multiRepo && repo is not null)
                    {
                        throw PRFactoryRepositorySet.InRepository(null, repo.Directory, repo.Id.ToString("D"), ex);
                    }
                    if (multiRepo)
                    {
                        await Guard(item.Id, async () => _ = await repositorySets!.PrepareAsync(WorkspaceKey(item.Id),
                            item, repositories, [.. managedMembers.Select(m => m.Name)], TurnRuns(item.Id)), ct);
                    }
                }
                return true;
            }
            catch (InvalidOperationException ex)
            {
                await PreparationFailedAsync(ex);
                return false;
            }
        }
        async Task PreparationFailedAsync(InvalidOperationException ex)
        {
            // Identity mismatch, missing continuation SHA or an unreachable branch: fail visibly, keep files.
            if (!multiRepo && await FinishedButRedirectedAsync(item, managedMembers.Length))
            {
                // Publication records the finished commit and then refuses the remote, so a Retry can publish it.
                await FinishAsync(team, item, true, "", repo?.Directory, ct);
                return;
            }
            await FinishAsync(team, item, false, $"workspace preparation failed: {ex.Message}", repo?.Directory, ct);
        }
        try
        {
            if (multiRepo) { await repositorySets!.RecoverRefreshAsync(WorkspaceKey(item.Id)); }
            if (baseWip && workspaces is not null)
            {
                // Local rollback of ATF's own interrupted refresh; the half-rebased lead cannot be re-materialized.
                await workspaces.Freshness(handovers!).RecoverAsync(WorkspaceKey(item.Id));
            }
        }
        catch (InvalidOperationException ex)
        {
            await PreparationFailedAsync(ex);
            return;
        }
        if (!await PrepareCheckoutsAsync()) { return; }
        if (workspace is not null && !MockupSettled(item, workspace, ct)) { return; }
        var handoverRequest = baseWip && team.MachineId is Guid handoverMachine && team.AtfJobId is { Length: > 0 } handoverJob
            ? await client.GetHandoverRequestAsync(item.Id, handoverMachine, handoverJob, ct) : null;
        if (handoverRequest is null) { heldReasons.TryRemove((server, item.Id), out _); }
        if (handoverRequest is { } request)
        {
            if (await HandleHandoverAsync(team, item, workspace, request, ct)) { return; }
            // A phase that publishes no branch, or whose WIP the server refused, cannot hand over: finish normally.
        }
        if (conflict is null && (baseWip || multiRepo) && workspace is { RepositoryPath: not null }
            && teams.MemberJob(server, item.Id, "lead", 0) is null)
        {
            var refreshKey = $"{server}|{item.Id:D}";
            // The accepted job is the head: a retry of the same item is a new acceptance and is checked at once.
            var acceptedJob = team.AtfJobId ?? "";
            if (!refreshBackoff.Due(refreshKey, acceptedJob, clock.GetUtcNow())) { return; }
            if (multiRepo)
            {
                var set = repositorySets!.Get(workspace.Key)!;
                IReadOnlyList<(RepositorySetMember Entry, BaseFreshnessResult Result)> results = [];
                await Guard(item.Id, async () => results = await repositorySets.RefreshAsync(set, item.PlanBasisCommitSha), ct);
                var mayRun = results.Count == set.Members.Length && results.All(r => r.Result.AgentMayRun);
                // Recorded before the reports, so a failed report does not bring the fast loop back.
                if (mayRun) { refreshBackoff.Succeeded(refreshKey); }
                else { refreshBackoff.Failed(refreshKey, acceptedJob, clock.GetUtcNow()); }
                foreach (var (entry, refreshed) in results)
                {
                    if (item.LeaseToken is not Guid multiLease) { throw new InvalidOperationException("Missing repository lease."); }
                    var repository = Guid.Parse(entry.Id);
                    if (refreshed.ConflictingPaths.Length > 0)
                    {
                        await Guard(item.Id, () => client.ReportBaseConflictAsync(item.Id,
                            new([repository], refreshed.ConflictingPaths, multiLease), ct), ct);
                    }
                    var action = refreshed.Action switch { "Fetched" => 1, "Rebased" => 2, "ConflictStopped" => 3, _ => 0 };
                    var repositoryWorkspace = workspaces!.Get(entry.WorkspaceKey)!;
                    await Guard(item.Id, () => client.ReportFreshnessAsync(item.Id,
                        new(multiLease, repository, refreshed.AgentMayRun ? refreshed.CurrentBaseSha : refreshed.RecordedBaseSha,
                            repositoryWorkspace.InternalBranch!, refreshed.HeadSha, 0,
                            refreshed.AgentMayRun ? null : "Base drift requires checkpoint or conflict resolution",
                            repositoryWorkspace.BaseBranch!, refreshed.CurrentBaseSha, refreshed.CommitsBehind, action), ct), ct);
                }
                if (!mayRun) { return; }
                workspace = workspaces!.Get(workspace.Key)!;
            }
            else
            {
                BaseFreshnessResult freshness = null!;
                await Guard(item.Id, async () => freshness = await workspaces!.Freshness(handovers!)
                    .EnsureFreshAsync(workspace, item.PlanBasisCommitSha), ct);
                if (freshness.AgentMayRun) { refreshBackoff.Succeeded(refreshKey); }
                else { refreshBackoff.Failed(refreshKey, acceptedJob, clock.GetUtcNow()); }
                workspace = workspaces!.Get(workspace.Key)!;
                if (item.LeaseToken is not Guid lease || item.RepositoryId is not Guid repository)
                {
                    throw new InvalidOperationException("Base refresh lacks accepted repository identity.");
                }

                if (freshness.ConflictingPaths.Length > 0)
                {
                    await Guard(item.Id, () => client.ReportBaseConflictAsync(item.Id,
                        new([repository], freshness.ConflictingPaths, lease), ct), ct);
                }

                var action = freshness.Action switch { "Fetched" => 1, "Rebased" => 2, "ConflictStopped" => 3, _ => 0 };
                await Guard(item.Id, () => client.ReportFreshnessAsync(item.Id,
                    new(lease, repository, freshness.AgentMayRun ? freshness.CurrentBaseSha : freshness.RecordedBaseSha,
                        workspace.InternalBranch!, freshness.HeadSha, 0,
                        freshness.AgentMayRun ? null : "Base drift requires a checkpoint or conflict resolution",
                        workspace.BaseBranch!, freshness.CurrentBaseSha, freshness.CommitsBehind, action), ct), ct);
                if (!freshness.AgentMayRun)
                {
                    return;
                }
            }
        }
        string Cwd(string member) => workspace is null ? repo!.Directory
            : member == "lead" ? workspace.LeadPath : workspace.Members.Single(m => m.Name == member).Path;
        var baseInstruction = multiRepo ? item.Prompt + "\n\nRepository checkout manifest: "
            + repositorySets!.Get(WorkspaceKey(item.Id))!.ManifestPath
            + "\nUse your lead or child paths from this manifest. Commit changes in each writable repository."
            : item.Prompt;
        // The prompts reference these; there is no env plumbing, so each member's own primary path is stated in text.
        // The line depends only on the work item, so a repeated submission has the same instruction whatever the download gave.
        var mockupLine = workspace is not null && item.ApprovedMockupVersion is not null
            ? "\nPRFACTORY_MOCKUP_PATH=" + ApprovedMockupOfJob.PathIn(workspace) : "";
        string Instruction(string member) => baseInstruction + "\n\nPRFACTORY_PRIMARY_REPO_PATH=" + Path.GetFullPath(Cwd(member)) + mockupLine
            + (multiRepo ? "\nPRFACTORY_WORKSPACE_MANIFEST=" + repositorySets!.Get(WorkspaceKey(item.Id))!.ManifestPath : "");
        var instruction = Instruction("lead");
        JobRecord? lead;
        try
        {
            lead = await SubmitMember(item, "lead", item.AgentType, item.Model, item.Effort,
                instruction, Cwd("lead"), workspace is not null, ct);
        }
        catch (PRFactoryJobSubmissionException ex)
        {
            await FinishAsync(team, item, false, ex.Message, repo?.Directory, ct);
            return;
        }
        if (lead is null)
        {
            return;
        }
        await ReportMockupFailureAsync(item, lead.JobId, ct);

        var externalRepliesDrained = externalNames.Length == 0 || await AdvanceExternalAsync(item, externalNames, ct);

        var active = 0;
        var allJobs = new List<JobRecord> { lead };
        foreach (var member in managedMembers)
        {
            var mapped = teams.MemberJob(server, item.Id, member.Name, 0);
            if (mapped is not null)
            {
                var existing = getJob(mapped) ?? throw new InvalidDataException("Persisted PRFactory job is missing");

                allJobs.Add(existing);
                if (existing.Status is JobStatus.Queued or JobStatus.Running)
                {
                    active++;
                }

                continue;
            }
            if (active >= maxChildren)
            {
                continue;
            }

            // The lead implements; a managed member gets a role brief, with the phase prompt only as context.
            var memberInstruction = $"You are team member {member.Name}, role {member.Role}. The lead implements this phase in its own checkout. "
                + "Do NOT implement the task and do NOT commit. "
                + (string.IsNullOrWhiteSpace(member.Notes) ? "Do your role" : $"Do your role ({member.Notes})")
                + " and end your turn with your findings as plain text.\n\nLead's task (context only):\n"
                + Instruction(member.Name);
            JobRecord? child;
            try
            {
                child = await SubmitMember(item, member.Name, member.Backend ?? item.AgentType,
                    member.Model ?? item.Model, member.Effort ?? item.Effort, memberInstruction, Cwd(member.Name), workspace is not null, ct);
            }
            catch (PRFactoryJobSubmissionException ex)
            {
                await FinishAsync(team, item, false, ex.Message, repo?.Directory, ct);
                return;
            }
            if (child is null)
            {
                return;
            }

            allJobs.Add(child);
            if (child.Status is JobStatus.Queued or JobStatus.Running)
            {
                active++;
            }
        }
        await AdvanceCommandsAsync(item, ct);
        await AdvanceMessagesAsync(item, ct);
        await AdvanceHumanWaitsAsync(item, ct);
        var outputDrained = await UploadManagedAsync(item, ct);
        if (baseWip && workspace is { RepositoryPath: not null } && handovers is not null
            && BranchPublisher.ShouldPublish(workspace.ReadOnly || item.ReadOnly,
                string.Equals(item.TicketSource, "ProjectInit", StringComparison.OrdinalIgnoreCase), item.Type)
            && team.MachineId is Guid machine && team.AtfJobId is { Length: > 0 } atfJob
            && item.LeaseToken is Guid wipLease && item.RepositoryId is Guid wipRepo)
        {
            var publisher = new WipPublisher(handovers, async (id, effect, token) =>
            {
                await Guard(id, effect, token);
                return true;
            });
            var branch = WipPublisher.BranchName(Environment.MachineName,
                item.TicketKey ?? throw new InvalidOperationException("WIP ticket key missing."));
            var backoffKey = $"{server}|{item.Id:D}";
            // With the branch: a return to it starts the push at once, also at the same commit.
            var tip = JobWorktree.Branch(workspace.LeadPath) + "@" + JobWorktree.Head(workspace.LeadPath);
            // A persistent failure for this head waits out its backoff step; a new head retries at once.
            if (wipBackoff.Due(backoffKey, tip, DateTimeOffset.UtcNow))
            {
                try
                {
                    await publisher.PublishAsync(item.Id, workspace, branch, async (wipBranch, head) =>
                    {
                        var countText = await TeamWorkspace.Git(workspace.LeadPath, "rev-list", "--count", workspace.BaseSha + ".." + head);
                        var report = new PRFactoryWipReport(wipLease, machine, atfJob, wipRepo, workspace.BaseSha!,
                            wipBranch, head, int.Parse(countText, System.Globalization.CultureInfo.InvariantCulture), true, null,
                            $"{item.Id:D}:{head}");
                        string? receipt = null;
                        await Guard(item.Id, async () => receipt = await client.ReportWipAsync(item.Id, report, ct), ct);
                        return receipt!;
                    }, allowRewrite: handovers.Refresh(workspace.Key)?.Action == "Rebased", ct: ct);
                    wipBackoff.Succeeded(backoffKey);
                }
                catch (WipPushException ex)
                {
                    // Back off and log first, independent of report delivery: a failed or unreachable report
                    // must not bring the push+report retry back on the next heartbeat.
                    var retry = wipBackoff.Failed(backoffKey, tip, DateTimeOffset.UtcNow);
                    log?.Invoke($"PRFactory work item {item.Id:D} WIP publication failed; no receipt recorded; retry in {retry.TotalSeconds:0}s: {ex.Message}");
                    // Reported, not rethrown: a failed WIP push leaves no receipt (so no release), but must not
                    // stall the lead's completion and final publication.
                    try
                    {
                        var countText = await TeamWorkspace.Git(workspace.LeadPath, "rev-list", "--count", workspace.BaseSha + ".." + ex.HeadSha);
                        await Guard(item.Id, () => client.ReportWipFailureAsync(item.Id,
                            new(wipLease, machine, atfJob, wipRepo, workspace.BaseSha!, ex.Branch, ex.HeadSha,
                                int.Parse(countText, System.Globalization.CultureInfo.InvariantCulture), false, ex.Message,
                                $"{item.Id:D}:{ex.HeadSha}"), ct), ct);
                    }
                    catch (PRFactoryWipRejectedException rejected)
                    {
                        log?.Invoke($"PRFactory work item {item.Id:D} WIP failure report rejected ({rejected.Status}: {rejected.Error}) by {rejected.Endpoint}");
                    }
                    catch (Exception report) when (report is HttpRequestException or InvalidOperationException
                        || report is OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        log?.Invoke($"PRFactory work item {item.Id:D} WIP failure report not delivered: {report.Message}");
                    }
                }
                catch (PRFactoryWipRejectedException ex)
                {
                    // Recorded as rejected for this head by the publisher: no re-report until the head changes.
                    log?.Invoke($"PRFactory work item {item.Id:D} WIP publication rejected ({ex.Status}: {ex.Error}); no receipt, handover disabled; server answered {ex.Endpoint}");
                }
                catch (InvalidOperationException ex)
                {
                    var retry = wipBackoff.Failed(backoffKey, tip, DateTimeOffset.UtcNow);
                    log?.Invoke($"PRFactory work item {item.Id:D} WIP publication deferred; retry in {retry.TotalSeconds:0}s: {ex.Message}");
                }
            }
        }
        allJobs = [.. teams.ManagedMembers(server, item.Id).GroupBy(m => m.Member)
            .Select(g => getJob(g.Last().JobId)!)];
        lead = allJobs.First(j => j.JobId == teams.ManagedMembers(server, item.Id).Last(m => m.Member == "lead").JobId);
        // First, so that no rule below reports a failure for a turn that a drain stopped.
        if (await ContinueDrainedTurnsAsync(item, ct)) { return; }
        // Conflict work is never parked or revived: a broken turn ends the item.
        if (conflict is not null && await EndBrokenConflictWorkAsync(team, item, lead, repo?.Directory, ct))
        {
            return;
        }
        if (conflict is null && accounts is not null && await ResumeParkedAsync(item, allJobs, ct))
        {
            return; // An account-parked member holds completion until it resumes in the same session.
        }
        // A turn that ended unobserved on an idle pane would park the team forever: settle it as interrupted so the item reports failed.
        var settledIdle = false;
        foreach (var unobserved in allJobs.Where(j => j is { Status: JobStatus.NeedsReconciliation, ReasonCode: "interactive_completion_unobserved" }))
        {
            settledIdle |= reconcileIdleInteractive?.Invoke(unobserved) == true;
        }
        if (settledIdle)
        {
            allJobs = [.. allJobs.Select(j => getJob(j.JobId) ?? j)];
            lead = allJobs.First(j => j.JobId == lead.JobId);
        }
        var (revivedOrStopped, holdForRevive) = conflict is null ? await ReviveDeadMembersAsync(item, ct) : (false, false);
        if (holdForRevive)
        {
            return; // A revive is pending (follow-up not yet accepted): never report failure meanwhile.
        }
        if (revivedOrStopped)
        {
            allJobs = [.. teams.ManagedMembers(server, item.Id).GroupBy(m => m.Member)
                .Select(g => getJob(g.Last().JobId)!)];
            lead = allJobs.First(j => j.JobId == teams.ManagedMembers(server, item.Id).Last(m => m.Member == "lead").JobId);
        }
        var waitForManaged = managedMembers.Length > 0 || externalNames.Length == 0;
        if (allJobs.Count != managedMembers.Length + 1 || !externalRepliesDrained || !outputDrained
            // A sandboxed run commits its terminal status before its dispatcher releases the worktree; daemon git refuses there until then.
            || (workspace is { ReadOnly: false } && allJobs.Any(j => j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation))
            // A read-only checkout is checked before the takeover too, and only a released one can be checked strictly.
            || (workspace is { ReadOnly: false } || workspace is not null && waitForManaged) && allJobs.Any(j =>
                (j.WorktreePath ?? j.Cwd) is { } directory && SandboxedWorktrees.IsLive(directory))
            || (waitForManaged
                ? allJobs.Any(j => j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation)
                : teams.ExternalMembers(server, item.Id).Any(e => !e.Closed)))
        {
            return;
        }
        // No turn runs and no sandbox is live: every checkout is checked strictly before ATF takes over the result. A turn that started
        // during the check made it relaxed, so the takeover waits for the next tick.
        if (!await PrepareCheckoutsAsync()) { return; }
        if (waitForManaged && managedMembers.Select(m => m.Name).Prepend("lead").Any(TurnRuns(item.Id))) { return; }

        if (externalNames.Length > 0)
        {
            var externals = teams.ExternalMembers(server, item.Id);
            var open = externals.Where(e => !e.Closed).ToList();
            if (open.Count > 0)
            {
                // Revoke first so no reply can land after the drain; the next tick uploads the rest and closes.
                foreach (var external in open)
                {
                    externalTeam!.RevokeMember(external.TeamId, external.ActualName);
                    teams.MarkExternalClosed(server, item.Id, external.Member);
                }
                return;
            }
        }
        // After revoking: messages still waiting for an unjoined member settle as member_closed next tick.
        // A message that was accepted but whose turn has not started holds the phase as a pending command does.
        if (teams.PendingCommands(server, item.Id).Count > 0 || teams.HasUndeliveredMessage(server, item.Id))
        {
            return;
        }
        if (externalNames.Length > 0)
        {
            var externals = teams.ExternalMembers(server, item.Id);
            externalTeam!.CloseTeam(externals[0].TeamId);
            teams.MarkExternalClosed(server, item.Id);
        }
        if (BlockingWait(item.Id, out var waitFailed) is { } blocking)
        {
            if (waitFailed)
            {
                await FinishAsync(team, item, false, $"human wait {blocking.QuestionId} {blocking.Status}: {blocking.Error}", repo?.Directory, ct);
            }
            return; // A question is open: the answer resumes the saved session before completion.
        }
        // Only a team whose every unfinished turn a daemon restart killed (no stop, no kill, no other failure) is retryable; any
        // other unfinished turn decides the reported error, whatever the member order.
        var killedTurns = teams.ManagedMembers(server, item.Id).Where(m => teams.IsManagedKilled(server, item.Id, m.Member))
            .Select(m => m.JobId).ToHashSet(StringComparer.Ordinal);
        bool RestartRetryable(JobRecord j) => j is { Status: JobStatus.Failed, ReasonCode: DaemonRestartAgentGone } && !killedTurns.Contains(j.JobId);
        // A failed member does not decide the step; the lead does. A member whose agent is gone still does: it did not
        // report an end, so its checkout can hold unfinished work that nobody described.
        var failedNames = FailedMemberNames(item.Id, item);
        var failedJobs = teams.ManagedMembers(server, item.Id).GroupBy(m => m.Member).Where(g => failedNames.Contains(g.Key))
            .Select(g => g.OrderBy(m => m.Turn).Last().JobId).ToHashSet(StringComparer.Ordinal);
        var unfinished = allJobs.Where(j => j.Status != JobStatus.Completed && !failedJobs.Contains(j.JobId))
            .OrderByDescending(j => j.JobId == lead.JobId).ToList();
        var failed = unfinished.FirstOrDefault(j => !RestartRetryable(j)) ?? unfinished.FirstOrDefault();
        var allUnfinished = allJobs.Where(j => j.Status != JobStatus.Completed).ToList();
        var retryable = allUnfinished.Count > 0 && allUnfinished.All(RestartRetryable);
        // Before the merge and again before the publication; a completion that is only repeated is never held.
        var holdable = failed is null && teams.ArtefactDelivery(server, item.Id) is null;
        if (holdable && await UncommittedMembersAsync(item) is { Length: > 0 } held)
        {
            await ReportWaitingAsync(item, held, ct);
            return;
        }
        if (failed is null && workspace is { RepositoryPath: not null, ReadOnly: false } && managedMembers.Length > 0
            && teams.MemberJob(server, item.Id, "lead", FinalizeTurn) is null)
        {
            await IntegrateAndFinalizeAsync(team, item, workspace, lead, MemberFindings(item, managedMembers), ct);
            return;
        }
        if (holdable && workspace is not null && await MergeLateCommitsAsync(team, item, workspace, lead, ct))
        {
            return;
        }
        if (failed is null && failedNames.Count > 0 && conflict is null && lead.Status == JobStatus.Completed
            && !PRFactoryArtefacts.RequiresDocument(item) && string.IsNullOrWhiteSpace(lead.ResultText))
        {
            await FinishAsync(team, item, false, "lead_no_result: the lead completed without a final message", repo?.Directory, ct);
            return;
        }
        var revivedAway = failed is { Status: JobStatus.Cancelled, IdempotencyKey: { } key } && key.StartsWith("prf-revive:", StringComparison.Ordinal);
        string error;
        var agentFailure = false;
        if (failed is { ReasonCode: "agent_rate_limited" })
        {
            error = failed.ReasonCode + ": " + client.Mask(failed.ResultText!);
        }
        else if (revivedAway)
        {
            error = "agent_gone: the agent exited again after one revive";
        }
        else
        {
            error = FailureReason(failed);
            agentFailure = true;
        }
        await FinishAsync(team, item, failed is null || !waitForManaged && lead.Status is JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation,
            error, repo?.Directory, ct,
            lead.ResultText ?? (!waitForManaged ? "External members completed their work; replies are in the agent stream." : null),
            retryable, agentFailure);
    }

    /// <summary>"KEY-1_refinement_lead": agent names allow only letters, digits, '-' and '_' and start with a letter or digit.
    /// A name that had to be cleaned, clipped or given a fallback key is clipped and suffixed with a short hash of the original
    /// (key|phase|member), so distinct inputs stay distinct and the result is always valid.</summary>
    internal static string JobName(PRFactoryWorkItem item, string member)
    {
        static string Clean(string text) => new([.. text.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);
        var originalKey = item.TicketKey ?? "";
        var originalPhase = item.Type ?? "";
        var phase = Clean(originalPhase);
        if (phase.StartsWith("Ticket", StringComparison.Ordinal)) { phase = phase["Ticket".Length..]; }
        var key = Clean(originalKey);
        var altered = key != originalKey || Clean(member) != member || key.Length == 0;
        if (key.Length == 0) { key = item.Id.ToString("N")[..8]; originalKey = item.Id.ToString("N"); }
        var readable = string.Join('_', new[] { key, phase.ToLowerInvariant(), Clean(member) }.Where(p => p.Length > 0));
        if (!altered && readable.Length <= 64 && char.IsAsciiLetterOrDigit(readable[0])) { return readable; }
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{originalKey}|{originalPhase}|{member}")))[..6].ToLowerInvariant();
        var head = readable.TrimStart('-', '_');
        if (head.Length > 57) { head = head[..57]; }
        return head.Length == 0 ? hash : head + "_" + hash;
    }

    // Execution-specific keys carry the durable acceptance identity: stable within one acceptance, new after a
    // release and re-claim, so the re-claimed team gets fresh jobs instead of the old execution's.
    string AcceptanceScope(Guid id) => teams.Get(server, id)?.AtfJobId is { Length: > 0 } atf
        ? ":" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(atf)))[..12]
        : "";

    string SubmissionKey(Guid id, string member)
    {
        var prefix = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(server)))[..12];
        var memberKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(member)))[..12];
        return $"prf:{prefix}:{id:N}:{memberKey}:0{AcceptanceScope(id)}";
    }

    async Task<JobRecord?> SubmitMember(PRFactoryWorkItem item, string member,
        PRFactoryAgentType agent, string? model, PRFactoryEffort? effort, string instruction, string cwd, bool isolated, CancellationToken ct)
    {
        var existingId = teams.MemberJob(server, item.Id, member, 0);
        if (existingId is not null)
        {
            return getJob(existingId) ?? throw new InvalidDataException("Persisted PRFactory job is missing");
        }

        var backend = MapBackend(agent) ?? throw new InvalidDataException($"Unsupported PRFactory backend: {agent}");
        // A team reported as sandboxed never gets a member that would run with full access (a restarted daemon may enforce less).
        if (item.AtfReportedSafetyMode == SafetyMode.Sandboxed && SandboxReason(backend) is { } lost)
        {
            throw new PRFactoryJobSubmissionException($"PRFactory job submit: the team was reported sandboxed but {backend} now runs with full access ({lost})");
        }
        // The same key and exact request resolve a lost local acceptance response to one job.
        var key = SubmissionKey(item.Id, member);
        var result = JobResult.Fail(JobErrors.DaemonUnhealthy);
        await Guard(item.Id, () =>
        {
            result = submit(new SubmitJobRequest(key, instruction, null, false)
            {
                Backend = backend,
                Cwd = cwd,
                // A prepared team workspace is already isolated; never re-pin a second worktree from incidental HEAD.
                Worktree = !isolated && !item.ReadOnly,
                // Every member of the team runs in the mode the claim froze; the daemon decides what it can enforce.
                // A team reported as full access runs full access even when a restarted daemon could now sandbox it.
                SafetyMode = item.AtfReportedSafetyMode == SafetyMode.FullAccess ? SafetyMode.FullAccess : RequestedSafetyMode(item),
                Model = model,
                Effort = effort?.ToString().ToLowerInvariant(),
                UnattendedGit = IsConflictWork(item),
                TargetAgent = JobName(item, member),
                LeadSessionId = leadSessionFor?.Invoke(cwd),
            });
            // The member mapping is part of the admitted effect: a concurrent fence must see it.
            if (result.Error is null) { teams.RecordMember(server, item.Id, member, 0, result.Job!.JobId); }
            return Task.CompletedTask;
        }, ct);
        if (result.Error is JobErrors.QueueFull or JobErrors.StorageBusy or JobErrors.StorageUnavailable or JobErrors.DaemonUnhealthy)
        {
            if (result.Error is JobErrors.StorageUnavailable)
            {
                log?.Invoke($"PRFactory work item {item.Id:D} deferred: job submit for {member} got {result.Error} (database {teams.DatabasePath}); retry on the next tick");
            }
            return null;
        }
        if (result.Error is not null)
        {
            var detail = result.Error is JobErrors.InstructionTooLong or JobErrors.HerdrPromptTooLarge ? $": {result.Detail}" : "";
            throw new PRFactoryJobSubmissionException($"PRFactory job submit: {client.Mask(result.Error)}{detail}");
        }

        var jobId = result.Job!.JobId;
        if (result.Outcome == "accepted")
        {
            onAccepted();
        }

        return getJob(jobId);
    }

    internal const string RevivePrompt = "Your terminal was killed by the OS, not by you. Check the worktree (git status/log) and continue your task where you left off.";

    static readonly string[] DeadAgentReasons = ["interactive_agent_exited", "backend_eof", "backend_not_started"];

    /// <summary>Restart recovery found no live agent for a started turn (it kills a headless agent it marked) and failed the job.</summary>
    internal const string DaemonRestartAgentGone = "daemon_restart_agent_gone";

    /// <summary>Marks a frozen failure that PRFactory may retry; stripped before the failure is reported.</summary>
    const string RetryableFailure = "retryable:";

    /// <summary>A quarantined member whose agent is provably gone (the stop reports NoRecord) is cancelled and resumed once in its
    /// session (follow-up keyed prf-revive:). The intent is persisted before the stop and replayed every tick until the successor is
    /// mapped. A member with any earlier revive in its history, or whose stop closed something live, is left cancelled so the item fails.
    /// A member that a daemon restart failed with <see cref="DaemonRestartAgentGone"/> needs no stop (recovery already proved the agent
    /// gone) and is revived once the same way; the follow-up keeps the session's safety mode, so the claim and its mode stay unchanged.</summary>
    async Task<(bool Changed, bool Hold)> ReviveDeadMembersAsync(PRFactoryWorkItem item, CancellationToken ct)
    {
        var changed = false;
        foreach (var turns in teams.ManagedMembers(server, item.Id).GroupBy(m => m.Member).Select(g => g.OrderBy(m => m.Turn).ToList()))
        {
            var member = turns[0].Member;
            var last = turns[^1];
            var job = getJob(last.JobId);
            if (job is null) { continue; }
            // An operator's KillAgent closed this member: never start it again, even with an intent persisted before the kill.
            if (teams.IsManagedKilled(server, item.Id, member)) { continue; }
            if (job.Status == JobStatus.NeedsReconciliation && DeadAgentReasons.Contains(job.ReasonCode)
                && !turns.Any(t => t.JobId != job.JobId && teams.HasReviveIntent(t.JobId)))
            {
                teams.SetReviveIntent(job.JobId, true);
                var stopped = stopJob?.Invoke(job.JobId);
                if (stopped is null || stopped.Error is not null)
                {
                    teams.SetReviveIntent(job.JobId, false);
                    continue; // Ownership not proven (a pane or marked process may remain): leave it to the operator.
                }
                changed = true;
                if (stopped.Outcome != StopJob.AbsentOutcome)
                {
                    teams.SetReviveIntent(job.JobId, false);
                    log?.Invoke($"PRFactory work item {item.Id:D} member {member} agent was live ({job.ReasonCode}); stopped, reporting failure");
                    continue;
                }
                job = getJob(job.JobId)!;
            }
            else if (job.Status == JobStatus.NeedsReconciliation && DeadAgentReasons.Contains(job.ReasonCode))
            {
                changed |= stopJob?.Invoke(job.JobId) is { Error: null }; // Revive already used for this member: let the gate fail it.
                log?.Invoke($"PRFactory work item {item.Id:D} member {member} agent gone ({job.ReasonCode}); reporting failure");
                continue;
            }
            var restartKilled = job is { Status: JobStatus.Failed, ReasonCode: DaemonRestartAgentGone };
            if (restartKilled && !teams.HasReviveIntent(job.JobId) && !teams.ReviveRefused(job.JobId)
                && !turns.Any(t => t.JobId != job.JobId && teams.HasReviveIntent(t.JobId)))
            {
                teams.SetReviveIntent(job.JobId, true);
            }
            // A durable refusal wins over an intent that survived a crash between the two writes.
            if (!(job.Status == JobStatus.Cancelled || restartKilled) || !teams.HasReviveIntent(job.JobId) || teams.ReviveRefused(job.JobId)) { continue; }
            var revived = JobResult.Fail(JobErrors.DaemonUnhealthy);
            await Guard(item.Id, () =>
            {
                revived = followUp?.Invoke(new FollowUpRequest(job.JobId, RevivePrompt,
                    "prf-revive:" + job.JobId)) ?? JobResult.Fail(JobErrors.DaemonUnhealthy);
                if (revived.Error is null)
                {
                    teams.RecordMember(server, item.Id, member, last.Turn + 1, revived.Job!.JobId);
                }
                return Task.CompletedTask;
            }, ct);
            if (revived.Error is JobErrors.StorageBusy or JobErrors.StorageUnavailable or JobErrors.DaemonUnhealthy) { return (changed, true); }
            changed = true;
            if (revived.Error is null)
            {
                log?.Invoke($"PRFactory work item {item.Id:D} member {member} agent gone; revived once");
                onAccepted();
            }
            else
            {
                if (restartKilled) { teams.RefuseRevive(job.JobId); }
                else { teams.SetReviveIntent(job.JobId, false); }
                log?.Invoke($"PRFactory work item {item.Id:D} member {member} agent gone; reporting failure (revive refused: {revived.Error})");
            }
        }
        return (changed, false);
    }

    /// <summary>Resumes due parks as a same-session follow-up; returns true while any member park is open.</summary>
    async Task<bool> ResumeParkedAsync(PRFactoryWorkItem item, IReadOnlyList<JobRecord> latest, CancellationToken ct)
    {
        // A crash can follow the new member mapping but precede the park receipt. The
        // old turn is no longer in 'latest', so reconcile its fixed-key successor first.
        var turns = teams.ManagedMembers(server, item.Id).Select(m => getJob(m.JobId)).OfType<JobRecord>().ToList();
        foreach (var turn in turns.Where(t => t.ParentJobId is not null && t.IdempotencyKey == "prf-resume:" + t.ParentJobId))
        {
            if (accounts!.Park(turn.ParentJobId!)?.State == "resuming") { accounts.ResumeRecorded(turn.ParentJobId!); }
        }
        var held = false;
        foreach (var job in latest)
        {
            if (accounts!.Park(job.JobId) is not { State: not "resumed", SessionId: not null } park)
            {
                continue;
            }
            held = true;
            if (park.State == "parked" && !accounts.TryBeginResume(park, DateTimeOffset.UtcNow))
            {
                continue; // Not yet reset (or unknown reset awaiting explicit recovery).
            }
            var member = teams.ManagedMembers(server, item.Id).Last(m => m.JobId == job.JobId);
            var resumed = JobResult.Fail(JobErrors.DaemonUnhealthy);
            // A fixed key makes a crash between acceptance and ResumeRecorded resolve to the same turn.
            // No Defer: a park is recorded after its turn ended, and parent_not_ready retries via RetryResume.
            await Guard(item.Id, () =>
            {
                resumed = followUp?.Invoke(new FollowUpRequest(job.JobId,
                    "The account usage limit has reset. Continue the task exactly where you left off.", "prf-resume:" + job.JobId))
                    ?? JobResult.Fail(JobErrors.DaemonUnhealthy);
                if (resumed.Error is null && !teams.ManagedMembers(server, item.Id).Any(m => m.JobId == resumed.Job!.JobId))
                {
                    teams.RecordMember(server, item.Id, member.Member,
                        teams.ManagedMembers(server, item.Id).Where(m => m.Member == member.Member).Max(m => m.Turn) + 1, resumed.Job!.JobId);
                }
                return Task.CompletedTask;
            }, ct);
            if (resumed.Error is null)
            {
                accounts.ResumeRecorded(job.JobId);
                onAccepted();
            }
            else
            {
                accounts.RetryResume(job.JobId);
            }
        }
        return held;
    }

    async Task<PublicationReceipt?> PublishAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item, WorkspaceSnapshot? workspace,
        CancellationToken ct, string? replaceUpTo = null)
    {
        if (publications is null || workspace is not
            {
                RepositoryId: { } repositoryId, Remote: { } remote, InternalBranch: { } internalBranch,
                PublishBranch: { } publishBranch, BaseSha: { } baseSha
            })
        {
            return null; // Scratch or unconfigured: nothing to publish, never an invented repository.
        }
        var request = new PublicationRequest($"{server}|{item.Id:D}|{repositoryId}", server, item.Id, item.LeaseToken ?? Guid.Empty,
            team.MachineId?.ToString("D") ?? "legacy", team.AtfJobId ?? "legacy", repositoryId, workspace.Key, workspace.LeadPath,
            remote, internalBranch, publishBranch, baseSha, item.Type ?? "", workspace.ReadOnly || item.ReadOnly,
            string.Equals(item.TicketSource, "ProjectInit", StringComparison.OrdinalIgnoreCase), item.TicketArtefactFolder, replaceUpTo);
        if (!BranchPublisher.ShouldPublish(request))
        {
            return null;
        }
        using var publisher = new BranchPublisher(publications, async (id, effect, token) =>
        {
            if (authority is null)
            {
                await effect();
                return true;
            }
            // Unconfirmed authority defers (retried next tick), it never fails the phase.
            return await authority.RunAsync(id, effect, token) ? true : throw new PRFactoryFencedException(id);
        }, checkpoints);
        return await publisher.PublishAsync(request, ct);
    }

    async Task<(PublicationReceipt? Primary, List<PRFactoryRepositoryFreshnessRequest> Results)> PublishSetAsync(
        PRFactoryTeamRecord team, PRFactoryWorkItem item, RepositorySetSnapshot set, CancellationToken ct)
    {
        if (publications is null || item.LeaseToken is not Guid lease)
        {
            throw new InvalidOperationException("Multi-repository publication store or lease missing.");
        }
        using var publisher = new BranchPublisher(publications, async (id, effect, token) =>
        {
            if (authority is null) { await effect(); return true; }
            return await authority.RunAsync(id, effect, token) ? true : throw new PRFactoryFencedException(id);
        });
        var requests = new List<(RepositorySetMember Entry, WorkspaceSnapshot Workspace, PublicationRequest Request)>();
        foreach (var entry in set.Members)
        {
            var workspace = workspaces!.Get(entry.WorkspaceKey)!;
            var request = new PublicationRequest($"{server}|{item.Id:D}|{entry.Id}", server, item.Id, lease,
                team.MachineId?.ToString("D") ?? "legacy", team.AtfJobId ?? "legacy", entry.Id,
                workspace.Key, workspace.LeadPath, entry.Remote, workspace.InternalBranch!, workspace.PublishBranch!,
                workspace.BaseSha!, item.Type ?? "", entry.ReadOnly, string.Equals(item.TicketSource, "ProjectInit", StringComparison.OrdinalIgnoreCase),
                item.TicketArtefactFolder);
            requests.Add((entry, workspace, request));
        }
        // All intended heads are frozen durably before the first remote mutation.
        foreach (var (entry, workspace, request) in requests)
        {
            // A read-only checkout may start from a continuation branch; only changes after that start count.
            if (entry.ReadOnly && (JobWorktree.Head(workspace.LeadPath) != workspace.StartingSha
                || (await TeamWorkspace.Git(workspace.LeadPath, "status", "--porcelain", "--untracked-files=all")).Length != 0))
            {
                throw new InvalidOperationException($"Read-only repository {entry.Name} changed; local output retained.");
            }
            await publisher.FreezeAsync(request, ct);
        }
        var results = new List<PRFactoryRepositoryFreshnessRequest>();
        PublicationReceipt? primary = null;
        foreach (var (entry, workspace, request) in requests)
        {
            var head = JobWorktree.Head(workspace.LeadPath)!;
            var writable = BranchPublisher.ShouldPublish(request);
            var changed = head != workspace.BaseSha;
            var state = !writable || !changed ? 1 : 2; // Skipped or Pushed.
            var reason = !writable ? "read-only repository" : !changed ? "unchanged repository" : null;
            PublicationReceipt? receipt = null;
            if (state == 2)
            {
                try { receipt = await publisher.PublishAsync(request, ct); }
                catch (InvalidOperationException ex)
                {
                    var failed = new PRFactoryRepositoryFreshnessRequest(lease, Guid.Parse(entry.Id), workspace.BaseSha!,
                        request.PublishBranch, head, 3, ex.Message, workspace.BaseBranch!, workspace.BaseSha!, 0, 0);
                    await Guard(item.Id, () => client.ReportFreshnessAsync(item.Id, failed, ct), ct);
                    throw new HttpRequestException($"Repository {entry.Name} push unresolved; retry after remote evidence.", ex);
                }
            }
            var outcome = new PRFactoryRepositoryFreshnessRequest(lease, Guid.Parse(entry.Id), workspace.BaseSha!,
                request.PublishBranch, state == 2 ? head : null, state, reason, workspace.BaseBranch!, workspace.BaseSha!, 0, 0);
            await Guard(item.Id, () => client.ReportFreshnessAsync(item.Id, outcome, ct), ct);
            results.Add(outcome);
            if (entry.WorkspaceKey == set.WorkspaceKey) { primary = receipt; }
        }
        if (results.Count != set.Members.Length || results.Any(r => r.PushState is not (1 or 2)))
        {
            throw new InvalidOperationException("Every repository must have a successful or skipped result before completion.");
        }
        return (primary, results);
    }

    string WorkspaceKey(Guid id) => $"{server}|{id:D}";

    // Only single-repository implementation work publishes an earlier commit; everything else starts as usual.
    bool IsPublishRetry(PRFactoryWorkItem item) => item is { PublishFromWorkItemId: { } source, RepositoryId: not null, Type: "Implementation", ReadOnly: false }
        && source != Guid.Empty && source != item.Id && publications is not null && workspaceRoot is not null
        && !PRFactoryRepositorySet.HasSecondaries(item);

    // True only when the work is complete and origin is gone or names another remote, so publication must fail.
    async Task<bool> FinishedButRedirectedAsync(PRFactoryWorkItem item, int managedMembers)
    {
        var jobs = teams.ManagedMembers(server, item.Id).GroupBy(m => m.Member).Select(g => (g.Key, Job: getJob(g.Last().JobId))).ToArray();
        if (jobs.Length != managedMembers + 1
            || jobs.Any(j => j.Job is null || j.Job.Status != JobStatus.Completed && !IsFailedMember(item.Id, j.Key, j.Job))
            || managedMembers > 0 && teams.MemberJob(server, item.Id, "lead", FinalizeTurn) is null
            || workspaces?.Get(WorkspaceKey(item.Id)) is not { RepositoryPath: { } repository, Remote: { } remote, ReadOnly: false })
        {
            return false;
        }
        try { return await TeamWorkspace.OriginAsync(repository) != remote; }
        catch (InvalidOperationException) { return true; } // No origin. Publication makes the same branch and cleanliness checks.
    }

    PublicationReceipt? PublicationOf(Guid workItemId, Guid repositoryId) => publications?.Get($"{server}|{workItemId:D}|{repositoryId:D}");

    /// <summary>Pushes the commit that the source work item froze. A null receipt means that the commit is provably gone.</summary>
    async Task<(PublicationReceipt? Receipt, string? Lead)> PublishRetainedAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item,
        string repository, CancellationToken ct)
    {
        var repositoryId = item.RepositoryId!.Value;
        // The own row exists after a restart; its checkout and frozen head stay authoritative.
        var row = (PublicationOf(item.Id, repositoryId) ?? PublicationOf(item.PublishFromWorkItemId!.Value, repositoryId))?.Intent;
        if (row is null) { return (null, null); }
        if (!Directory.Exists(workspaceRoot))
        {
            throw new InvalidOperationException($"Workspace root {workspaceRoot} is not available.");
        }
        if (!await RetainedCommit.ExistsAsync(repository, row.HeadSha, ct)) { return (null, null); }
        var lead = "";
        await Guard(item.Id, async () => lead = await RetainedCommit.CheckoutAsync(repository, row.LeadPath,
            Path.Combine(workspaceRoot!, $"publish-{item.Id:D}", "lead"), $"atf/publish/{item.Id:N}", row.HeadSha, ct), ct);
        var request = new PublicationRequest($"{server}|{item.Id:D}|{repositoryId:D}", server, item.Id, item.LeaseToken ?? Guid.Empty,
            team.MachineId?.ToString("D") ?? "legacy", team.AtfJobId ?? "legacy", repositoryId.ToString("D"), WorkspaceKey(item.Id),
            lead, row.Remote, row.InternalBranch, row.PublishBranch, row.BaseSha, item.Type!,
            ProjectInit: string.Equals(item.TicketSource, "ProjectInit", StringComparison.OrdinalIgnoreCase));
        using var publisher = new BranchPublisher(publications!, async (id, effect, token) =>
        {
            if (authority is null) { await effect(); return true; }
            return await authority.RunAsync(id, effect, token) ? true : throw new PRFactoryFencedException(id);
        }, checkpoints);
        return (await publisher.PublishRetainedAsync(request, row.HeadSha, ct), lead);
    }

    /// <summary>False when the phase publishes no branch: nothing to hand over, the caller proceeds normally.</summary>
    async Task<bool> HandleHandoverAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item,
        WorkspaceSnapshot? workspace, PRFactoryHandoverRequest request, CancellationToken ct)
    {
        if (!BranchPublisher.ShouldPublish((workspace?.ReadOnly ?? false) || item.ReadOnly,
            string.Equals(item.TicketSource, "ProjectInit", StringComparison.OrdinalIgnoreCase), item.Type))
        {
            return false;
        }
        if (workspace is not { RepositoryPath: not null, ReadOnly: false } || handovers is null
            || item.LeaseToken is not Guid lease || item.RepositoryId is not Guid repository
            || team.MachineId is not Guid machine || team.AtfJobId is not { Length: > 0 } atfJob)
        {
            log?.Invoke($"PRFactory work item {item.Id:D} handover deferred: repository workspace unavailable");
            return true;
        }
        bool Quiescent() => teams.MemberJobs(server, item.Id).All(id => getJob(id)?.Status is not
                (JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation))
            && teams.ExternalMembers(server, item.Id).All(member => member.Closed);
        if (!Quiescent())
        {
            if (teams.MemberJobs(server, item.Id).Select(getJob).FirstOrDefault(j => j?.Status == JobStatus.NeedsReconciliation) is { } stuck)
            {
                await HeldOnceAsync(item, request.RequestId, $"lead needs reconciliation ({stuck.ReasonCode})", ct);
            }
            return true; // Let active turns reach a terminal state; never interrupt dirty buffers.
        }
        if (PRFactoryRepositorySet.HasSecondaries(item))
        {
            // Only the primary lead is published and released; secondary checkouts would be left behind.
            await HeldOnceAsync(item, request.RequestId, "multi-repository handover is unsupported", ct);
            return true;
        }

        try
        {
            var (leadDirty, leadDocuments) = await PRFactoryHandover.InspectAsync(workspace.LeadPath, item.TicketArtefactFolder);
            var childDirty = false;
            foreach (var member in workspace.Members)
            {
                childDirty |= (await PRFactoryHandover.InspectAsync(member.Path, null)).Dirty.Length != 0;
            }
            if (leadDirty.Length != 0 || childDirty)
            {
                throw new InvalidOperationException("Uncommitted work remains; handover held.");
            }
            await UploadDocumentsAsync(item, workspace.LeadPath, leadDocuments, ct);
            var coordinator = await PublishAndReleaseAsync(item, workspace, lease, repository, machine, atfJob,
                request.RequestId, request.Reason, Quiescent, ct);
            heldReasons.TryRemove((server, item.Id), out _);
            try
            {
                await coordinator.CleanupReleasedAsync(workspace, Quiescent, TimeSpan.Zero);
            }
            catch (InvalidOperationException ex)
            {
                log?.Invoke($"PRFactory work item {item.Id:D} released; cleanup retained workspace: {ex.Message}");
            }
        }
        catch (Exception ex) when (ex is PRFactoryWipRejectedException or WipPushException)
        {
            // No receipt means no release, and the team is quiescent: holding would wedge the phase forever
            // (e.g. 422 remote_unverifiable). Say why once, then let the caller finish or fail the phase normally.
            await HeldOnceAsync(item, request.RequestId, $"{ex.Message}; release impossible, finishing the phase without handover", ct);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            await HeldOnceAsync(item, request.RequestId, ex.Message, ct, (ex as PRFactoryReleaseRefusedException)?.Refusal);
        }
        return true;
    }

    /// <summary>Publishes the WIP branch, releases the ticket to the server and finishes the local team.</summary>
    async Task<PRFactoryHandover> PublishAndReleaseAsync(PRFactoryWorkItem item, WorkspaceSnapshot workspace, Guid lease,
        Guid repository, Guid machine, string atfJob, string publication, string reason, Func<bool> quiescent, CancellationToken ct,
        Action? beforeRelease = null)
    {
        var publisher = new WipPublisher(handovers!, async (id, effect, token) =>
        {
            await Guard(id, effect, token);
            return true;
        });
        var branch = WipPublisher.BranchName(Environment.MachineName,
            item.TicketKey ?? throw new InvalidOperationException("WIP ticket key missing."));
        await publisher.PublishAsync(item.Id, workspace, branch, async (wipBranch, head) =>
        {
            var count = await TeamWorkspace.Git(workspace.LeadPath, "rev-list", "--count", workspace.BaseSha + ".." + head);
            var report = new PRFactoryWipReport(lease, machine, atfJob, repository, workspace.BaseSha!,
                wipBranch, head, int.Parse(count, System.Globalization.CultureInfo.InvariantCulture),
                true, null, $"{item.Id:D}:{head}:{publication}");
            string? receipt = null;
            await Guard(item.Id, async () => receipt = await client.ReportWipAsync(item.Id, report, ct), ct);
            return receipt!;
        }, allowRewrite: handovers!.Refresh(workspace.Key)?.Action == "Rebased", forceReport: true, ct: ct);

        beforeRelease?.Invoke();
        var coordinator = new PRFactoryHandover(client, handovers!, async (id, effect, token) =>
        {
            await Guard(id, effect, token);
            return true;
        });
        await coordinator.ReleaseAsync(item, workspace, machine, atfJob, reason, quiescent, ct,
            documents => UploadDocumentsAsync(item, workspace.LeadPath, documents, ct),
            publication == DrainTag ? ":" + DrainTag : "");
        await Observe(item.Id, "revoked", "handover_released", ct);
        FinishTeam(item.Id, "completed");
        return coordinator;
    }

    /// <summary>Upload ticket documents that are not committed, so the receiving machine and the server have them before release.</summary>
    async Task UploadDocumentsAsync(PRFactoryWorkItem item, string leadPath, string[] documents, CancellationToken ct)
    {
        if (documents.Length == 0) { return; }
        var files = new List<PRFactoryArtefactFile>();
        long total = 0;
        foreach (var relative in documents.Order(StringComparer.Ordinal))
        {
            var full = Path.Combine(leadPath, relative);
            var info = new FileInfo(full);
            if (info.LinkTarget is not null || (total += info.Length) > PRFactoryArtefacts.MaxUploadBytes)
            {
                throw new InvalidOperationException($"Ticket document {relative} cannot be preserved for handover.");
            }
            files.Add(new(info.Name, await File.ReadAllTextAsync(full, ct), PRFactoryArtefacts.Kind(info.Name, item.Type)));
        }
        try
        {
            await Guard(item.Id, () => client.UploadArtefactPayloadAsync(item.Id,
                JsonSerializer.Serialize(new PRFactoryArtefactRequest(files, item.LeaseToken), PRFactoryWorkItemJson.Default.PRFactoryArtefactRequest), ct), ct);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("Server rejected ticket documents: " + ex.Message);
        }
    }

    // Daemon-lived: the adapter is rebuilt every heartbeat, and a held request must not repost its notice each time.
    // Only the latest notice per work item is kept, and it is dropped once the request is gone, so this stays bounded by active holds.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, Guid), (string RequestId, string Reason)> heldReasons = [];

    // Daemon-lived for the same reason: a WIP push that keeps failing backs off up to 5 minutes instead of every heartbeat.
    static readonly WipBackoff wipBackoff = new(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5));
    static readonly WipBackoff refreshBackoff = new(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5));

    internal static bool HasHeldNotice(string server, Guid itemId) => heldReasons.ContainsKey((server, itemId));

    /// <summary>Log a held handover reason and show it on the agent stream once per request and reason; retried until delivered.</summary>
    async Task HeldOnceAsync(PRFactoryWorkItem item, string requestId, string reason, CancellationToken ct, string? answer = null)
    {
        var key = (server, item.Id);
        if (heldReasons.TryGetValue(key, out var last) && last == (requestId, reason)) { return; }
        log?.Invoke($"PRFactory work item {item.Id:D} handover held: {reason}{(answer is null ? "" : " Server answered " + answer)}");
        try
        {
            var seq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await Guard(item.Id, async () => await client.UploadStreamAsync(item.Id, new PRFactoryStreamBatch(item.LeaseToken,
                $"handover-held:{item.Id:N}:{seq}",
                [new("member", item.Id.ToString("D"), "handover", "atf", "Waiting", item.RepositoryId, "lead")],
                [new("handover", seq, DateTimeOffset.UtcNow, "Record", "Handover held: " + reason, "handover-held")]), ct), ct);
            heldReasons[key] = (requestId, reason);
        }
        catch (Exception ex) when (ex is HttpRequestException or PRFactoryStreamRejectedException)
        {
            log?.Invoke($"PRFactory work item {item.Id:D} handover held notice not delivered: {ex.Message}");
        }
    }

    /// <summary>A turn runs when any job of the member does: a queued follow-up must not hide the turn before it.</summary>
    Func<string, bool> TurnRuns(Guid id) => member => teams.ManagedMembers(server, id).Where(m => m.Member == member)
        .Any(m => getJob(m.JobId)?.Status is JobStatus.Running or JobStatus.NeedsReconciliation);

    async Task<WorkspaceSnapshot> PrepareWorkspaceAsync(PRFactoryWorkItem item, RepositoryMapping? repo,
        PRFactoryTeamMember[] members, bool baseWip, ConflictStart? conflict, CancellationToken ct)
    {
        var handover = item.HandoverReleaseId is not null || item.HandoverRepositoryId is not null
            || item.HandoverBaseCommitSha is not null;
        if (handover && (!baseWip || string.IsNullOrWhiteSpace(item.HandoverReleaseId)
            || item.HandoverRepositoryId != item.RepositoryId
            || item.HandoverBaseCommitSha is not { } handoverBase || !JobWorktree.IsCommitSha(handoverBase)
            || item.StartCommitSha is not { } handoverSha || !JobWorktree.IsCommitSha(handoverSha)
            || item.StartFromBranch is not { } branch || !branch.StartsWith("wip/", StringComparison.Ordinal)
            || item.Continuation is not null))
        {
            throw new InvalidOperationException("Handover release and repository snapshot are incomplete or mismatched.");
        }
        var key = WorkspaceKey(item.Id);
        var names = members.Select(m => m.Name).ToArray();
        var root = workspaceRoot ?? throw new InvalidOperationException("Workspace root is not configured.");
        if (workspaces!.Get(key) is { } saved)
        {
            if (handover && (saved.RepositoryId != item.HandoverRepositoryId!.Value.ToString("D")
                || saved.StartingSha != item.StartCommitSha))
            {
                throw new InvalidOperationException("Saved workspace differs from the handover release.");
            }
            // An agent can leave a rebase open or amend its start commit: do not check its checkout again.
            if (conflict is not null && teams.MemberJob(server, item.Id, "lead", 0) is not null && Directory.Exists(saved.LeadPath))
            {
                return saved;
            }
            // Recorded choices are immutable; recovery only re-materializes the owned checkouts.
            return await workspaces.PrepareAsync(new WorkspaceRequest(key, root, saved.RepositoryId, saved.RepositoryPath,
                saved.Remote, saved.BaseBranch, saved.PublishBranch, saved.ReadOnly, names, TurnRuns: TurnRuns(item.Id)));
        }
        ct.ThrowIfCancellationRequested();
        if (item.RepositoryId is null)
        {
            return await workspaces.PrepareAsync(new WorkspaceRequest(key, root, null, null, null, null, null,
                item.ReadOnly, names));
        }
        if (repo is null) { throw new InvalidOperationException("Repository mapping missing."); }
        if (conflict is not null)
        {
            var baseBranch = conflict.BaseBranch ?? item.BaseBranch ?? repo.BaseBranch ?? await TeamWorkspace.DefaultBranchAsync(repo.Directory);
            return await workspaces.PrepareAsync(new WorkspaceRequest(key, root, item.RepositoryId.Value.ToString("D"), repo.Directory,
                repo.Remote ?? await TeamWorkspace.OriginAsync(repo.Directory), baseBranch,
                // A project-init ticket too: a resolution never goes to the branch of the ticket.
                item.PublishBranch is { Length: > 0 } own ? own.Trim() : $"prfactory/{item.Id}", item.ReadOnly, names,
                PriorBranch: conflict.Continuation.Branch, PriorSha: conflict.Continuation.CommitSha,
                ExpectedBaseSha: conflict.BaseSha, RequiredCommits: conflict.RequiredCommits(baseBranch)));
        }
        var projectInit = string.Equals(item.TicketSource, "ProjectInit", StringComparison.OrdinalIgnoreCase);
        // Same naming as PRFactory's InitBranchNaming when an older server omits PublishBranch.
        var publish = item.PublishBranch is { Length: > 0 } explicitBranch ? explicitBranch.Trim()
            : projectInit && item.TicketKey is { Length: > 0 } ticketKey ? $"init/{ticketKey.Trim()}" : $"prfactory/{item.Id}";
        // Older servers send ProjectInit's own publish branch without a SHA; resume it as before.
        var startFrom = projectInit && item.StartFromBranch == publish && item.StartCommitSha is null ? null : item.StartFromBranch;
        return await workspaces.PrepareAsync(new WorkspaceRequest(key, root, item.RepositoryId.Value.ToString("D"), repo.Directory,
            repo.Remote ?? await TeamWorkspace.OriginAsync(repo.Directory),
            item.BaseSnapshot?.Branch ?? item.BaseBranch ?? repo.BaseBranch ?? await TeamWorkspace.DefaultBranchAsync(repo.Directory),
            publish, item.ReadOnly, names, PriorBranch: item.Continuation?.Branch,
            PriorSha: item.Continuation?.CommitSha, StartFromBranch: startFrom,
            StartCommitSha: item.StartCommitSha, ProjectInit: projectInit,
            ExpectedBaseSha: item.BaseSnapshot?.CommitSha, ExactWipTip: baseWip,
            BaseFromItem: item.BaseSnapshot is null && item.BaseBranch is not null));
    }

    /// <summary>Children are quiescent and succeeded: integrate their commits, stage their documents, then one lead pass.</summary>
    async Task IntegrateAndFinalizeAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item, WorkspaceSnapshot workspace,
        JobRecord lead, string findings, CancellationToken ct)
    {
        var failed = FailedMembers(item.Id, item);
        var skip = failed.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        try
        {
            await Guard(item.Id, () => workspaces!.IntegrateChildrenAsync(workspace, item.TicketArtefactFolder, skip), ct);
            if (repositorySets?.Get(workspace.Key) is { } set)
            {
                foreach (var entry in set.Members.Skip(1).Where(e => !e.ReadOnly))
                {
                    await Guard(item.Id, () => workspaces!.IntegrateChildrenAsync(workspaces.Get(entry.WorkspaceKey)!,
                        item.TicketArtefactFolder, skip), ct);
                }
            }
            foreach (var member in workspace.Members.Where(m => !skip.Contains(m.Name)))
            {
                var folder = string.IsNullOrWhiteSpace(item.TicketArtefactFolder) ? null : Path.Combine(member.Path, item.TicketArtefactFolder);
                if (folder is null || !Directory.Exists(folder)) { continue; }
                var documents = Directory.EnumerateFiles(folder)
                    .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".md" or ".html" or ".json")
                    .Select(f => Path.GetRelativePath(member.Path, f)).Order(StringComparer.Ordinal).ToArray();
                workspaces!.GatherDocuments(workspace, member.Order, documents);
            }
        }
        catch (WorkspaceConflictException ex)
        {
            await FinishAsync(team, item, false, $"child integration conflict in {string.Join(", ", ex.Files)}; resolve manually", workspace.LeadPath, ct);
            return;
        }
        catch (InvalidOperationException ex)
        {
            await FinishAsync(team, item, false, $"child integration failed: {ex.Message}", workspace.LeadPath, ct);
            return;
        }
        var integrated = failed.Count == 0 ? [] : WritableRepositories(item)
            .SelectMany(r => r.Members.Where(m => workspaces!.Integration(r.Key, m.Order) is { Applied: true } row
                && row.ChildHead != r.StartingSha).Select(m => m.Name))
            .Distinct().ToArray();
        var opening = failed.Count == 0
            ? "All team members finished and their commits are now integrated into your branch. Their documents are staged"
            : "Not all team members completed. Failed: "
                + string.Join("; ", failed.Select(m => $"{m.Name} (role {m.Role}): {GitReason.Bound(m.Reason, MaxReasonChars)}")) + ". "
                + (integrated.Length == 0 ? "No commits of team members were integrated into your branch. "
                    : $"The commits of these members are now integrated into your branch: {string.Join(", ", integrated)}. ")
                + "Do not merge the retained work of a failed member. The documents of the completed members are staged";
        var instruction = opening + $" (read-only copies) under {workspace.StagingPath}. Review and test the integrated code, "
            + "choose the canonical phase documents in the ticket folder, and commit every intended change before ending your turn."
            // The final message of this turn replaces the document that the lead returned in its first turn.
            + (item.Type == "Discovery" ? " Then return the complete, revised document of this step as your final message, in the format "
                + "that the original task asks for, also if nothing changed. Return only the document, with no report about this turn." : "")
            + findings;
        var result = JobResult.Fail(JobErrors.DaemonUnhealthy);
        await Guard(item.Id, () =>
        {
            // No Defer: finalization starts only after every turn, the lead's included, has completed.
            result = followUp?.Invoke(new FollowUpRequest(lead.JobId, instruction, $"prf-finalize:{item.Id:N}{AcceptanceScope(item.Id)}"))
                ?? JobResult.Fail(JobErrors.DaemonUnhealthy);
            if (result.Error is null) { teams.RecordMember(server, item.Id, "lead", FinalizeTurn, result.Job!.JobId); }
            return Task.CompletedTask;
        }, ct);
        if (result.Error is null)
        {
            onAccepted();
        }
        else if (result.Error is not (JobErrors.QueueFull or JobErrors.StorageBusy or JobErrors.StorageUnavailable or JobErrors.DaemonUnhealthy))
        {
            await FinishAsync(team, item, false, $"lead finalization could not resume: {result.Error}", workspace.LeadPath, ct);
        }
    }

    const int MaxFindingChars = 4000;

    /// <summary>Each managed member's result text, capped and labeled, for the lead's finalize pass.</summary>
    string MemberFindings(PRFactoryWorkItem item, PRFactoryTeamMember[] members)
    {
        var text = new System.Text.StringBuilder();
        var recorded = teams.ManagedMembers(server, item.Id);
        var failed = FailedMemberNames(item.Id, item);
        foreach (var member in members.Where(m => !failed.Contains(m.Name)))
        {
            // Latest recorded turn: a revived or followed-up member's findings come from its current job.
            var latest = recorded.Where(m => m.Member == member.Name).MaxBy(m => m.Turn);
            var result = latest is null ? null : getJob(latest.JobId)?.ResultText;
            if (string.IsNullOrWhiteSpace(result)) { continue; }
            result = result.Trim();
            if (result.Length > MaxFindingChars) { result = result[..MaxFindingChars] + " [truncated]"; }
            text.Append($"\n\nFindings from {member.Name} (role {member.Role}):\n{result}");
        }
        return text.ToString();
    }

    async Task<bool> AdvanceExternalAsync(PRFactoryWorkItem item, string[] names, CancellationToken ct)
    {
        var actor = externalTeam!;
        var owner = "prfactory:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{server}|{item.RepositoryId:D}|{item.Id:D}")));
        var existing = teams.ExternalMembers(server, item.Id);
        var teamId = existing.Count > 0 ? existing[0].TeamId : string.Empty;
        if (teamId.Length == 0)
        {
            await Guard(item.Id, () =>
            {
                teamId = actor.CreateActorTeam(owner) ?? throw new InvalidDataException("Cannot create PRFactory actor team");
                return Task.CompletedTask;
            }, ct);
        }
        foreach (var name in names)
        {
            var external = teams.External(server, item.Id, name);
            if (external is null)
            {
                await Guard(item.Id, () =>
                {
                    var ticket = actor.CreateTicketForTeam(teamId, name, $"PRFactory work item {item.Id:D}").Ticket
                        ?? throw new InvalidDataException("Cannot create external join ticket");
                    teams.RecordExternal(server, item.Id, name, ticket.Name, teamId, ticket.Token, ticket.ExpiresAt);
                    return Task.CompletedTask;
                }, ct);
                external = teams.External(server, item.Id, name)!;
            }
            if (!external.Closed)
            {
                await Guard(item.Id, () =>
                {
                    if (actor.RenewExpiredTicket(external.TeamId, external.ActualName) is { } renewed)
                    {
                        // An unjoined ticket expired; the fresh one appears in the private status snapshot.
                        teams.RenewExternal(server, item.Id, name, renewed.Token, renewed.ExpiresAt);
                    }
                    return Task.CompletedTask;
                }, ct);
            }
            if (!external.TicketUploaded && !external.Closed)
            {
                // The ticket is a bearer secret; everyone in the tenant can read the agent stream,
                // so publish only a notice. The owner reads the prompt via `atf prfactory status`.
                PRFactoryStreamResponse response = null!;
                await Guard(item.Id, async () => response = await client.UploadStreamAsync(item.Id, new PRFactoryStreamBatch(item.LeaseToken,
                    $"join:{item.Id:N}:{name}",
                    [new("member", teamId, name, "external", "Waiting", item.RepositoryId, "lead")],
                    [new(name, 1, DateTimeOffset.UtcNow, "Record",
                        $"External member {name} is waiting to join. On the connected machine run `atf prfactory status` for the private join prompt.",
                        "join-notice")]), ct), ct);
                if (!response.AcceptedThroughSeq.TryGetValue(name, out var seq) || seq < 1)
                {
                    throw new HttpRequestException("PRFactory did not acknowledge join ticket line");
                }

                teams.MarkTicketUploaded(server, item.Id, name);
            }
        }

        var externals = teams.ExternalMembers(server, item.Id);
        foreach (var external in externals.Where(e => !e.Closed && actor.HasLeft(e.TeamId, e.ActualName)))
        {
            teams.MarkExternalClosed(server, item.Id, external.Member);
        }

        // Catch-up for replies sent before the lead job's MCP session existed; later replies relay on send.
        actor.RelayToLinkedLead(teamId);
        var cursor = externals.Min(e => e.ReplySeq);
        var inbox = actor.ReadTeam(teamId, cursor, 50).Inbox;
        if (inbox is null && externals.All(e => e.Closed))
        {
            return true; // The team closed after its last upload; retry remote completion.
        }
        if (inbox is null)
        {
            throw new InvalidDataException("PRFactory actor team is unavailable");
        }
        var lines = inbox.Messages
            .Where(m => externals.Any(e => e.ActualName == m.From))
            .Select(m => new PRFactoryStreamLine(externals.First(e => e.ActualName == m.From).Member,
                m.Seq + 1, DateTimeOffset.Parse(m.CreatedAt), "Record", OutputText.CleanText(m.Text), "external-reply"))
            .ToList();
        if (lines.Count > 0)
        {
            PRFactoryStreamResponse response = null!;
            await Guard(item.Id, async () => response = await client.UploadStreamAsync(item.Id, new PRFactoryStreamBatch(item.LeaseToken,
                $"replies:{item.Id:N}:{cursor}:{inbox.NextSeq}", [], lines), ct), ct);
            if (lines.Any(line => !response.AcceptedThroughSeq.TryGetValue(line.AgentName, out var seq) || seq < line.Seq))
            {
                throw new HttpRequestException("PRFactory did not acknowledge external reply lines");
            }
        }
        foreach (var external in externals)
        {
            teams.SetReplySeq(server, item.Id, external.Member, inbox.NextSeq);
        }
        return !inbox.HasMore;
    }

    async Task FinishAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item, bool success, string error,
        string? cwd, CancellationToken ct, string? result = null, bool retryable = false, bool agentFailure = false,
        ConflictStart? approved = null)
    {
        var retry = IsPublishRetry(item);
        // A publish retry has no agent: the result text and the documents are those of the source item's lead.
        var leadId = teams.ManagedMembers(server, retry ? item.PublishFromWorkItemId!.Value : item.Id)
            .LastOrDefault(m => m.Member == "lead")?.JobId;
        var job = leadId is null ? null : getJob(leadId);
        if (retry) { result = job?.ResultText; }
        cwd = job is null ? cwd : JobWorktree.WorkingDirectory(job) ?? cwd;
        var workspace = workspaces?.Get(WorkspaceKey(item.Id));
        // What the source item kept when its push failed. Its checkout can have changed or be gone since then.
        var kept = retry && publications?.Documents($"{server}|{item.PublishFromWorkItemId:D}|{item.RepositoryId:D}") is { } documents
            ? JsonSerializer.Deserialize(documents, PRFactoryWorkItemJson.Default.PRFactoryRetainedOutput)
            : null;
        if (kept is not null) { result = kept.ResultText; }
        PublicationReceipt? receipt = null;
        List<PRFactoryRepositoryFreshnessRequest>? repositoryResults = null;
        var failureKind = "";
        string? retainedLead = null;
        // Also for a frozen delivery: the final message is built again after a restart.
        var notice = success && !IsConflictWork(item) && teams.ArtefactDelivery(server, item.Id)?.Failure is null
            ? await FailedMembersNoticeAsync(item, retry ? item.PublishFromWorkItemId!.Value : item.Id) : null;
        var appends = notice is not null && !PRFactoryArtefacts.RequiresDocument(item);
        if (success && teams.ArtefactDelivery(server, item.Id)?.Failure is null)
        {
            // Push the frozen lead head and verify the remote before any artefact upload or completion;
            // a retry after a lost response re-verifies the same intent instead of producing another commit.
            try
            {
                if (retry)
                {
                    (receipt, var lead) = await PublishRetainedAsync(team, item,
                        repositories.Single(r => r.Id == item.RepositoryId).Directory, ct);
                    if (receipt is null)
                    {
                        (success, error, failureKind) = (false, "The finished commit of the earlier work item was not found on this machine.", MissingWorkFailure);
                    }
                    cwd = lead ?? cwd;
                    retainedLead = lead;
                }
                else if (repositorySets?.Get(WorkspaceKey(item.Id)) is { } set)
                {
                    if (!await client.SupportsMultiRepoAsync(ct))
                    {
                        throw new HttpRequestException("PRFactory multi-repo-v1 capability disappeared during accepted work.");
                    }
                    (receipt, repositoryResults) = await PublishSetAsync(team, item, set, ct);
                }
                else if (IsConflictWork(item))
                {
                    // A resolution that its agent calls failed is not published: PRFactory reads the reason in the text.
                    receipt = ReportsFailure(job?.ResultText) ? null : await PublishConflictWorkAsync(team, item, workspace, approved, ct);
                }
                else { receipt = await PublishAsync(team, item, workspace, ct); }
            }
            catch (InvalidOperationException ex)
            {
                agentFailure = false; // The agent finished; the publication is what failed.
                var row = item.RepositoryId is { } repositoryId ? PublicationOf(item.Id, repositoryId) : null;
                var unverified = row is { VerifiedAt: null };
                (success, error) = (false, IsConflictWork(item) ? $"The resolved commit was not published. {ex.Message}"
                    : $"Publication of {workspace?.PublishBranch ?? row?.Intent.PublishBranch} failed: {ex.Message}"
                    + (unverified ? $" Finished commit {row!.Intent.HeadSha}." : "")
                    + $" Local output retained in {workspace?.LeadPath ?? row?.Intent.LeadPath}");
                // The row exists only for a clean, committed branch. PRFactory already knows the source of a publish retry.
                if (unverified && !retry && item.Type == "Implementation" && repositorySets?.Get(WorkspaceKey(item.Id)) is null)
                {
                    failureKind = PublicationFailure;
                    var final = job?.ResultText;
                    await KeepOutputAsync(item, row!.Intent.PublicationId, cwd,
                        appends && final is not null ? FailedMembersBlock.Append(final, notice!) : final, ct);
                }
            }
        }
        var delivery = teams.ArtefactDelivery(server, item.Id);
        if (delivery is null)
        {
            string? payload = null;
            if (!success && IsConflictWork(item))
            {
                log?.Invoke($"PRFactory work item {item.Id:D} failed: {error}; lead job {leadId ?? "none"}; worktree {cwd ?? "none"}");
                error = ConflictReason(error, agentFailure);
            }
            else if (!success && leadId is not null)
            {
                var suffix = $". Lead job: {leadId}; worktree: {cwd ?? "none"}; inspect local job results and logs";
                if (agentFailure)
                {
                    // The job ID matters more than a very long path.
                    if (suffix.Length > 1000) { suffix = $". Lead job: {leadId}; inspect local job results and logs"; }
                    error = GitReason.Bound(error, GitReason.Limit - suffix.Length);
                }
                error += suffix;
            }
            if (success)
            {
                try
                {
                    var planRepositories = repositorySets?.Get(WorkspaceKey(item.Id)) is { } planSet
                        ? planSet.Members.Select(entry => (Guid.Parse(entry.Id), entry.Name,
                            workspaces!.Get(entry.WorkspaceKey)!.LeadPath,
                            workspaces.Get(entry.WorkspaceKey)!.BaseSha, workspaces.Get(entry.WorkspaceKey)!.BaseBranch)).ToArray() : null;
                    // Conflict work has no documents: PRFactory reads the final text.
                    var artefacts = IsConflictWork(item) ? [] : kept?.Artefacts ?? await PRFactoryArtefacts.CollectAsync(item,
                        cwd ?? throw new InvalidDataException("Missing lead worktree"), job?.ResultText, ct, planRepositories,
                        workspace?.BaseSha, workspace?.BaseBranch);
                    if (notice is not null) { artefacts = PRFactoryArtefacts.WithNotice(item, artefacts, cwd, notice); }
                    payload = JsonSerializer.Serialize(new PRFactoryArtefactRequest(artefacts, item.LeaseToken), PRFactoryWorkItemJson.Default.PRFactoryArtefactRequest);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                {
                    success = false;
                    error = $"Cannot collect {item.Type ?? "work item"} artefacts: {ex.Message}. Lead job: {leadId ?? "none"}; worktree: {cwd ?? "none"}";
                }
            }
            // Before the freeze, so a frozen payload proves that the server has the line.
            if (success && notice is not null) { await SendFailedMembersAsync(item, notice, ct); }
            // The retry decision is frozen with the failure, so a replay after a lost response reports the same one.
            teams.FreezeArtefacts(server, item.Id, payload, success ? null : (retryable ? RetryableFailure : failureKind) + error);
            delivery = teams.ArtefactDelivery(server, item.Id)!;
        }
        if (delivery.Failure is { } failure)
        {
            retryable = failure.StartsWith(RetryableFailure, StringComparison.Ordinal);
            failureKind = failure.StartsWith(PublicationFailure, StringComparison.Ordinal) ? PublicationFailure
                : failure.StartsWith(MissingWorkFailure, StringComparison.Ordinal) ? MissingWorkFailure : "";
            (success, error) = (false, failure[(retryable ? RetryableFailure : failureKind).Length..]);
        }
        if (success && !team.Uploaded && !IsConflictWork(item))
        {
            try
            {
                await Guard(item.Id, () => client.UploadArtefactPayloadAsync(item.Id, delivery.Payload!, ct), ct);
                teams.SetUploaded(server, item.Id);
            }
            catch (InvalidDataException ex)
            {
                (success, error) = (false, ex.Message);
                teams.FreezeArtefacts(server, item.Id, null, error);
            }
        }
        var pendingBlobs = success ? teams.PendingAttachments(server, item.Id) : null;
        var supportsBlobs = success && !IsConflictWork(item) && await client.SupportsBlobsAsync(ct);
        if (pendingBlobs is { Count: > 0 } && !supportsBlobs)
        {
            throw new HttpRequestException("Server blob capability unavailable while frozen attachments are pending");
        }
        if (supportsBlobs)
        {
            try
            {
                var pending = pendingBlobs;
                if (pending is null)
                {
                    // A recovered checkout lacks the untracked attachments, so it cannot replace files that were not kept.
                    if (kept?.AttachmentError is { } lost && retainedLead != PublicationOf(item.PublishFromWorkItemId!.Value,
                        item.RepositoryId!.Value)?.Intent.LeadPath)
                    {
                        throw new InvalidDataException(lost);
                    }
                    var uploads = await PRFactoryAttachments.CollectAsync(team, item,
                        cwd ?? throw new InvalidDataException("Missing attachment workspace"), receipt, ct, kept?.Attachments);
                    teams.FreezeAttachments(server, item.Id, uploads);
                    pending = teams.PendingAttachments(server, item.Id)!;
                }
                foreach (var upload in pending)
                {
                    await Guard(item.Id, () => client.UploadAttachmentAsync(item.Id, upload, ct), ct);
                    teams.AttachmentUploaded(server, item.Id, upload.ClientKey);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                (success, error) = (false, $"Cannot upload attachments: {ex.Message}");
                teams.FreezeArtefacts(server, item.Id, null, error);
            }
        }
        if (success)
        {
            // The server treats resultMarkdown as a replacement document for several phases.
            // Built-ins already uploaded their documents; never overwrite those with CLI chatter.
            if (item.Type == "CustomStep")
            {
                result = JsonSerializer.Deserialize(delivery.Payload!, PRFactoryWorkItemJson.Default.PRFactoryArtefactRequest)!
                    .Artefacts.Single().Content;
            }
            else if (PRFactoryArtefacts.IsEpicMockup(item)) { result = PRFactoryArtefacts.MockupHtml(job?.ResultText); }
            else if (IsConflictWork(item)) { result = job?.ResultText; }
            else if (item.Type is not (null or "Implementation" or "HostingNeedsDerivation" or "HostingResearch"))
            {
                result = null;
            }
            if (appends && result is not null) { result = FailedMembersBlock.Append(result, notice!); }
            // Owned workspaces report only the verified public branch; the internal atf/team branch never leaves.
            var (branch, commit) = receipt is not null ? (receipt.Intent.PublishBranch, receipt.Intent.HeadSha)
                : item.RepositoryId is null || workspace is not null || item.ReadOnly || cwd is null ? (null, null) : (JobWorktree.Branch(cwd), JobWorktree.Head(cwd));
            var publication = receipt is null ? null : new PRFactoryRemotePublication(true, branch!, commit!, true);
            var usage = sessionUsage is null || retry ? null
                : UsageFor(item, job, teams.MemberJobs(server, item.Id).Select(getJob).OfType<JobRecord>(), sessionUsage,
                    hasExternalMembers: teams.ExternalMembers(server, item.Id).Count > 0);
            string? cleanupWip = null;
            await Guard(item.Id, async () => cleanupWip = await client.CompleteAsync(item.Id, item.LeaseToken, result, ct, branch, commit,
                publication, repositoryResults, usage), ct);
            if (cleanupWip is not null)
            {
                var protectedBranches = item.RepositoryId is { } repositoryId && publications is not null
                    ? publications.VerifiedFor(server, item.Id, repositoryId).Select(p => p.PublishBranch)
                    : [];
                await CleanupWipAsync(item.Id, workspace?.RepositoryPath, workspace?.Remote, cleanupWip,
                    protectedBranches.Cast<string?>().Append(branch).Append(receipt?.Intent.PublishBranch)
                        .Concat(repositoryResults?.Select(r => r.BranchName) ?? []), log, ct);
            }
            StopManagedJobs(item.Id);
            FinishTeam(item.Id, "completed");
            await Observe(item.Id, "completed", null, ct); // Also closes retained interactive sessions.
        }
        else
        {
            // A restart that killed the agent again after its one revive is not the work's fault: PRFactory retries it with the current mode.
            var rateLimited = error.StartsWith("agent_rate_limited", StringComparison.Ordinal);
            var details = rateLimited ? RateLimitDetails(error)
                : failureKind == MissingWorkFailure ? "{\"kind\":\"finished-work-missing\"}"
                : failureKind == PublicationFailure && workspace is { BaseBranch: { } baseBranch, BaseSha: { } baseSha }
                    ? PublicationDetails(baseBranch, baseSha) : "";
            await Guard(item.Id, () => client.FailAsync(item.Id, item.LeaseToken, error, ct, !IsConflictWork(item) && (rateLimited || retryable), details), ct);
            StopManagedJobs(item.Id);
            FinishTeam(item.Id, error.StartsWith("multi-repository", StringComparison.Ordinal) ? "refused" : "failed");
            await Observe(item.Id, "completed", "failure_reported", ct);
        }
    }

    /// <summary>Saves the documents of a finished commit whose push failed, so a Retry uploads what the agent left.</summary>
    async Task KeepOutputAsync(PRFactoryWorkItem item, string publicationId, string? cwd, string? result, CancellationToken ct)
    {
        if (cwd is null) { return; }
        try
        {
            var artefacts = await PRFactoryArtefacts.CollectAsync(item, cwd, result, ct);
            List<PRFactoryAttachmentFile>? attachments = null;
            string? attachmentError = null;
            try
            {
                attachments = await PRFactoryAttachments.ReadFilesAsync(item, cwd, 0, ct);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                attachmentError = ex.Message;
                log?.Invoke($"PRFactory work item {item.Id:D} attachments not kept for Retry: {ex.Message}");
            }
            var output = new PRFactoryRetainedOutput(result, artefacts, attachments, attachmentError);
            publications!.SaveDocuments(publicationId, JsonSerializer.Serialize(output, PRFactoryWorkItemJson.Default.PRFactoryRetainedOutput));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            // The push failure stays the reported one. The Retry then reads the checkout and reports what is wrong there.
            log?.Invoke($"PRFactory work item {item.Id:D} documents not kept for Retry: {ex.Message}");
        }
    }

    // Mark a frozen failure with the kind of its details; stripped before the failure is reported.
    const string PublicationFailure = "publication-failed:";
    const string MissingWorkFailure = "finished-work-missing:";

    static string PublicationDetails(string baseBranch, string baseSha)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "publication-failed");
            writer.WriteString("baseBranch", baseBranch);
            writer.WriteString("baseSha", baseSha);
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Best-effort: the ticket already completed, so a failed delete is logged and never fails the item.</summary>
    internal static async Task CleanupWipAsync(Guid itemId, string? checkout, string? remote, string branch,
        IEnumerable<string?> protectedBranches, Action<string>? log, CancellationToken ct)
    {
        string? skipped;
        try
        {
            skipped = protectedBranches.Contains(branch, StringComparer.Ordinal) ? "protected publication or PR head branch"
                : checkout is null || remote is null ? "no mapped checkout"
                : await WipPublisher.DeleteAsync(checkout, remote, branch, ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            skipped = ex.GetType().Name;
        }
        log?.Invoke(skipped is null
            ? $"PRFactory work item {itemId:D}: deleted remote WIP branch {branch} after ticket completion"
            : $"PRFactory work item {itemId:D}: WIP branch {branch} not deleted ({skipped})");
    }

    /// <summary>JSON details: the limit text plus the reset as an ISO-8601 UTC string the server uses to exclude this machine.</summary>
    internal static string RateLimitDetails(string error)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (AccountLimitDetector.ResetIn(error) is { } reset)
            {
                writer.WriteString("retryNotBeforeUtc", reset.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
            }
            writer.WriteString("message", error);
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    void StopManagedJobs(Guid itemId)
    {
        foreach (var jobId in teams.MemberJobs(server, itemId))
        {
            if (getJob(jobId)?.Status is not (JobStatus.Queued or JobStatus.Running))
            {
                continue;
            }

            var stopped = stopJob?.Invoke(jobId) ?? throw new InvalidOperationException("PRFactory job stop is unavailable");
            if (stopped.Error is not null)
            {
                throw new InvalidOperationException($"PRFactory job stop failed: {stopped.Error}");
            }
        }
    }

    static string? MapBackend(PRFactoryAgentType agent) => agent switch
    {
        PRFactoryAgentType.ClaudeCode => "claude",
        PRFactoryAgentType.Codex => "codex",
        PRFactoryAgentType.PiAgent => "pi",
        PRFactoryAgentType.CursorCli => "cursor",
        PRFactoryAgentType.Droid => "droid",
        PRFactoryAgentType.Antigravity => "antigravity",
        _ => null,
    };

    sealed class PRFactoryJobSubmissionException(string message) : Exception(message);
    sealed class PRFactoryFencedException(Guid id) : Exception($"PRFactory work item {id:D} is not under confirmed authority");
}
