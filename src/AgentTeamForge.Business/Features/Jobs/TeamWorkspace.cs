using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Files;

namespace AgentTeamForge.Business.Features.Jobs;

public sealed record WorkspaceRequest(string Key, string OwnedRoot, string? RepositoryId, string? RepositoryPath,
    string? Remote, string? BaseBranch, string? PublishBranch, bool ReadOnly, string[] Members,
    string? PriorBranch = null, string? PriorSha = null, string? StartFromBranch = null,
    string? StartCommitSha = null, bool ProjectInit = false, string? ExpectedBaseSha = null, bool ExactWipTip = false,
    bool BaseFromItem = false, IReadOnlyList<RequiredCommit>? RequiredCommits = null, Func<string, bool>? TurnRuns = null);

/// <summary>A commit that the preparation must be able to fetch; its failure names it.</summary>
public sealed record RequiredCommit(string Name, string Branch, string Sha);

/// <summary>One daemon owns these operations. Call only while lead and children are quiescent.</summary>
public sealed class TeamWorkspace(PRFactoryWorkspaceStore store) : IDisposable
{
    readonly SemaphoreSlim gate = new(1);
    static TimeSpan GitTimeout => GitTimeoutOverride.Value ?? TimeSpan.FromMinutes(10);

    /// <summary>Test seam: the deadline of a git command, shorter than a real fetch or checkout needs.</summary>
    internal static readonly AsyncLocal<TimeSpan?> GitTimeoutOverride = new();

    public void Dispose() => gate.Dispose();

    public static async Task<string> Git(string cwd, params string[] args) =>
        await JobWorktree.GitAsync(cwd, GitTimeout, CancellationToken.None, args) ??
        throw new InvalidOperationException($"Git {args[0]} failed; workspace retained.");

    /// <summary>A git command that prepares a workspace: its failure says why, for the ticket.</summary>
    public static async Task<string> PreparationGit(string cwd, params string[] args)
    {
        var outcome = await Run(cwd, args);
        return outcome.Result is { ExitCode: 0 } result ? result.Output.Trim() : throw Failed(args, outcome);
    }

    static Task<JobWorktree.GitOutcome> Run(string cwd, string[] args) => JobWorktree.RunCoreAsync(cwd, GitTimeout, CancellationToken.None, args);

    static WorkspacePreparationException Failed(string[] args, JobWorktree.GitOutcome outcome) => new(GitReason.Describe(args, outcome));

    public WorkspaceSnapshot? Get(string key) => store.Get(key);

    /// <summary>Before the first turn, align idle child checkouts with the refreshed lead tip.</summary>
    public async Task AlignChildrenAsync(WorkspaceSnapshot workspace, string refreshedHead)
    {
        if (workspace.RepositoryPath is null || !JobWorktree.IsCommitSha(refreshedHead))
        {
            throw new InvalidOperationException("Refreshed Git head is required.");
        }
        await gate.WaitAsync();
        try
        {
            foreach (var member in workspace.Members)
            {
                var current = await Git(member.Path, "rev-parse", "HEAD");
                if (current == refreshedHead) { continue; }
                if (current != workspace.StartingSha
                    || (await Git(member.Path, "status", "--porcelain", "--untracked-files=all")).Length != 0)
                {
                    throw new InvalidOperationException("Child workspace changed before base refresh; retained for reconciliation.");
                }
                await Git(member.Path, "reset", "--hard", refreshedHead);
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>The mapped checkout's configured origin; recorded once, then required to stay identical.</summary>
    public static Task<string> OriginAsync(string repository) => PreparationGit(repository, "remote", "get-url", "origin");

    /// <summary>The remote's default branch (its HEAD symref), used when the mapping names no base branch.</summary>
    public static async Task<string> DefaultBranchAsync(string repository)
    {
        var symref = await PreparationGit(repository, "ls-remote", "--symref", "origin", "HEAD");
        var line = symref.Split('\n').FirstOrDefault(l => l.StartsWith("ref: refs/heads/", StringComparison.Ordinal));
        return line?["ref: refs/heads/".Length..].Split('\t')[0]
            ?? throw new InvalidOperationException("Remote default branch unknown; configure the mapping's base branch.");
    }

    public async Task<WorkspaceSnapshot> PrepareAsync(WorkspaceRequest request)
    {
        await gate.WaitAsync();
        try
        {
            var saved = store.Get(request.Key);
            if (saved is not null)
            {
                if (saved.RepositoryId != request.RepositoryId || saved.Remote != request.Remote ||
                    saved.RepositoryPath != request.RepositoryPath || saved.ReadOnly != request.ReadOnly ||
                    !saved.Members.Select(m => m.Name).SequenceEqual(request.Members))
                {
                    throw new InvalidOperationException("Workspace request changed after acceptance.");
                }
                await Materialize(saved, request.TurnRuns);
                return saved;
            }
            if (request.Members.Distinct(StringComparer.Ordinal).Count() != request.Members.Length)
            {
                throw new InvalidOperationException("Duplicate workspace member.");
            }
            var token = Guid.NewGuid().ToString("N");
            var root = Path.Combine(Path.GetFullPath(request.OwnedRoot), token);
            var branch = "atf/team/" + token;
            string? baseSha = null, start = null, selected = null;
            if (request.RepositoryId is not null)
            {
                var repo = request.RepositoryPath ?? throw new InvalidOperationException("Repository mapping missing.");
                await ValidateRemote(PreparationGit, repo, request.Remote);
                selected = request.BaseBranch ?? throw new InvalidOperationException("Base branch missing.");
                foreach (var commit in request.RequiredCommits ?? [])
                {
                    try { await FetchRequired(repo, commit.Branch, commit.Sha, false); }
                    catch (InvalidOperationException ex)
                    {
                        throw new WorkspacePreparationException($"Cannot fetch the {commit.Name} commit {commit.Sha}: {ex.Message}");
                    }
                }
                baseSha = await Fetch(repo, selected, request.ExpectedBaseSha, request.BaseFromItem);
                start = baseSha;
                if (request.PriorBranch is not null)
                {
                    start = await FetchRequired(repo, request.PriorBranch, request.PriorSha, request.ExactWipTip);
                }
                else if (request.StartFromBranch is not null)
                {
                    start = await FetchRequired(repo, request.StartFromBranch, request.StartCommitSha, request.ExactWipTip);
                }
                else if (request.ProjectInit && request.PublishBranch is not null)
                {
                    await CheckBranch(repo, request.PublishBranch);
                    var remote = await PreparationGit(repo, "ls-remote", "--heads", "origin", "refs/heads/" + request.PublishBranch);
                    if (remote.Length > 0) { start = await Fetch(repo, request.PublishBranch, request.StartCommitSha); }
                    VerifySha(request.StartCommitSha, start);
                }
                else { VerifySha(request.StartCommitSha, start); }
            }
            else if (request.RepositoryPath is not null || request.Remote is not null)
            {
                throw new InvalidOperationException("Scratch workspace cannot carry a repository mapping.");
            }
            var snapshot = new WorkspaceSnapshot(request.Key, request.RepositoryId, request.Remote, request.RepositoryPath,
                selected, baseSha, start, start is null ? null : branch, request.PublishBranch,
                root, Path.Combine(root, "lead"), Path.Combine(root, "documents"), request.ReadOnly,
                [.. request.Members.Select((name, order) => new WorkspaceMember(name, order,
                    Path.Combine(root, "child-" + order), start is null ? null : branch + "-child-" + order))]);
            store.Save(snapshot); // All ownership and immutable Git choices precede checkout/dispatch.
            await Materialize(snapshot);
            return snapshot;
        }
        finally { gate.Release(); }
    }

    static async Task Materialize(WorkspaceSnapshot snapshot, Func<string, bool>? turnRuns = null)
    {
        PrivateFiles.CreateDirectory(snapshot.Root);
        PrivateFiles.CreateDirectory(snapshot.StagingPath);
        if (snapshot.RepositoryPath is null)
        {
            PrivateFiles.CreateDirectory(snapshot.LeadPath);
            foreach (var member in snapshot.Members) { PrivateFiles.CreateDirectory(member.Path); }
            return;
        }
        await ValidateRemote(PreparationGit, snapshot.RepositoryPath, snapshot.Remote);
        if (JobWorktree.PrepareCheckout(snapshot.RepositoryPath, snapshot.LeadPath, snapshot.InternalBranch!, snapshot.StartingSha!,
            turnRuns is null ? null : () => turnRuns("lead")) is { } lead)
        {
            throw new WorkspacePreparationException(lead.Existing
                ? $"The existing lead workspace {snapshot.LeadPath} cannot be used: {lead.Detail}"
                : $"The lead workspace could not be created: {lead.Detail}");
        }
        foreach (var member in snapshot.Members)
        {
            if (JobWorktree.PrepareCheckout(snapshot.RepositoryPath, member.Path, member.Branch!, snapshot.StartingSha!,
                turnRuns is null ? null : () => turnRuns(member.Name)) is { } refusal)
            {
                throw new WorkspacePreparationException(refusal.Existing
                    ? $"The existing workspace {member.Path} of team member '{member.Name}' cannot be used: {refusal.Detail}"
                    : $"The workspace of team member '{member.Name}' could not be created: {refusal.Detail}");
            }
        }
    }

    static async Task ValidateRemote(Func<string, string[], Task<string>> git, string repo, string? expected)
    {
        // Strict identity is intentional: aliases must be approved in the mapping, not guessed.
        var actual = await git(repo, ["remote", "get-url", "origin"]);
        if (string.IsNullOrWhiteSpace(expected) || actual != expected)
        {
            throw new InvalidOperationException($"Repository '{repo}': mapped remote expected '{RemoteDisplay.Redact(expected)}'; checkout origin actual '{RemoteDisplay.Redact(actual)}'. Set origin to the mapping URL (git remote set-url origin <url>) or approve the alias in the mapping.");
        }
    }

    static async Task CheckBranch(string repo, string branch) =>
        _ = await PreparationGit(repo, "check-ref-format", "refs/heads/" + branch);

    static async Task<string> FetchRequired(string repo, string branch, string? expected, bool exactWipTip)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            throw new InvalidOperationException("Continuation requires an authoritative starting SHA.");
        }
        var fetched = await Fetch(repo, branch, expected);
        if (exactWipTip && branch.StartsWith("wip/", StringComparison.Ordinal))
        {
            // base-wip-v1 handover adoption is tied to the remote branch's exact verified tip.
            var remote = await PreparationGit(repo, "ls-remote", "--heads", "origin", "refs/heads/" + branch);
            var fields = remote.Split('\t');
            if (fields.Length != 2 || !fields[0].Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("WIP handover branch does not match the server-recorded SHA.");
            }
        }
        return fetched;
    }

    static async Task<string> Fetch(string repo, string branch, string? expected = null, bool nameMissing = false)
    {
        await CheckBranch(repo, branch);
        if (expected is not null && !JobWorktree.IsCommitSha(expected))
        {
            throw new InvalidOperationException("Expected workspace SHA is invalid.");
        }
        // FETCH_HEAD is shared with the user's checkout and other fetches.
        // Keep an owned ref as both an unambiguous result and a recovery object pin.
        var fetchedRef = "refs/atf/workspace-start/" + Guid.NewGuid().ToString("N");
        string[] args = ["fetch", "--no-tags", "--no-write-fetch-head", "origin", "refs/heads/" + branch + ":" + fetchedRef];
        var fetched = await Run(repo, args);
        if (fetched.Result is not { ExitCode: 0 })
        {
            if (nameMissing)
            {
                // ls-remote also matches a ref that only ends with the name. Null means the remote did not answer.
                var name = "refs/heads/" + branch;
                var rows = await JobWorktree.GitAsync(repo, GitTimeout, CancellationToken.None, "ls-remote", "--heads", "origin", name);
                if (rows is not null && !rows.Split('\n').Any(row => row.Split('\t')[^1] == name))
                {
                    throw new InvalidOperationException($"Base branch '{branch}' does not exist in the remote repository.");
                }
            }
            // A deleted branch does not matter while the remote still has the commit; a git that gave no answer does.
            if (expected is null || fetched.Result is null) { throw Failed(args, fetched); }
        }
        else
        {
            var tip = await PreparationGit(repo, "rev-parse", "--verify", fetchedRef + "^{commit}");
            if (expected is null) { return tip; }
        }
        expected = expected.ToLowerInvariant();
        if (fetched.Result.ExitCode == 0 && await IsAncestor(repo, expected, fetchedRef)) { return expected; }
        // Branch moved, was force-pushed or deleted: fetch the exact commit from the remote. --refetch
        // skips the local-object shortcut, so a commit that exists only in the user's checkout is refused.
        args = ["fetch", "--no-tags", "--no-write-fetch-head", "--refetch", "origin",
            expected + ":refs/atf/workspace-start/" + Guid.NewGuid().ToString("N")];
        var exact = await Run(repo, args);
        if (exact.Result is { ExitCode: 0 }) { return expected; }
        // The first fetch can have the real cause, for example the login, while the second one is only refused or gives no reason.
        if (exact.Result is null && fetched.Result.ExitCode != 0)
        {
            throw new WorkspacePreparationException(
                $"{GitReason.Describe(args, fetched)}\nThen, for the commit {expected}: {GitReason.Describe(args, exact)}");
        }
        if (exact.Result is { } refused && fetched.Result is { ExitCode: not 0 } first && first.Error.Trim() != refused.Error.Trim())
        {
            exact = exact with { Result = refused with { Error = first.Error.TrimEnd() + "\n" + refused.Error } };
        }
        throw Failed(args, exact);
    }

    /// <summary>Exit 1 is "no" for both commands; any other failure is no answer and stops the preparation.</summary>
    static async Task<bool> IsAncestor(string repo, string commit, string of)
    {
        // merge-base also fails, but not with exit 1, when the repository does not have the commit.
        foreach (var args in (string[][])[["cat-file", "-e", commit], ["merge-base", "--is-ancestor", commit, of]])
        {
            var outcome = await Run(repo, args);
            if (outcome.Result is { ExitCode: 1 }) { return false; }
            if (outcome.Result is not { ExitCode: 0 }) { throw Failed(args, outcome); }
        }
        return true;
    }

    static void VerifySha(string? expected, string actual)
    {
        if (expected is not null && (!JobWorktree.IsCommitSha(expected) || !expected.Equals(actual, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Fetched head does not match the expected SHA.");
        }
    }

    public WorkspaceIntegration? Integration(string key, int memberOrder) => store.Integration(key, memberOrder);

    public async Task<WorkspaceIntegration> IntegrateAsync(string key, int memberOrder, string? artefactFolder = null,
        IReadOnlySet<int>? skippedOrders = null)
    {
        await gate.WaitAsync();
        try
        {
            var workspace = store.Get(key) ?? throw new InvalidOperationException("Workspace missing.");
            if (workspace.RepositoryPath is null || workspace.ReadOnly) { throw new InvalidOperationException("Workspace is not writable Git output."); }
            var member = workspace.Members.Single(m => m.Order == memberOrder);
            foreach (var previous in workspace.Members.Where(m => m.Order < memberOrder && skippedOrders?.Contains(m.Order) != true))
            {
                if (store.Integration(key, previous.Order)?.Applied != true) { throw new InvalidOperationException("Children must integrate in declared order."); }
            }
            await ValidateRemote(Git, workspace.RepositoryPath, workspace.Remote);
            await Clean(workspace.LeadPath, artefactFolder);
            await Clean(member.Path, artefactFolder);
            if (JobWorktree.Branch(workspace.LeadPath) != workspace.InternalBranch || JobWorktree.Branch(member.Path) != member.Branch)
            {
                throw new InvalidOperationException("Workspace branch changed.");
            }
            var child = await Git(member.Path, "rev-parse", "HEAD");
            var head = await Git(workspace.LeadPath, "rev-parse", "HEAD");
            var intent = store.Integration(key, memberOrder);
            if (intent is null)
            {
                await Git(member.Path, "merge-base", "--is-ancestor", workspace.StartingSha!, child);
                var after = await MergeCommitAsync(workspace.LeadPath, head, child, child == workspace.StartingSha, $"Integrate child {memberOrder}");
                intent = new(memberOrder, child, head, after, false);
                store.SaveIntent(key, intent);
            }
            if (intent.ChildHead != child) { throw new InvalidOperationException("Child changed after integration intent."); }
            if (intent.Applied) { return intent; }
            if (head == intent.BeforeSha)
            {
                await Git(workspace.LeadPath, "merge", "--ff-only", intent.AfterSha);
            }
            else if (head != intent.AfterSha) { throw new InvalidOperationException("Lead changed during integration; reconciliation required."); }
            store.MarkApplied(key, memberOrder);
            return intent with { Applied = true };
        }
        finally { gate.Release(); }
    }

    /// <summary>The commit that merges <paramref name="child"/> into <paramref name="head"/>. It moves no ref.</summary>
    static async Task<string> MergeCommitAsync(string leadPath, string head, string child, bool unchanged, string message)
    {
        // Compute in Git's object database. A conflict never dirties the canonical checkout.
        var merged = await JobWorktree.GitOutputAsync(leadPath, GitTimeout, true, CancellationToken.None,
            "merge-tree", "--write-tree", "--name-only", "--no-messages", head, child) ?? "";
        var lines = merged.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 1 || !JobWorktree.IsCommitSha(lines[0]))
        {
            throw new WorkspaceConflictException([.. lines.Skip(1)]);
        }
        return head == child || unchanged ? head : await Git(leadPath, "-c", "user.name=ATF", "-c", "user.email=atf@localhost",
            "commit-tree", lines[0], "-p", head, "-p", child, "-m", message);
    }

    /// <summary>
    /// Puts all unfinished work of a team on the lead branch: commits each dirty checkout and merges each member head.
    /// It creates no integration intent, because the ticket can continue after a failed handover.
    /// </summary>
    public async Task CollectForHandoverAsync(string key)
    {
        await gate.WaitAsync();
        try
        {
            var workspace = store.Get(key) ?? throw new InvalidOperationException("Workspace missing.");
            if (workspace.RepositoryPath is null || workspace.ReadOnly) { throw new InvalidOperationException("Workspace is not writable Git output."); }
            foreach (var member in workspace.Members)
            {
                await CommitAllAsync(member.Path, member.Branch!);
            }
            await CommitAllAsync(workspace.LeadPath, workspace.InternalBranch!);
            foreach (var member in workspace.Members.OrderBy(m => m.Order))
            {
                var child = await Git(member.Path, "rev-parse", "HEAD");
                var head = await Git(workspace.LeadPath, "rev-parse", "HEAD");
                if (await IsAncestorAsync(workspace.LeadPath, child, head)) { continue; }
                var after = await MergeCommitAsync(workspace.LeadPath, head, child, false, $"Integrate child {member.Order}");
                await Git(workspace.LeadPath, "merge", "--ff-only", after);
            }
        }
        finally { gate.Release(); }
    }

    public static async Task<bool> IsAncestorAsync(string path, string commit, string head) =>
        await JobWorktree.RunAsync(path, GitTimeout, CancellationToken.None, "merge-base", "--is-ancestor", commit, head) is { ExitCode: 0 };

    /// <summary>The commit of a local branch; null when the branch does not exist. A failed lookup throws.</summary>
    public static async Task<string?> BranchTipAsync(string path, string branch)
    {
        string[] args = ["rev-parse", "--verify", "--quiet", "refs/heads/" + branch];
        var outcome = await Run(path, args);
        return outcome.Result switch
        {
            { ExitCode: 0 } tip => tip.Output.Trim(),
            { ExitCode: 1 } => null,
            _ => throw new InvalidOperationException(GitReason.Describe(args, outcome)),
        };
    }

    static async Task CommitAllAsync(string path, string branch)
    {
        if (JobWorktree.Branch(path) != branch) { throw new InvalidOperationException($"Workspace branch changed in {path}."); }
        foreach (var marker in (string[])["MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD"])
        {
            if (await JobWorktree.RunAsync(path, GitTimeout, CancellationToken.None, "rev-parse", "--verify", "--quiet", marker) is { ExitCode: 0 })
            {
                throw new InvalidOperationException($"An open merge, cherry-pick or revert remains in {path} ({marker}).");
            }
        }
        var status = await JobWorktree.GitRawAsync(path, GitTimeout, CancellationToken.None,
            "status", "--porcelain=v1", "-z", "--untracked-files=all") ?? throw new InvalidOperationException($"Git status failed in {path}.");
        if (status.Length == 0) { return; }
        // Git reports a nested repository as one untracked folder, and a commit does not contain its files.
        if (status.Split('\0').FirstOrDefault(e => e.StartsWith("?? ", StringComparison.Ordinal) && e.EndsWith('/')) is { } nested)
        {
            throw new InvalidOperationException($"Untracked nested repository {nested[3..]} in {path} cannot be committed.");
        }
        var head = await Git(path, "rev-parse", "HEAD");
        var headTree = await Git(path, "rev-parse", "HEAD^{tree}");
        // The index can hold a version that the working copy does not have, so it gets its own commit first.
        var staged = await HandoverGit(path, "write-tree");
        await HandoverGit(path, "add", "-A");
        var tree = await HandoverGit(path, "write-tree");
        var tip = head;
        if (staged != headTree) { tip = await SaveTree(staged, "chore: save staged work before the machine stops"); }
        if (tree != (tip == head ? headTree : staged)) { tip = await SaveTree(tree, "chore: save unfinished work before the machine stops"); }
        if (tip != head) { await Git(path, "update-ref", "HEAD", tip, head); }

        // commit-tree runs no hook and needs no signature.
        Task<string> SaveTree(string content, string message) => HandoverGit(path, "-c", "user.name=ATF",
            "-c", "user.email=atf@localhost", "commit-tree", content, "-p", tip, "-m", message);
    }

    // The reason reaches the operator, so a failure keeps the text of Git, such as a left index.lock.
    static async Task<string> HandoverGit(string path, params string[] args)
    {
        var outcome = await Run(path, args);
        return outcome.Result is { ExitCode: 0 } result ? result.Output.Trim()
            : throw new InvalidOperationException(GitReason.Describe(args, outcome));
    }

    static async Task Clean(string path, string? artefactFolder)
    {
        if ((await Git(path, "status", "--porcelain", "--untracked-files=all"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(line => !Publication.BranchPublisher.IsStagedArtefact(line, artefactFolder)))
        {
            throw new InvalidOperationException("Integration requires clean committed work; files retained.");
        }
    }

    /// <summary>Explicit document paths only; child namespaces never overwrite lead documents.</summary>
    public void GatherDocuments(string key, int order, IEnumerable<string> relativePaths)
    {
        var workspace = store.Get(key) ?? throw new InvalidOperationException("Workspace missing.");
        var member = workspace.Members.Single(m => m.Order == order);
        foreach (var relative in relativePaths)
        {
            var source = SafePath(member.Path, relative);
            if (Path.GetExtension(source).ToLowerInvariant() is not (".md" or ".html" or ".json"))
            {
                throw new InvalidOperationException("Unsupported text document.");
            }
            var destination = SafePath(workspace.StagingPath, Path.Combine("child-" + order, relative));
            PrivateFiles.CreateDirectory(Path.GetDirectoryName(destination)!);
            // Frozen snapshots are immutable; identical retry is harmless.
            if (new FileInfo(source).Length > 4 * 1024 * 1024) { throw new InvalidOperationException("Document too large."); }
            var bytes = File.ReadAllBytes(source);
            if (File.Exists(destination))
            {
                if (!File.ReadAllBytes(destination).SequenceEqual(bytes)) { throw new InvalidOperationException("Staged document changed."); }
                continue;
            }
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var output = new FileStream(temporary, PrivateFiles.Options(FileMode.CreateNew, FileAccess.Write)))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            File.Move(temporary, destination);
        }
    }

    static string SafePath(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (Path.IsPathRooted(relative) || !full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Document escapes owned directory.");
        }
        for (var path = full; path is not null; path = Path.GetDirectoryName(path))
        {
            if (new FileInfo(path).LinkTarget is not null) { throw new InvalidOperationException("Symlink document path refused."); }
            if (path == Path.GetFullPath(root)) { break; }
        }
        return full;
    }
}

/// <summary>Git could not prepare a workspace. The message is for the ticket: it has the reason, without credentials.</summary>
public sealed class WorkspacePreparationException(string message) : InvalidOperationException(message);

public sealed class WorkspaceConflictException(string[] files) : InvalidOperationException("Child integration conflict: " + string.Join(", ", files))
{
    public IReadOnlyList<string> Files { get; } = files;
}
