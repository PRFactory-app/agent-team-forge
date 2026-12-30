using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Jobs.Publication;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>What the handover of a ticket needs from the drain run.</summary>
/// <param name="TicketJobs">The member jobs, their follow-ups and all managed descendants.</param>
/// <param name="Stop">Stops and closes one job under the principal that owns it.</param>
/// <param name="ExecutionStopped">True when the run of the job has provably ended.</param>
/// <param name="Step">Names the next step; it throws when the run must not start a new step.</param>
public sealed record DrainTicketRun(Func<IReadOnlyList<string>> TicketJobs, Func<JobRecord, JobResult> Stop,
    Func<string, bool> ExecutionStopped, Action<string> Step);

/// <summary>
/// The handover that <c>atf drain</c> starts at its time limit, and the continuation of the turns that it stopped when the
/// handover did not happen.
/// </summary>
public sealed partial class PRFactoryWorkItems
{
    internal const string DrainResumeKey = "prf-drain:";
    // Marks the publication and the release of a drain: only such a release lets this machine claim its own handover again.
    const string DrainTag = "atf-drain";
    const int UncertainStopAttempts = 20;
    static readonly TimeSpan StopRetry = TimeSpan.FromMilliseconds(500);

    // Daemon-lived: the same cause of a held step is logged one time.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> drainHolds = new();

    /// <summary>Hands one ticket over. Null when the ticket is no longer work of this machine, else the reason that it stays.</summary>
    public async Task<string?> DrainAsync(Guid id, DrainTicketRun run, CancellationToken ct)
    {
        try
        {
            var reason = await HandOverAsync(id, run, ct);
            return reason is null ? null : client.Mask(reason);
        }
        catch (PRFactoryReleaseRefusedException ex) { return client.Mask($"{ex.Message} Server answered {ex.Refusal}"); }
        catch (PRFactoryLeaseLostException ex) { return client.Mask($"PRFactory rejected the lease: {ex.Refusal}"); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or DrainRunEndedException)
            && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            return client.Mask(ex.Message);
        }
    }

    async Task<string?> HandOverAsync(Guid id, DrainTicketRun run, CancellationToken ct)
    {
        if (teams.Get(server, id) is not { State: "claimed" } team) { return null; }
        client.Protect(Lease(team));
        run.Step("reading the saved results");
        if (handovers?.Release(WorkspaceKey(id)) is not null || teams.ArtefactDelivery(server, id) is not null)
        {
            await AdvanceAsync(team, ct);
            return teams.Get(server, id) is { State: "claimed" } ? "PRFactory did not confirm the completion" : null;
        }
        run.Step("confirming the ticket with PRFactory");
        var confirmed = await ConfirmAcceptanceAsync(team, ct);
        if (teams.Get(server, id) is not { State: "claimed" } current) { return null; }
        if (IsFenced(current)) { return "the ticket needs reconciliation"; }
        if (!confirmed) { return "PRFactory did not confirm the ticket"; }
        team = current;
        var item = JsonSerializer.Deserialize(team.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)
            ?? throw new InvalidDataException("Invalid persisted PRFactory claim");

        run.Step("checking the ticket");
        var workspace = workspaces?.Get(WorkspaceKey(id));
        if (await UnsupportedHandoverAsync(team, item, workspace, ct) is { } unsupported)
        {
            // No stop here: the end of the daemon ends these turns as atf stop does, and atf start continues them.
            foreach (var (job, _) in ActiveMemberTurns(id)) { teams.MarkDrainStop(job.JobId); }
            return unsupported;
        }

        run.Step("stopping the turns");
        if (await StopTurnsAsync(id, run, ct) is { } uncertain) { return uncertain; }

        run.Step("checking the worktrees");
        var checkouts = workspace!.Members.Select(m => m.Path).Append(workspace.LeadPath)
            .Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
        var members = teams.MemberJobs(server, id).ToHashSet(StringComparer.Ordinal);
        var descendants = run.TicketJobs().Where(j => !members.Contains(j)).Select(getJob).OfType<JobRecord>()
            .Where(j => j.WorktreePath is { } path && !checkouts.Contains(Path.GetFullPath(path)))
            .DistinctBy(j => (j.WorktreePath, j.WorktreeBranch)).ToList();
        foreach (var job in descendants.Where(j => Directory.Exists(j.WorktreePath)))
        {
            if ((await TeamWorkspace.Git(job.WorktreePath!, "status", "--porcelain", "--untracked-files=all")).Length != 0)
            {
                return $"job {job.JobId} has uncommitted changes in {job.WorktreePath}";
            }
        }

        run.Step("finishing the integration");
        if (workspace.Members.Any(m => workspaces!.Integration(workspace.Key, m.Order) is { Applied: false }))
        {
            await workspaces!.IntegrateChildrenAsync(workspace, item.TicketArtefactFolder, FailedMemberNames(item.Id, item));
        }
        run.Step("collecting the unfinished work");
        await workspaces!.CollectForHandoverAsync(workspace.Key);

        var leadHead = await TeamWorkspace.Git(workspace.LeadPath, "rev-parse", "HEAD");
        foreach (var job in descendants)
        {
            List<string> commits = [];
            if (Directory.Exists(job.WorktreePath))
            {
                commits.Add(await TeamWorkspace.Git(job.WorktreePath!, "rev-parse", "HEAD"));
            }
            // The branch survives a removed checkout, in the repository that all its worktrees share.
            var repository = job.WorktreeCommonDir ?? workspace.LeadPath;
            if (job.WorktreeBranch is { } branch && Directory.Exists(repository)
                && await TeamWorkspace.BranchTipAsync(repository, branch) is { } tip)
            {
                commits.Add(tip);
            }
            foreach (var commit in commits)
            {
                if (!await TeamWorkspace.IsAncestorAsync(workspace.LeadPath, commit, leadHead))
                {
                    return $"job {job.JobId} has commits that are not in the lead branch, in {job.WorktreePath}";
                }
            }
        }

        run.Step("publishing the WIP branch");
        // Queued turns are accepted: the launch gate is closed, and the release cancels them.
        bool Quiescent() => teams.MemberJobs(server, id).All(job => getJob(job)?.Status is not
                (JobStatus.Running or JobStatus.NeedsReconciliation))
            && teams.ExternalMembers(server, id).All(member => member.Closed);
        await PublishAndReleaseAsync(item, workspace, item.LeaseToken!.Value, item.RepositoryId!.Value, team.MachineId!.Value,
            team.AtfJobId!, DrainTag, "machine-drain", Quiescent, ct, () => run.Step("releasing the ticket"));
        return null;
    }

    // The reason that this ticket has no handover; null when it has one. It changes nothing.
    async Task<string?> UnsupportedHandoverAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item, WorkspaceSnapshot? workspace,
        CancellationToken ct)
    {
        if (IsConflictWork(item)) { return "conflict work has no handover"; }
        if (IsPublishRetry(item)) { return "a publish retry has no handover"; }
        if (PRFactoryRepositorySet.HasSecondaries(item)) { return "multi-repository work has no handover"; }
        if (item.ReadOnly || workspace?.ReadOnly == true) { return $"read-only work ({item.Type}) has no handover"; }
        if (!BranchPublisher.ShouldPublish(false,
            string.Equals(item.TicketSource, "ProjectInit", StringComparison.OrdinalIgnoreCase), item.Type))
        {
            return $"a {item.Type} step has no handover";
        }
        if (!await client.SupportsBaseWipAsync(ct)) { return "the server does not support base-wip-v1"; }
        if (workspace is not { RepositoryPath: not null } || handovers is null) { return "the ticket has no Git workspace"; }
        if (item.LeaseToken is null || item.RepositoryId is null || team.MachineId is null
            || team.AtfJobId is not { Length: > 0 } || string.IsNullOrWhiteSpace(item.TicketKey))
        {
            return "the lease, machine, job or ticket key of the ticket is missing";
        }
        if (teams.ExternalMembers(server, item.Id).Any(e => !e.Closed)) { return "an external member is open"; }
        // The stop cancels queued turns, so a message that the agent did not get would be lost.
        return teams.PendingCommands(server, item.Id).Count > 0 || teams.HasUndeliveredMessage(server, item.Id)
            ? "a ticket message did not reach the agent" : null;
    }

    IEnumerable<(JobRecord Job, string Member)> ActiveMemberTurns(Guid id) =>
        teams.ManagedMembers(server, id).Select(m => (Job: getJob(m.JobId), m.Member))
            .Where(m => m.Job?.Status is JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation)
            .Select(m => (m.Job!, m.Member));

    // Stops each running turn of the members and each unfinished managed descendant, without a wait for the turn to end.
    async Task<string?> StopTurnsAsync(Guid id, DrainTicketRun run, CancellationToken ct)
    {
        var members = teams.MemberJobs(server, id).ToHashSet(StringComparer.Ordinal);
        // Marked before the first stop: a stop also cancels the queued turns of its session.
        foreach (var (job, _) in ActiveMemberTurns(id)) { teams.MarkDrainStop(job.JobId); }
        var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
        while (true)
        {
            var open = run.TicketJobs().Select(getJob).OfType<JobRecord>()
                .Where(j => !run.ExecutionStopped(j.JobId)
                    // A queued member turn waits behind the launch gate; the release cancels it.
                    && !(j.Status == JobStatus.Queued && members.Contains(j.JobId)))
                .Where(j => j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation)
                .ToList();
            if (open.Count == 0) { return null; }
            foreach (var job in open)
            {
                ct.ThrowIfCancellationRequested();
                var stopped = await Task.Run(() => run.Stop(job), CancellationToken.None).WaitAsync(ct);
                if (stopped.Error is null && run.ExecutionStopped(job.JobId)) { continue; }
                var count = attempts.GetValueOrDefault(job.JobId) + 1;
                attempts[job.JobId] = count;
                if (count >= UncertainStopAttempts && getJob(job.JobId) is { Status: JobStatus.NeedsReconciliation } stuck)
                {
                    return $"job {stuck.JobId} stays uncertain ({stuck.ReasonCode})";
                }
            }
            if (open.Any(j => !run.ExecutionStopped(j.JobId))) { await Task.Delay(StopRetry, ct); }
        }
    }

    /// <summary>
    /// Continues the turns that a drain stopped and did not hand over. True when the step waits: the follow-up was sent in
    /// this tick, or it cannot be sent yet. A failure is never reported for such a turn.
    /// </summary>
    async Task<bool> ContinueDrainedTurnsAsync(PRFactoryWorkItem item, CancellationToken ct)
    {
        var wait = false;
        foreach (var turns in teams.ManagedMembers(server, item.Id).GroupBy(m => m.Member).Select(g => g.OrderBy(m => m.Turn).ToList()))
        {
            var last = turns[^1];
            if (!teams.StoppedByDrain(last.JobId) || getJob(last.JobId) is not { } job) { continue; }
            if (teams.IsManagedKilled(server, item.Id, last.Member))
            {
                teams.ClearDrainStop(job.JobId);
                continue;
            }
            var restartKilled = job is { Status: JobStatus.Failed, ReasonCode: DaemonRestartAgentGone };
            if (job.Status == JobStatus.Completed || job.Status == JobStatus.Failed && !restartKilled) { continue; }
            var fenced = isSessionFenced?.Invoke(job.JobId) == true;
            if (job.Status is JobStatus.Queued or JobStatus.Running && !fenced)
            {
                teams.ClearDrainStop(job.JobId); // The drain did not stop it.
                continue;
            }
            if (job.Status == JobStatus.NeedsReconciliation && !fenced && !DeadAgentReasons.Contains(job.ReasonCode)) { continue; }
            if (job.Status is JobStatus.Running or JobStatus.NeedsReconciliation)
            {
                cancelAndClose?.Invoke(job.JobId);
                Hold(job.JobId, "its stop is not confirmed");
                wait = true;
                continue;
            }
            if (job.SessionId is null)
            {
                Hold(job.JobId, "the stopped turn has no saved session");
                wait = true;
                continue;
            }
            var resumed = JobResult.Fail(JobErrors.DaemonUnhealthy);
            await Guard(item.Id, () =>
            {
                resumed = followUp?.Invoke(new FollowUpRequest(job.JobId, RevivePrompt, DrainResumeKey + job.JobId))
                    ?? JobResult.Fail(JobErrors.DaemonUnhealthy);
                if (resumed.Error is null) { teams.RecordMember(server, item.Id, last.Member, last.Turn + 1, resumed.Job!.JobId); }
                return Task.CompletedTask;
            }, ct);
            wait = true;
            if (resumed.Error is null)
            {
                log?.Invoke($"PRFactory work item {item.Id:D} member {last.Member} continued after a drain");
                onAccepted();
            }
            else
            {
                Hold(job.JobId, $"the follow-up was refused: {resumed.Error}");
            }
        }
        return wait;

        void Hold(string jobId, string cause)
        {
            if (drainHolds.TryGetValue(jobId, out var last) && last == cause) { return; }
            drainHolds[jobId] = cause;
            log?.Invoke($"PRFactory work item {item.Id:D} step held after a drain: {cause}");
        }
    }
}

/// <summary>The drain run has no caller any more: the current step is complete and no new step starts.</summary>
public sealed class DrainRunEndedException() : Exception("the drain run ended");
