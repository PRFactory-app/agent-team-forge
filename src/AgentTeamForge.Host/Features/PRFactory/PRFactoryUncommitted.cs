using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Jobs.Publication;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>
/// A step in which a ticket message interrupted a turn: its agent can end a turn with a question, so uncommitted work
/// makes the step wait for the next message instead of failing it.
/// </summary>
public sealed partial class PRFactoryWorkItems
{
    const string LateMergeKey = "prf-late-merge:";

    // Daemon-lived: the adapter is rebuilt every tick. A restarted daemon sends the same batch once more.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> waitingReported = new();

    internal static bool RemembersWaitingReport(string jobId) => waitingReported.ContainsKey(jobId);

    /// <summary>For tests that simulate a daemon restart.</summary>
    internal static void ForgetWaitingReport(string jobId) => waitingReported.TryRemove(jobId, out _);

    bool InterruptedStepIsOpen(Guid id) =>
        // The owner stopped the lead: the step ends as it does without an interrupt.
        !teams.IsManagedKilled(server, id, "lead")
        && teams.AllMessages(server, id).Any(m => m.InterruptedJob is { } job
            && getJob(job) is { Status: JobStatus.Cancelled, ReasonCode: "interrupted" });

    /// <summary>The writable Git checkouts of the lead, one for each repository, with their member checkouts.</summary>
    IReadOnlyList<WorkspaceSnapshot> WritableRepositories(PRFactoryWorkItem item, Guid? source = null)
    {
        if (item.ReadOnly || workspaces?.Get(WorkspaceKey(source ?? item.Id)) is not { RepositoryPath: not null } primary) { return []; }
        if (repositorySets?.Get(primary.Key) is { } set)
        {
            return [.. set.Members.Where(e => !e.ReadOnly).Select(e => workspaces.Get(e.WorkspaceKey)!)];
        }
        return primary.ReadOnly ? [] : [primary];
    }

    /// <summary>The members whose uncommitted changes hold an interrupted step; empty when nothing holds it.</summary>
    async Task<string[]> UncommittedMembersAsync(PRFactoryWorkItem item)
    {
        // Conflict work never waits for uncommitted files: its publication rule decides from HEAD alone.
        if (IsConflictWork(item) || !InterruptedStepIsOpen(item.Id)) { return []; }
        var repositories = WritableRepositories(item);
        // Each check uses the file exceptions of what follows it: the merge of the team, or the publication.
        var merging = repositories.Any(r => r.Members.Length > 0) && teams.MemberJob(server, item.Id, "lead", FinalizeTurn) is null;
        var publishes = BranchPublisher.ShouldPublish(false,
            string.Equals(item.TicketSource, "ProjectInit", StringComparison.OrdinalIgnoreCase), item.Type);
        if (!merging && !publishes) { return []; }
        var held = new List<string>();
        var failed = FailedMemberNames(item.Id, item);
        foreach (var repository in repositories)
        {
            foreach (var (member, path) in repository.Members.Select(m => (m.Name, m.Path)).Prepend(("lead", repository.LeadPath)))
            {
                if (held.Contains(member) || failed.Contains(member) || teams.IsManagedKilled(server, item.Id, member)) { continue; }
                string status;
                // A checkout that Git cannot read is left to the merge or the publication, which report it.
                try { status = await TeamWorkspace.Git(path, "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none"); }
                catch (InvalidOperationException) { continue; }
                if (status.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(line =>
                    !BranchPublisher.IsStagedArtefact(line, item.TicketArtefactFolder)
                    && (merging || !BranchPublisher.IsGeneratedUntracked(line))))
                {
                    held.Add(member);
                }
            }
        }
        return [.. held];
    }

    /// <summary>All turns ended and uncommitted work holds the step.</summary>
    async Task<bool> StepWaitsAsync(PRFactoryWorkItem item) =>
        teams.ArtefactDelivery(server, item.Id) is null
        && teams.ManagedMembers(server, item.Id).GroupBy(m => m.Member)
            .All(g => getJob(g.Last().JobId) is { } job && (job.Status == JobStatus.Completed || IsFailedMember(item.Id, g.Key, job)))
        && (await UncommittedMembersAsync(item)).Length > 0;

    async Task ReportWaitingAsync(PRFactoryWorkItem item, string[] members, CancellationToken ct)
    {
        if (item.LeaseToken is not Guid lease) { return; }
        foreach (var member in members)
        {
            var job = getJob(teams.ManagedMembers(server, item.Id).Last(m => m.Member == member).JobId)!;
            if (waitingReported.ContainsKey(job.JobId)) { continue; }
            var batch = new PRFactoryStreamBatch(lease, "uncommitted:" + job.JobId,
                [new("member", item.Id.ToString("D"), member, job.Backend, "Waiting", item.RepositoryId, member == "lead" ? null : "lead")], []);
            try
            {
                await Guard(item.Id, () => client.UploadStreamAsync(item.Id, batch, ct), ct);
            }
            catch (PRFactoryStreamRejectedException ex)
            {
                // A status event must never fail the phase.
                log?.Invoke($"PRFactory work item {item.Id:D} waiting event rejected ({(int)ex.StatusCode}); server answered {ex.Refusal}");
            }
            waitingReported[job.JobId] = true;
        }
    }

    /// <summary>
    /// A member can commit after the merge of the team, while an interrupted step waits. The lead then gets one turn that
    /// merges the commit; a lead that ends that turn without it fails the step. True when the step cannot complete now.
    /// </summary>
    async Task<bool> MergeLateCommitsAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item, WorkspaceSnapshot workspace,
        JobRecord lead, CancellationToken ct)
    {
        if (teams.MemberJob(server, item.Id, "lead", FinalizeTurn) is null) { return false; }
        var failed = FailedMemberNames(item.Id, item);
        // A member without an integration row was skipped as failed and completed later: its commits need the merge turn too.
        if (!InterruptedStepIsOpen(item.Id) && !WritableRepositories(item).Any(r => r.Members.Any(m =>
            !failed.Contains(m.Name) && workspaces!.Integration(r.Key, m.Order) is null))) { return false; }
        var late = new List<(string Member, string Sha, string LeadPath)>();
        foreach (var repository in WritableRepositories(item))
        {
            foreach (var member in repository.Members.Where(m => !failed.Contains(m.Name)))
            {
                var head = JobWorktree.Head(member.Path);
                if (head is null || head == workspaces!.Integration(repository.Key, member.Order)?.ChildHead) { continue; }
                if (await TeamWorkspace.Git(repository.LeadPath, "rev-list", "--count", "HEAD.." + head) != "0")
                {
                    late.Add((member.Name, head, repository.LeadPath));
                }
            }
        }
        if (late.Count == 0) { return false; }
        var turns = teams.ManagedMembers(server, item.Id).Where(m => m.Member == "lead").ToList();
        var asked = turns.Select(t => getJob(t.JobId)!)
            .Where(j => j.IdempotencyKey.Contains(LateMergeKey, StringComparison.Ordinal)).ToList();
        if (late.All(c => asked.Any(j => j.Instruction.Contains(c.Sha, StringComparison.Ordinal))))
        {
            await FinishAsync(team, item, false, "the lead did not merge " + string.Join(", ",
                late.Select(c => $"commit {c.Sha} of team member {c.Member}")) + "; files retained", workspace.LeadPath, ct);
            return true;
        }
        var instruction = "Team members committed after their work was integrated into your branch. Merge each commit below "
            + "in the named checkout, resolve conflicts, test the result, and commit every intended change before ending your turn."
            + (item.Type == "Discovery" ? " Then return the complete, revised document of this step as your final message, in the format "
                + "that the original task asks for. Return only the document, with no report about this turn." : "")
            + string.Concat(late.Select(c => $"\n- {c.Member}: `git merge {c.Sha}` in {c.LeadPath}"));
        var shas = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join(',', late.Select(c => c.Sha)))))[..12];
        var result = JobResult.Fail(JobErrors.DaemonUnhealthy);
        await Guard(item.Id, () =>
        {
            result = followUp?.Invoke(new FollowUpRequest(lead.JobId, instruction,
                $"{LateMergeKey}{item.Id:N}:{shas}{AcceptanceScope(item.Id)}")) ?? JobResult.Fail(JobErrors.DaemonUnhealthy);
            if (result.Error is null) { teams.RecordMember(server, item.Id, "lead", turns.Max(t => t.Turn) + 1, result.Job!.JobId); }
            return Task.CompletedTask;
        }, ct);
        if (result.Error is null)
        {
            onAccepted();
        }
        else if (result.Error is not (JobErrors.QueueFull or JobErrors.StorageBusy or JobErrors.StorageUnavailable or JobErrors.DaemonUnhealthy))
        {
            await FinishAsync(team, item, false, $"lead merge turn could not resume: {result.Error}", workspace.LeadPath, ct);
        }
        return true;
    }
}
