using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>Where a conflict item starts, from its <c>contextJson</c> and the workspace revisions of the claim.</summary>
public sealed record ConflictStart(PRFactoryWorkspaceRevision Continuation, string? BaseBranch, string BaseSha,
    string StartCommitSha, string StartBranch, RequiredCommit? Candidate, bool Review, bool Publish = false)
{
    /// <summary>Every named commit, the one the agent starts at first.</summary>
    public RequiredCommit[] RequiredCommits(string baseBranch) =>
    [
        .. Review || Publish ? [new RequiredCommit("resolved", Continuation.Branch, Continuation.CommitSha)] : Array.Empty<RequiredCommit>(),
        .. Candidate is null ? [] : new[] { Candidate },
        new("start", StartBranch, StartCommitSha),
        new("base", baseBranch, BaseSha),
    ];

    /// <summary>Null when the task is not one that this worker can run.</summary>
    public static ConflictStart? Parse(PRFactoryWorkItem item)
    {
        try
        {
            using var json = JsonDocument.Parse(item.ContextJson ?? "");
            var root = json.RootElement;
            var review = item.Type == nameof(PRFactoryWorkItemType.ConflictReview);
            var publish = !review && Text(root, "kind") == PublishKind;
            if (!publish && Text(root, "kind") != (review ? "conflict-review" : "conflict-resolution")
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number) || number != 1
                || !Guid.TryParse(Text(root, "repositoryId"), out var repository) || repository != item.RepositoryId
                || Sha(root, "startCommitSha") is not { } start || Sha(root, "baseCommitSha") is not { } baseSha)
            {
                return null;
            }
            if (publish) { return ParsePublish(item, root, start, baseSha); }
            var continuity = Object(root, "workspaceContinuity");
            var continuation = item.Continuation ?? Revision(continuity, "continuation");
            var snapshot = item.BaseSnapshot ?? Revision(continuity, "baseSnapshot");
            RequiredCommit? candidate = null;
            if (!review && root.TryGetProperty("candidate", out var named) && named.ValueKind != JsonValueKind.Null)
            {
                if (Text(named, "branch") is not { Length: > 0 } branch || Sha(named, "commitSha") is not { } commit) { return null; }
                candidate = new("candidate", branch, commit);
            }
            var startAt = review ? Sha(root, "resolvedCommitSha") : candidate?.Sha ?? start;
            var startBranch = review ? continuation?.Branch : Text(root, "startBranch");
            var baseBranch = snapshot?.Branch ?? Text(root, "baseBranch");
            if (startAt is null || startBranch is not { Length: > 0 } || continuation is not { Branch.Length: > 0 }
                || !Same(continuation.CommitSha, startAt) || snapshot is not null && !Same(snapshot.CommitSha, baseSha)
                || !review && Text(root, "baseBranch") is not { Length: > 0 })
            {
                return null;
            }
            return new(continuation, baseBranch, baseSha, start, startBranch, candidate, review);
        }
        catch (JsonException) { return null; }
    }

    const string PublishKind = "conflict-publish";

    /// <summary>The task that moves the branch of a draft pull request to the approved commit. No agent runs.</summary>
    static ConflictStart? ParsePublish(PRFactoryWorkItem item, JsonElement root, string start, string baseSha) =>
        Text(root, "resolvedBranch") is { Length: > 0 } resolvedBranch && Sha(root, "resolvedCommitSha") is { } resolved
            && Text(root, "baseBranch") is { Length: > 0 } baseBranch
            && Text(root, "publishBranch") is { Length: > 0 } publishBranch && publishBranch == item.PublishBranch
            ? new(new(resolvedBranch, resolved), baseBranch, baseSha, start, publishBranch, null, false, Publish: true)
            : null;

    static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    static JsonElement Object(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    static string? Text(JsonElement parent, string name) =>
        Object(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    static string? Sha(JsonElement parent, string name) => Text(parent, name) is { } sha && JobWorktree.IsCommitSha(sha) ? sha : null;

    static PRFactoryWorkspaceRevision? Revision(JsonElement parent, string name)
    {
        var value = Object(parent, name);
        return Text(value, "branch") is { } branch && Sha(value, "commitSha") is { } sha ? new(branch, sha) : null;
    }
}

/// <summary>
/// Conflict resolution and its review: one agent run each, without a base check, a retry or a WIP branch. The publish task
/// after an approval runs no agent.
/// </summary>
public sealed partial class PRFactoryWorkItems
{
    internal static bool IsConflictWork(PRFactoryWorkItem item) =>
        item.Type is nameof(PRFactoryWorkItemType.ConflictResolution) or nameof(PRFactoryWorkItemType.ConflictReview);

    /// <summary>
    /// Backend-owned limit evidence of a connector turn blocks new account work. A live interactive turn keeps running;
    /// another turn can resume after the reset through its saved session, except conflict work, which fails instead.
    /// </summary>
    internal static void RecordLimit(AccountAdmission accounts, PRFactoryTeamStore teams, (string Server, Guid WorkItemId)? owner,
        JobRecord job, string code, string? details, Action<string> log)
    {
        var conflict = owner is { } o && teams.Get(o.Server, o.WorkItemId) is { } team
            && JsonSerializer.Deserialize(team.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem) is { } item
            && IsConflictWork(item);
        if (code == "agent_rate_limited" || conflict)
        {
            if (accounts.BlockIfLimited(job.Backend, DefaultAccount, AccountAdmission.EvidenceCode(job.Backend, code), details, DateTimeOffset.UtcNow))
            {
                log($"job {job.JobId} {job.Status}: {job.Backend} account blocked by usage limit ({details})");
            }
        }
        else if (accounts.ParkIfLimited(job.JobId, job.Backend, DefaultAccount, job.SessionId,
            AccountAdmission.EvidenceCode(job.Backend, code), details, DateTimeOffset.UtcNow))
        {
            log($"job {job.JobId} parked: {job.Backend} account usage limit");
        }
    }

    /// <summary>A turn that is still open but cannot finish ends the item. True when the item is handled.</summary>
    async Task<bool> EndBrokenConflictWorkAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item, JobRecord lead, string? cwd,
        CancellationToken ct)
    {
        if (lead is { Status: JobStatus.Running, ReasonCode: "agent_rate_limited" })
        {
            await FinishAsync(team, item, false, $"{lead.ReasonCode}: {client.Mask(lead.ResultText ?? "usage limit reached")}", cwd, ct);
            return true;
        }
        // Pi reports an exit during a turn as pi_not_settled and returns before the generic end of output.
        if (lead.Status != JobStatus.NeedsReconciliation
            || lead.ReasonCode != "pi_not_settled" && !DeadAgentReasons.Contains(lead.ReasonCode)) { return false; }
        // Ownership that is not proven stays with the operator.
        if (stopJob?.Invoke(lead.JobId) is not { Error: null }) { return false; }
        await FinishAsync(team, item, false, $"agent_gone: the agent exited ({lead.ReasonCode}); conflict work is not started again", cwd, ct);
        return true;
    }

    static bool IsConflictPublish(PRFactoryWorkItem item) => ConflictStart.Parse(item) is { Publish: true };

    /// <summary>Fetches the approved commit into an owned checkout and publishes it to the branch of the pull request.</summary>
    async Task PublishApprovedAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item, RepositoryMapping? repo, CancellationToken ct)
    {
        // A frozen failure is only sent again.
        if (teams.ArtefactDelivery(server, item.Id)?.Failure is null)
        {
            if (repo is null || workspaces is null || publications is null || item.ReadOnly)
            {
                await FinishAsync(team, item, false, "This worker cannot publish the approved commit", repo?.Directory, ct);
                return;
            }
            try
            {
                await Guard(item.Id, async () => _ = await PrepareWorkspaceAsync(item, repo, [], false, ConflictStart.Parse(item), ct), ct);
            }
            catch (InvalidOperationException ex)
            {
                await FinishAsync(team, item, false, $"workspace preparation failed: {ex.Message}", repo.Directory, ct);
                return;
            }
        }
        await FinishAsync(team, item, true, "", repo?.Directory, ct);
    }

    /// <summary>Publishes a resolution only when <c>HEAD</c> left the start commit and contains the base commit.</summary>
    async Task<PublicationReceipt?> PublishConflictWorkAsync(PRFactoryTeamRecord team, PRFactoryWorkItem item,
        WorkspaceSnapshot? workspace, CancellationToken ct)
    {
        if (ConflictStart.Parse(item) is { Publish: true } approved)
        {
            return await PublishAsync(team, item, workspace, ct, approved.StartCommitSha);
        }
        if (item.Type != nameof(PRFactoryWorkItemType.ConflictResolution)
            || workspace is not { StartingSha: { } start, BaseSha: { } baseSha })
        {
            return null;
        }
        var head = JobWorktree.Head(workspace.LeadPath) ?? throw new InvalidOperationException("The lead checkout has no readable HEAD.");
        if (head == start) { return null; }
        try { await TeamWorkspace.Git(workspace.LeadPath, "merge-base", "--is-ancestor", baseSha, head); }
        catch (InvalidOperationException) { throw new InvalidOperationException($"The resolution {head} does not contain the base commit {baseSha}."); }
        // A rebase that is still open leaves HEAD detached.
        if (JobWorktree.Branch(workspace.LeadPath) != workspace.InternalBranch)
        {
            throw new InvalidOperationException("Canonical lead branch changed.");
        }
        return await PublishAsync(team, item, workspace, ct);
    }
}
