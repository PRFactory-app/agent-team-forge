using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Jobs.Publication;
using AgentTeamForge.DAL.Features.Jobs;
using static AgentTeamForge.Business.Features.Jobs.PhaseWorkspaceReasons;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>Why the phase cleanup keeps a workspace, or what it leaves behind. docs/usage.md describes each one.</summary>
public static class PhaseWorkspaceReasons
{
    public const string PhaseUnknown = "phase_unknown";
    public const string Released = "released";
    public const string PhaseNotFinished = "phase_not_finished";
    public const string FinishTimeUnknown = "finish_time_unknown";
    public const string FinishedLessThanOneDay = "finished_less_than_one_day";
    public const string NoRepository = "no_repository";
    public const string JobActive = "job_active";
    public const string AgentLive = "agent_live";
    public const string ExternalMemberOpen = "external_member_open";
    public const string RemoveFailed = "remove_failed";
    public const string NotOwnedPath = "not_owned_path";
    public const string GitUnknown = "git_unknown";
    public const string Dirty = "dirty";
    public const string IgnoredFiles = "ignored_files";
    public const string WorktreeLocked = "worktree_locked";
    public const string NotDelivered = "not_delivered";
    public const string RemoteUnreadable = "remote_unreadable";
    public const string GitRefused = "git_refused";
    public const string StagedDocuments = "staged_documents";
    public const string UnknownFiles = "unknown_files";
    public const string ExaminationFailed = "examination_failed";

    public static readonly string[] All =
    [
        PhaseUnknown, Released, PhaseNotFinished, FinishTimeUnknown, FinishedLessThanOneDay, NoRepository, JobActive, AgentLive,
        ExternalMemberOpen, RemoveFailed, NotOwnedPath, GitUnknown, Dirty, IgnoredFiles, WorktreeLocked, NotDelivered,
        RemoteUnreadable, GitRefused, StagedDocuments, UnknownFiles, ExaminationFailed,
    ];
}

/// <summary>
/// What ATF uploaded for one phase. A name is relative to the ticket folder. A null folder means that the claim cannot be read.
/// </summary>
public sealed record PhaseUploads(string? TicketFolder, IReadOnlySet<(string Name, string Sha256)> Documents,
    IReadOnlySet<(string Name, string Sha256)> Attachments, bool ApprovedMockup = false);

/// <summary>One directory that the phase cleanup examines. Without a workspace snapshot, ATF has no record of its checkouts.</summary>
public sealed record PhaseWorkspaceTarget(string Path, string? Key, WorkspaceSnapshot? Workspace, WorkspaceTeam? Team, string? Error = null);

/// <summary>One file of a checkout that the cleanup deletes. A directory of build output is one entry.</summary>
public sealed record DeletingEntry(string Path, long Length = 0, long Time = 0, string? Link = null, bool Tree = false);

/// <summary>One answer of a remote, kept for one pass; with an error, ATF could not read it.</summary>
public sealed record RemoteBranches(string? DefaultBranch, IReadOnlyList<(string Branch, string Sha)> Heads, string? Error = null);

/// <summary>The remote answers of one pass, and the temporary object stores that hold the history fetched from them.</summary>
public sealed class RemoteCache : IDisposable
{
    internal sealed class History(string? directory, IReadOnlyDictionary<string, string>? environment)
    {
        public string? Directory { get; } = directory;
        /// <summary>Git writes new objects to the temporary directory and reads the repository's objects.</summary>
        public IReadOnlyDictionary<string, string>? Environment { get; } = environment;
        public string? Error { get; set; }
    }

    internal Dictionary<(string Repository, string Remote), RemoteBranches> Branches { get; } = [];
    internal Dictionary<(string Repository, string Remote), History> Histories { get; } = [];

    public void Dispose()
    {
        foreach (var directory in Histories.Values.Select(h => h.Directory).OfType<string>())
        {
            try { PhaseWorkspaceCleanup.Delete(directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // It is in the system temp directory.
        }
        Histories.Clear();
    }
}

[JsonSerializable(typeof(DeletingEntry[]))]
internal partial class DeletingJson : JsonSerializerContext;

/// <summary>
/// Removes the checkouts of one finished phase when nothing of value would be lost: all checkouts of the workspace, or none.
/// Each checkout moves to a private path before ATF deletes it, so an interrupted deletion is not mistaken for a user's change.
/// Git cannot move a checkout with submodules, so ATF renames its directory.
/// </summary>
public sealed class PhaseWorkspaceCleanup(JobStore jobs, PRFactoryWorkspaceStore workspaces, PRFactoryTeamStore teams,
    PRFactoryAuthorityStore authorities, PRFactoryHandoverStore handovers, PRFactoryPublicationStore publications,
    WorktreeCleanup worktrees, string workspaceRoot, Func<string, Guid, PhaseUploads> uploads, TimeProvider? clock = null) : IDisposable
{
    const string Removing = ".removing-";
    const string Manifest = "repositories.json";
    /// <summary>The downloaded mockup in a workspace root; ATF owns it only when the phase's claim has a version.</summary>
    public const string ApprovedMockup = "approved-mockup.html";
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    static readonly TimeSpan RemoteTimeout = TimeSpan.FromMinutes(2);
    static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    // One workspace at a time, so the daily pass and a command pass can run together.
    readonly SemaphoreSlim gate = new(1);
    readonly TimeProvider clock = clock ?? TimeProvider.System;

    public string Root { get; } = Path.GetFullPath(workspaceRoot);

    public void Dispose() => gate.Dispose();

    /// <summary>Where a checkout is, in relation to its recorded path.</summary>
    enum Place { Original, Missing, Moved, Deleting, Deleted }

    sealed class Checkout(string path, string? branch)
    {
        public string Path { get; } = path;
        public string? Branch { get; } = branch;
        public string Private { get; } = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, Removing + System.IO.Path.GetFileName(path));
        public Place Place { get; set; }
        public string? Head { get; set; }
        /// <summary>Git refuses to move or remove a checkout with submodules.</summary>
        public bool Submodules { get; set; }
        /// <summary>The ignored build-output directories: each one is a single entry of the file list.</summary>
        public HashSet<string> Trees { get; } = new(StringComparer.Ordinal);
    }

    sealed record Block(string Reason, IReadOnlyList<string>? Details = null, bool Submodule = false);

    /// <summary>Secondary workspaces come before their primary, which can only go after them.</summary>
    public IReadOnlyList<PhaseWorkspaceTarget> List()
    {
        var targets = new List<PhaseWorkspaceTarget>();
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in workspaces.List())
        {
            if (row.Workspace is not { } workspace)
            {
                targets.Add(new(row.Key, row.Key, null, row.Team, "The stored workspace record cannot be read."));
                continue;
            }
            named.Add(Path.GetFullPath(workspace.Root));
            if (Directory.Exists(workspace.Root)) { targets.Add(new(workspace.Root, row.Key, workspace, row.Team)); }
        }
        if (Directory.Exists(Root))
        {
            foreach (var directory in Directory.GetDirectories(Root).Where(d => !named.Contains(d)).Order(StringComparer.Ordinal))
            {
                PhaseWorkspaceTarget target;
                try { target = Publication(directory) ?? new(directory, null, null, null); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { target = new(directory, null, null, null, Text(ex.Message)); }
                targets.Add(target);
            }
        }
        return [.. targets.OrderByDescending(t => t.Workspace?.Root.Length ?? 0).ThenBy(t => t.Key ?? t.Path, StringComparer.Ordinal)];
    }

    /// <summary>A publication Retry has a checkout, a publication row and no workspace row.</summary>
    PhaseWorkspaceTarget? Publication(string directory)
    {
        var name = Path.GetFileName(directory);
        if (!name.StartsWith("publish-", StringComparison.Ordinal) || !Guid.TryParse(name["publish-".Length..], out var id)) { return null; }
        var lead = Path.Combine(directory, "lead");
        var rows = publications.ForLeadPath(lead).Where(r => r.Intent.WorkItemId == id).ToArray();
        if (rows.Length == 0) { return null; }
        var intent = rows[0].Intent;
        var repository = workspaces.Removal(intent.WorkspaceKey)?.RepositoryPath;
        if (repository is null && Directory.Exists(lead))
        {
            var common = JobWorktree.GitAsync(lead, Timeout, CancellationToken.None, "rev-parse", "--path-format=absolute", "--git-common-dir")
                .GetAwaiter().GetResult();
            repository = common is null ? null : Path.GetFileName(common) == ".git" ? Path.GetDirectoryName(common) : common;
        }
        if (repository is null) { return null; }
        var snapshot = new WorkspaceSnapshot(intent.WorkspaceKey, intent.RepositoryId, intent.Remote, repository, null, intent.BaseSha, null,
            $"atf/publish/{id:N}", intent.PublishBranch, directory, lead, Path.Combine(directory, "documents"), false, []);
        return new(directory, intent.WorkspaceKey, snapshot, workspaces.Team(intent.Server, id, intent.WorkspaceKey));
    }

    public async Task<WorktreeCleanupResult> ExamineAsync(PhaseWorkspaceTarget target, bool dryRun,
        RemoteCache remotes, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var (result, submodule) = await Examine(target, dryRun, remotes, ct);
            // An earlier removal that failed can be the cause of what this examination sees, but not of what is in a submodule.
            if (submodule || result.Outcome != "kept" || target.Key is null || workspaces.Removal(target.Key)?.Error is not { } error) { return result; }
            var reason = result.Reason is NotOwnedPath or GitUnknown ? RemoveFailed : result.Reason;
            var details = result.Details ?? [];
            if (!details.Contains(error)) { details = reason == RemoveFailed ? [error, .. details] : [.. details, error]; }
            return result with { Reason = reason, Details = details };
        }
        finally { gate.Release(); }
    }

    /// <summary>The result, and whether a submodule is the reason for it.</summary>
    async Task<(WorktreeCleanupResult Result, bool Submodule)> Examine(PhaseWorkspaceTarget target, bool dryRun, RemoteCache remotes,
        CancellationToken ct)
    {
        (WorktreeCleanupResult, bool) Done(WorktreeCleanupResult result) => (result, false);
        (WorktreeCleanupResult, bool) Kept(string reason, IReadOnlyList<string>? details = null) =>
            Done(new(target.Path, null, "kept", reason, details is null ? null : [.. details.Take(20)]));
        (WorktreeCleanupResult, bool) Stopped(Block block) => (Kept(block.Reason, block.Details).Item1, block.Submodule);

        // 1. The records. These checks start no git process.
        if (target.Error is not null) { return Kept(ExaminationFailed, [target.Error]); }
        if (target is not { Workspace: { } workspace, Key: { } key, Team: { State: { } state, Server: { } server, WorkItemId: { } id } team })
        {
            return Kept(PhaseUnknown);
        }
        if (team.Released) { return Kept(Released); }
        if (state != "completed") { return Kept(PhaseNotFinished, [state]); }
        if (!DateTimeOffset.TryParse(team.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var finished))
        {
            return Kept(FinishTimeUnknown);
        }
        if (clock.GetUtcNow() < finished + Retention)
        {
            return Kept(FinishedLessThanOneDay, [(finished + Retention).ToString("O", CultureInfo.InvariantCulture)]);
        }
        if (workspace.RepositoryPath is not { } repository) { return Kept(NoRepository); }

        var root = Path.GetFullPath(workspace.Root);
        var staging = Path.GetFullPath(workspace.StagingPath);
        Checkout[] checkouts =
        [
            .. workspace.Members.OrderBy(m => m.Order).Select(m => new Checkout(Path.GetFullPath(m.Path), m.Branch)),
            new Checkout(Path.GetFullPath(workspace.LeadPath), workspace.InternalBranch),
        ];
        if (Unowned(key, server, id, root, [staging, .. checkouts.SelectMany(c => new[] { c.Path, c.Private })]) is { } unowned)
        {
            return Kept(NotOwnedPath, [unowned]);
        }

        // 2. Nobody uses it.
        if (Use(server, id, root) is { } used) { return Kept(used.Reason, used.Details); }

        // 3. All checkouts, before any removal.
        var removal = workspaces.Removal(key);
        var evidence = uploads(server, id);
        foreach (var checkout in checkouts)
        {
            if (await Inspect(checkout, key, repository, staging, evidence, removal, dryRun, ct) is { } block)
            {
                return Stopped(block);
            }
        }

        var listed = await RegisteredAsync(repository, ct);
        var present = checkouts.Where(c => c.Place != Place.Missing || listed?.Contains(Physical(c.Path)) == true).ToArray();

        // 4. Each commit is on the remote, or a record proves that it was.
        if (present.Length != 0 && await Delivery(workspace, repository, server, id, present, remotes, ct) is { } undelivered)
        {
            return Kept(undelivered.Reason, undelivered.Details);
        }

        var stagedStays = !AllUploaded(staging, evidence);
        // The files that ATF wrote into the root itself; they go when nothing else is left.
        var mockup = Path.Combine(root, ApprovedMockup);
        string[] own = evidence.ApprovedMockup && !IsLink(mockup) ? [Path.Combine(root, Manifest), mockup] : [Path.Combine(root, Manifest)];
        if (dryRun)
        {
            // A refusal of git to move a checkout with submodules leaves a record, and a real run now removes such a checkout.
            if (removal is not null && (checkouts.Any(c => c.Place is Place.Moved or Place.Deleting or Place.Deleted)
                || !checkouts.Any(c => c.Submodules)))
            {
                return Kept(RemoveFailed, [removal.Error ?? "A real run will complete the removal."]);
            }
            if (present.Length != 0)
            {
                return Done(new(target.Path, null, "would_remove", stagedStays ? StagedDocuments : null, stagedStays ? [staging] : null));
            }
            var (rest, restDetails) = Remainder(root, staging, stagedStays, own);
            return rest is null ? Done(new(target.Path, null, "would_remove")) : Kept(rest, restDetails);
        }

        // 7. The removal: children first, the lead last.
        if (present.Length != 0)
        {
            if (Use(server, id, root) is { } late) { return Kept(late.Reason, late.Details); }
            workspaces.BeginRemoval(key, repository, clock.GetUtcNow());
            foreach (var checkout in checkouts)
            {
                if (await Remove(checkout, key, repository, staging, evidence, ct) is { } block) { return Stopped(block); }
            }
        }

        // 8. The rest of the root.
        if (!stagedStays && Directory.Exists(staging)) { Directory.Delete(staging, recursive: true); }
        if (Directory.EnumerateFileSystemEntries(root).All(e => own.Contains(e) && File.Exists(e)))
        {
            foreach (var file in own) { File.Delete(file); }
        }
        if (!Directory.EnumerateFileSystemEntries(root).Any()) { Directory.Delete(root); }
        workspaces.EndRemoval(key);
        if (!Directory.Exists(root)) { return Done(new(target.Path, null, "removed")); }
        var (reason, details) = Remainder(root, staging, stagedStays, own);
        // A secondary workspace that stays keeps the root; it is not an unknown file.
        if (present.Length != 0 && reason == UnknownFiles && !stagedStays && OnlyWorkspaces(root, own)) { reason = null; details = null; }
        return Done(new(target.Path, null, present.Length != 0 ? "removed" : "kept", reason, details));
    }

    /// <summary>Why the root stays after its checkouts are gone; a null reason when it can go.</summary>
    static (string? Reason, IReadOnlyList<string>? Details) Remainder(string root, string staging, bool stagedStays, string[] own)
    {
        if (stagedStays) { return (StagedDocuments, [staging]); }
        string[] other = [.. Directory.EnumerateFileSystemEntries(root)
            .Where(e => e != staging && !own.Contains(e)).Select(e => Path.GetFileName(e)!).Order(StringComparer.Ordinal).Take(20)];
        return other.Length == 0 ? (null, null) : (UnknownFiles, other);
    }

    bool OnlyWorkspaces(string root, string[] own)
    {
        var roots = workspaces.List().Select(r => r.Workspace?.Root).OfType<string>().Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
        return Directory.EnumerateFileSystemEntries(root).All(e => roots.Contains(e) || own.Contains(e));
    }

    /// <summary>The first path that the cleanup must not touch: outside the workspace root, a link, or a file where a directory belongs.</summary>
    string? Unowned(string key, string server, Guid id, string root, string[] paths)
    {
        var parent = Path.GetDirectoryName(root);
        // A secondary workspace is inside the root of its own primary workspace.
        var secondary = key.StartsWith($"{server}|{id:D}|", StringComparison.Ordinal)
            && workspaces.Get($"{server}|{id:D}") is { } primary && parent == Path.GetFullPath(primary.Root)
            && Path.GetDirectoryName(parent) == Root;
        if (parent != Root && !secondary || IsLink(root)) { return root; }
        return paths.FirstOrDefault(p => Path.GetDirectoryName(p) != root || IsLink(p) || File.Exists(p));
    }

    static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    Block? Use(string server, Guid id, string root)
    {
        var owned = authorities.OwnedTurns(server, id).Select(jobs.GetJob).OfType<JobRecord>().ToList();
        owned.AddRange(jobs.GetJobsUnder(root));
        if (PhysicalPath.Resolve(root) is { } physical && physical != root) { owned.AddRange(jobs.GetJobsUnder(physical)); }
        var (reason, ids) = worktrees.InUse(owned.DistinctBy(j => j.JobId));
        if (reason is not null) { return new(reason, reason == AgentLive ? ["stop_agent first"] : ids); }
        if (authorities.Read(server).Any(a => a.WorkItemId == id && a.Stopping)) { return new(JobActive, ["a stop is not confirmed"]); }
        string[] open = [.. teams.ExternalMembers(server, id).Where(m => !m.Closed).Select(m => m.Member)];
        return open.Length == 0 ? null : new(ExternalMemberOpen, open);
    }

    /// <summary>The file checks of one checkout. A real run moves an interrupted, not yet deleted checkout back first.</summary>
    async Task<Block?> Inspect(Checkout checkout, string key, string repository, string staging, PhaseUploads evidence,
        WorkspaceRemoval? removal, bool dryRun, CancellationToken ct)
    {
        var moved = removal is not null && Directory.Exists(checkout.Private);
        var original = Directory.Exists(checkout.Path);
        // A directory at the original path gets the usual checks, whatever an old record says.
        var deleting = removal?.DeletingPath == checkout.Private && (moved || !original);
        if (moved && original) { return new(RemoveFailed, [checkout.Private, checkout.Path]); }
        if (deleting)
        {
            // Do not run git here: its own files can be gone. The stored list is the evidence.
            checkout.Place = moved ? Place.Deleting : Place.Deleted;
            return moved ? Compare(checkout.Private, removal!.DeletingEntries) : null;
        }
        if (moved)
        {
            checkout.Place = Place.Moved;
            if (dryRun) { return new(RemoveFailed, [removal!.Error ?? "A real run will continue the removal.", checkout.Private]); }
            if (await MoveBack(repository, checkout, ct) is { } refused)
            {
                workspaces.FailRemoval(key, refused);
                return new(RemoveFailed, [refused, checkout.Private]);
            }
            original = true;
        }
        if (!original) { checkout.Place = Place.Missing; return null; }
        checkout.Place = Place.Original;
        return await Files(checkout, staging, evidence, ct);
    }

    /// <summary>Tracked changes and each untracked or ignored file that stops the removal, plus the checks of the checkout itself.</summary>
    static async Task<Block?> Files(Checkout checkout, string staging, PhaseUploads evidence, CancellationToken ct)
    {
        var path = checkout.Path;
        Block Unknown() => new(GitUnknown, [path]);
        var toplevel = await JobWorktree.GitAsync(path, Timeout, ct, "rev-parse", "--show-toplevel");
        if (toplevel is not { Length: > 0 }) { return Unknown(); }
        if (PhysicalPath.Resolve(path) is not { } physical || Path.GetFullPath(toplevel) != physical) { return new(NotOwnedPath, [path]); }
        // First: git status in the checkout runs git in its submodules.
        if (await SubmoduleCheck.ExamineAsync(path, ct) is not { } submodules) { return Unknown(); }
        checkout.Submodules = submodules.Present;
        if (submodules.Block(NotDelivered, force: false) is { } stopped) { return new(stopped.Reason, stopped.Details, Submodule: true); }
        checkout.Trees.UnionWith(submodules.Trees);
        checkout.Head = await JobWorktree.GitAsync(path, Timeout, ct, "rev-parse", "--verify", "HEAD");
        var hidden = await HiddenEdits(path, ct);
        if (hidden is null) { return Unknown(); }
        var status = await Listed(path, ct, "status", "--porcelain", "-z", "--untracked-files=all", "--ignore-submodules=dirty");
        var ignored = await WorktreeCleanup.IgnoredEntriesAsync(path, ct);
        if (checkout.Head is null || status is null || ignored is null) { return Unknown(); }

        // An unreadable claim: all of docs/tickets is the ticket folder, and nothing in it counts as uploaded.
        var folder = evidence.TicketFolder ?? "docs/tickets";
        var dirty = new List<string>(hidden);
        var kept = new List<string>();
        var untracked = new HashSet<string>(StringComparer.Ordinal);
        bool InTicket(string name) => name.StartsWith(folder + "/", StringComparison.Ordinal) || name.TrimEnd('/') == folder;

        for (var i = 0; i < status.Length; i++)
        {
            var (code, name) = (status[i][..2], status[i][3..]);
            if (code != "??")
            {
                dirty.Add(name);
                if (code.Contains('R') || code.Contains('C')) { i++; } // The next entry is the source path.
                continue;
            }
            untracked.Add(name);
            if (!InTicket(name) && !Staged(staging, path, name) && !BranchPublisher.IsGeneratedUntracked("?? " + name)) { dirty.Add(name); }
        }

        var ticket = await Listed(path, ct, "ls-files", "--others", "-z", "--", ":(top,literal)" + folder);
        if (ticket is null) { return Unknown(); }
        foreach (var name in ticket)
        {
            var full = Path.Combine(path, name);
            if (File.Exists(full) && !IsLink(full)
                && (evidence.TicketFolder is not null && Uploaded(evidence, full, name) || Staged(staging, path, name)))
            {
                continue;
            }
            (untracked.Contains(name) ? dirty : kept).Add(name);
        }

        foreach (var name in ignored)
        {
            if (InTicket(name)) { continue; } // Each file of the ticket folder is examined above.
            var directory = name.EndsWith('/');
            var last = name.TrimEnd('/').Split('/')[^1];
            var disposable = WorktreeCleanup.Disposable.Contains(last, StringComparer.Ordinal);
            if (directory && (folder + "/").StartsWith(name, StringComparison.Ordinal))
            {
                var inside = await Listed(path, ct, "ls-files", "--others", "-z", "--", ":(top,literal)" + name.TrimEnd('/'));
                if (inside is null) { return Unknown(); }
                kept.AddRange(inside.Where(f => !InTicket(f) && !f.Split('/')[..^1].Any(p => WorktreeCleanup.Disposable.Contains(p, StringComparer.Ordinal))));
                continue;
            }
            // A link loses no content when it goes; a regular file does, whatever its name.
            if (IsLink(Path.Combine(path, name.TrimEnd('/'))) && (disposable || name == ".tools")) { continue; }
            if (directory && disposable) { checkout.Trees.Add(name.TrimEnd('/')); continue; }
            kept.Add(name);
        }

        if (dirty.Count != 0) { return new(Dirty, [.. dirty.Distinct().Take(20)]); }
        if (kept.Count != 0) { return new(IgnoredFiles, [.. kept.Distinct().Take(20)]); }
        var locked = await JobWorktree.GitAsync(path, Timeout, ct, "rev-parse", "--git-path", "locked");
        if (locked is null) { return Unknown(); }
        return File.Exists(Path.Combine(path, locked)) ? new(WorktreeLocked, [$"{path} is locked"]) : null;
    }

    /// <summary>
    /// The edits of files with the index flag assume-unchanged or skip-worktree, which git status does not show. Git compares these files
    /// again with a copy of the index, so the user's index does not change. Null when git could not compare them.
    /// </summary>
    internal static async Task<string[]?> HiddenEdits(string path, CancellationToken ct)
    {
        // The list has each tracked file, so it can be larger than the usual cap.
        const int listCap = 64 * 1024 * 1024;
        var listing = (await JobWorktree.RunCoreAsync(path, Timeout, null, listCap, ct, "ls-files", "-v", "-s", "-z")).Result;
        if (listing is not { ExitCode: 0 } || Encoding.UTF8.GetByteCount(listing.Output) >= listCap) { return null; }

        // An entry is "<tag> <mode> <sha> <stage><TAB><path>": a lower-case tag is assume-unchanged, S is skip-worktree.
        var flagged = new List<(string Info, string Name)>();
        foreach (var entry in listing.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (!char.IsAsciiLetterLower(entry[0]) && entry[0] != 'S') { continue; }
            var name = entry[(tab + 1)..];
            var full = Path.Combine(path, name);
            // A sparse checkout leaves a skipped file absent, and an absent file has no content to lose.
            if (char.ToUpperInvariant(entry[0]) == 'S' && !File.Exists(full) && !Directory.Exists(full) && !IsLink(full)) { continue; }
            var fields = entry[2..tab].Split(' ');
            flagged.Add(($"{fields[0]},{fields[1]}", name));
        }
        if (flagged.Count == 0) { return []; }

        var index = await JobWorktree.GitAsync(path, Timeout, ct, "rev-parse", "--path-format=absolute", "--git-path", "index");
        if (index is null) { return null; }
        var temporary = Directory.CreateTempSubdirectory("atf-index-").FullName;
        try
        {
            var copy = Path.Combine(temporary, "index");
            File.Copy(index, copy);
            var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = copy };
            async Task<string?> Git(params string[] args)
            {
                var result = (await JobWorktree.RunCoreAsync(path, Timeout, environment, listCap, ct, args)).Result;
                return result is { ExitCode: 0 } ? result.Output : null;
            }

            // A new entry from the same blob has no flags and no file times, so git reads the content of the file.
            foreach (var chunk in flagged.Chunk(100))
            {
                string[] entries = [.. chunk.SelectMany(f => new[] { "--cacheinfo", $"{f.Info},{f.Name}" })];
                if (await Git(["-c", "core.splitIndex=false", "update-index", "--add", .. entries]) is null) { return null; }
            }
            if (await Git("-c", "core.splitIndex=false", "update-index", "-q", "--unmerged", "--refresh") is null) { return null; }
            if (await Git("diff-files", "--name-only", "-z") is not { } changed) { return null; }
            var names = flagged.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            return [.. changed.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(names.Contains)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    /// <summary>The NUL-separated entries of a git command; null when git gave no complete answer.</summary>
    internal static async Task<string[]?> Listed(string path, CancellationToken ct, params string[] args)
    {
        var output = await JobWorktree.GitRawAsync(path, Timeout, ct, args);
        return output is null || Encoding.UTF8.GetByteCount(output) >= JobWorktree.OutputCap ? null
            : output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>An identical copy of a child document is in the staged documents folder, so its text is not lost.</summary>
    static bool Staged(string staging, string checkout, string name)
    {
        var file = Path.Combine(checkout, name);
        if (!Directory.Exists(staging) || !File.Exists(file) || IsLink(file)) { return false; }
        return Directory.EnumerateDirectories(staging, "child-*").Select(child => Path.Combine(child, name))
            .Any(copy => File.Exists(copy) && !IsLink(copy) && File.ReadAllBytes(copy).AsSpan().SequenceEqual(File.ReadAllBytes(file)));
    }

    /// <summary>A file matches only directly in the ticket folder, or directly in its attachments folder.</summary>
    static bool Uploaded(PhaseUploads evidence, string file, string name)
    {
        if (evidence.TicketFolder is not { } folder || !name.StartsWith(folder + "/", StringComparison.Ordinal)) { return false; }
        var relative = name[(folder.Length + 1)..];
        var bytes = File.ReadAllBytes(file);
        // A document was uploaded as text, which lost one byte order mark; an attachment was uploaded byte for byte.
        var text = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes.AsSpan();
        return evidence.Documents.Contains((relative, Convert.ToHexStringLower(SHA256.HashData(text))))
            || evidence.Attachments.Contains((relative, Convert.ToHexStringLower(SHA256.HashData(bytes))));
    }

    static bool AllUploaded(string staging, PhaseUploads evidence) => !Directory.Exists(staging)
        || Entries(staging, []).All(entry => entry.Link is null && entry.Path.IndexOf('/') is var slash and > 0
            && Uploaded(evidence, Path.Combine(staging, entry.Path), entry.Path[(slash + 1)..]));

    /// <summary>The files below a directory. A link is one entry and is not followed.</summary>
    internal static IReadOnlyList<DeletingEntry> Entries(string root, IReadOnlyCollection<string> trees)
    {
        var found = new List<DeletingEntry>();
        var pending = new Stack<string>([root]);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                var name = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (name == ".git") { continue; } // git's own link file
                if (entry.LinkTarget is { } link) { found.Add(new(name, Link: link)); }
                else if (entry is DirectoryInfo)
                {
                    if (trees.Contains(name)) { found.Add(new(name, Tree: true)); }
                    else { pending.Push(entry.FullName); }
                }
                else { found.Add(new(name, ((FileInfo)entry).Length, entry.LastWriteTimeUtc.Ticks)); }
            }
        }
        return found;
    }

    internal static string Serialize(IReadOnlyList<DeletingEntry> entries) =>
        JsonSerializer.Serialize([.. entries], DeletingJson.Default.DeletingEntryArray);

    /// <summary>The new or changed files of a directory against its stored list; a missing file is the result of the deletion.</summary>
    static string[] Changed(string directory, IReadOnlyList<DeletingEntry> before)
    {
        var known = before.ToDictionary(e => e.Path, StringComparer.Ordinal);
        var trees = before.Where(e => e.Tree).Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        return [.. Entries(directory, trees).Where(e => !known.TryGetValue(e.Path, out var old) || old != e).Select(e => e.Path).Take(20)];
    }

    static Block? Compare(string directory, string? stored)
    {
        DeletingEntry[]? entries = null;
        try { entries = stored is null ? null : JsonSerializer.Deserialize(stored, DeletingJson.Default.DeletingEntryArray); }
        catch (JsonException) { }
        if (entries is null) { return new(RemoveFailed, ["The stored file list cannot be read.", directory]); }
        var changed = Changed(directory, entries);
        return changed.Length == 0 ? null : new(Dirty, changed);
    }

    async Task<Block?> Delivery(WorkspaceSnapshot workspace, string repository, string server, Guid id, Checkout[] checkouts,
        RemoteCache remotes, CancellationToken ct)
    {
        var known = new List<string?> { workspace.BaseSha };
        if (handovers.Wip(workspace.Key) is { State: "reported", Receipt.Length: > 0 } wip) { known.Add(wip.HeadSha); }
        if (Guid.TryParse(workspace.RepositoryId, out var repositoryId))
        {
            known.AddRange(publications.VerifiedFor(server, id, repositoryId).Select(p => p.HeadSha));
        }
        var missing = new List<string>();
        RemoteBranches? remote = null;
        string? unread = null;
        foreach (var checkout in checkouts)
        {
            var path = checkout.Place == Place.Original ? checkout.Path : repository;
            string[] revisions =
            [
                .. checkout.Place == Place.Original ? ["HEAD"] : Array.Empty<string>(),
                .. checkout.Branch is { } branch ? ["refs/heads/" + branch] : Array.Empty<string>(),
            ];
            if (revisions.Length == 0) { continue; }
            var left = await Unknown(path, revisions, known, ct);
            if (left is { Length: > 0 })
            {
                remote ??= await Remote(repository, workspace.Remote, remotes, ct);
                var accepted = remote.Heads.Where(h => h.Branch.StartsWith("wip/", StringComparison.Ordinal)
                    || h.Branch == workspace.PublishBranch || h.Branch == remote.DefaultBranch).ToArray();
                List<string?> delivered = [.. known, .. accepted.Select(h => h.Sha)];
                left = await Unknown(path, revisions, delivered, ct);
                // A branch that moved on has a tip that the repository does not have; its history tells what it contains.
                if (left is { Length: > 0 } && remote.Error is null)
                {
                    var history = await Fetched(repository, workspace.Remote, accepted, remotes, ct);
                    unread = history.Error;
                    if (history.Environment is not null) { left = await Unknown(path, revisions, delivered, ct, history.Environment); }
                }
            }
            if (left is null) { return new(GitUnknown, [path]); }
            missing.AddRange(left);
        }
        if (missing.Count == 0) { return null; }
        return (remote?.Error ?? unread) is { } error ? new(RemoteUnreadable, [error]) : new(NotDelivered, [.. missing.Distinct().Take(20)]);
    }

    /// <summary>The commits of these revisions that no known SHA and no fetched ATF ref contains.</summary>
    static async Task<string[]?> Unknown(string path, string[] revisions, List<string?> known, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        string[] args =
        [
            "rev-list", "--max-count=20", "--ignore-missing", .. revisions, "--not",
            .. known.OfType<string>().Where(JobWorktree.IsCommitSha),
            "--glob=refs/atf/workspace-start/*", "--glob=refs/atf/base-refresh/*",
        ];
        var result = (await JobWorktree.RunCoreAsync(path, Timeout, environment, JobWorktree.OutputCap, ct, args)).Result;
        return result is { ExitCode: 0 } ? result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
    }

    /// <summary>
    /// Fetches the accepted branches whose tips are not local into a temporary object store, once per pass. It writes no object and no
    /// ref into the repository, so a dry run changes nothing.
    /// </summary>
    static async Task<RemoteCache.History> Fetched(string repository, string? recorded, (string Branch, string Sha)[] accepted,
        RemoteCache remotes, CancellationToken ct)
    {
        var key = (repository, recorded ?? "");
        if (!remotes.Histories.TryGetValue(key, out var history))
        {
            var objects = await JobWorktree.GitAsync(repository, Timeout, ct, "rev-parse", "--path-format=absolute", "--git-path", "objects");
            if (objects is null) { return new(null, null) { Error = $"git gave no answer for {repository}" }; }
            var directory = Directory.CreateTempSubdirectory("atf-fetch-").FullName;
            remotes.Histories[key] = history = new(directory, new Dictionary<string, string>
            {
                ["GIT_OBJECT_DIRECTORY"] = directory,
                ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = objects,
            });
        }
        if (history.Error is not null) { return history; }

        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in accepted.Select(h => h.Sha).Where(JobWorktree.IsCommitSha).Chunk(200))
        {
            var found = (await JobWorktree.RunCoreAsync(repository, Timeout, history.Environment, JobWorktree.OutputCap, ct,
                ["rev-list", "--no-walk", "--ignore-missing", .. chunk])).Result;
            if (found is { ExitCode: 0 }) { present.UnionWith(found.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); }
        }
        foreach (var chunk in accepted.Where(h => !present.Contains(h.Sha)).Chunk(100))
        {
            string[] args =
            [
                "fetch", "--quiet", "--no-tags", "--no-write-fetch-head", "--no-prune", "--no-recurse-submodules", "--no-auto-maintenance",
                "--refmap=", "origin", .. chunk.Select(h => "refs/heads/" + h.Branch),
            ];
            var outcome = await JobWorktree.RunCoreAsync(repository, RemoteTimeout, history.Environment, JobWorktree.OutputCap, ct, args);
            if (outcome.Result is not { ExitCode: 0 })
            {
                history.Error = GitReason.Describe(args, outcome);
                break;
            }
        }
        return history;
    }

    static async Task<RemoteBranches> Remote(string repository, string? recorded, RemoteCache remotes, CancellationToken ct)
    {
        if (remotes.Branches.TryGetValue((repository, recorded ?? ""), out var known)) { return known; }
        return remotes.Branches[(repository, recorded ?? "")] = await Read();

        async Task<RemoteBranches> Read()
        {
            static RemoteBranches Failed(string error) => new(null, [], error);
            if (await JobWorktree.GitAsync(repository, Timeout, ct, "remote", "get-url", "origin") is not { } origin || origin != recorded)
            {
                return Failed("origin is not the recorded remote");
            }
            string[] args = ["ls-remote", "--symref", "origin", "HEAD", "refs/heads/*"];
            var outcome = await JobWorktree.RunCoreAsync(repository, RemoteTimeout, ct, args);
            if (outcome.Result is not { ExitCode: 0 } result) { return Failed(GitReason.Describe(args, outcome)); }
            if (Encoding.UTF8.GetByteCount(result.Output) >= JobWorktree.OutputCap) { return Failed("the list of remote branches is not complete"); }
            string? defaultBranch = null;
            var heads = new List<(string, string)>();
            foreach (var line in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split('\t');
                if (parts is [var symref, "HEAD"] && symref.StartsWith("ref: refs/heads/", StringComparison.Ordinal))
                {
                    defaultBranch = symref["ref: refs/heads/".Length..];
                }
                else if (parts is [var sha, var name] && name.StartsWith("refs/heads/", StringComparison.Ordinal))
                {
                    heads.Add((name["refs/heads/".Length..], sha));
                }
            }
            return new(defaultBranch, heads);
        }
    }

    static string Physical(string path) => PhysicalPath.Resolve(Path.GetDirectoryName(path)!) is { } parent
        ? Path.Combine(parent, Path.GetFileName(path)) : path;

    /// <summary>The physical paths of the worktrees that git has registered; null when git gave no answer.</summary>
    static async Task<HashSet<string>?> RegisteredAsync(string repository, CancellationToken ct) =>
        (await JobWorktree.GitAsync(repository, Timeout, ct, "worktree", "list", "--porcelain"))?.Split('\n')
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(line => Path.GetFullPath(line["worktree ".Length..].Trim())).ToHashSet(StringComparer.Ordinal);

    /// <summary>`git worktree` under the repository lock; the redacted reason when it did not succeed.</summary>
    static async Task<(string? Error, bool Locked)> Worktree(string repository, CancellationToken ct, params string[] args)
    {
        var common = await JobWorktree.GitAsync(repository, Timeout, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
        if (string.IsNullOrEmpty(common)) { return ($"git gave no answer for {repository}", false); }
        IDisposable held;
        try { held = await WorktreeLock.AcquireAsync(common, ct); }
        catch (TimeoutException ex) { return (ex.Message, true); }
        using (held)
        {
            var outcome = await JobWorktree.RunCoreAsync(repository, TimeSpan.FromMinutes(5), ct, args);
            return outcome.Result is { ExitCode: 0 } ? (null, false) : (GitReason.Describe(args, outcome), false);
        }
    }

    static async Task<string?> MoveBack(string repository, Checkout checkout, CancellationToken ct)
    {
        if ((await RegisteredAsync(repository, ct))?.Contains(Physical(checkout.Private)) == true)
        {
            return (await Worktree(repository, ct, "worktree", "move", "--", checkout.Private, checkout.Path)).Error;
        }
        return MoveDirectory(checkout.Private, checkout.Path);
    }

    static string? MoveDirectory(string from, string to)
    {
        try { Directory.Move(from, to); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Text(ex.Message); }
        return null;
    }

    /// <summary>The move of a checkout with submodules, which git refuses. It keeps the lock protection of git.</summary>
    static async Task<(string Reason, string Error)?> Rename(string repository, Checkout checkout, CancellationToken ct)
    {
        var common = await JobWorktree.GitAsync(repository, Timeout, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
        if (string.IsNullOrEmpty(common)) { return (GitUnknown, $"git gave no answer for {repository}"); }
        IDisposable held;
        try { held = await WorktreeLock.AcquireAsync(common, ct); }
        catch (TimeoutException ex) { return (WorktreeLocked, ex.Message); }
        using (held)
        {
            var locked = await JobWorktree.GitAsync(checkout.Path, Timeout, ct, "rev-parse", "--git-path", "locked");
            if (locked is null) { return (GitUnknown, $"git gave no answer for {checkout.Path}"); }
            if (File.Exists(Path.Combine(checkout.Path, locked))) { return (WorktreeLocked, $"{checkout.Path} is locked"); }
            return MoveDirectory(checkout.Path, checkout.Private) is { } error ? (RemoveFailed, error) : null;
        }
    }

    async Task<Block?> Remove(Checkout checkout, string key, string repository, string staging, PhaseUploads evidence, CancellationToken ct)
    {
        Block Fail(string reason, string error, string path)
        {
            workspaces.FailRemoval(key, error);
            return new(reason, [error, path]);
        }

        if (checkout.Place is Place.Original or Place.Moved)
        {
            var head = checkout.Head;
            checkout.Trees.Clear();
            if (await Files(checkout, staging, evidence, ct) is { } block) { return block; }
            var entries = Entries(checkout.Path, checkout.Trees);
            // The list is older than these checks: a file that changes from here on differs after the move.
            if (await Files(checkout, staging, evidence, ct) is { } changedSince) { return changedSince; }
            if (head is not null && checkout.Head != head) { return new(NotDelivered, [checkout.Head!]); }
            if (checkout.Submodules)
            {
                if (await Rename(repository, checkout, ct) is { } failed) { return Fail(failed.Reason, failed.Error, checkout.Path); }
            }
            else
            {
                var (refused, locked) = await Worktree(repository, ct, "worktree", "move", "--", checkout.Path, checkout.Private);
                if (refused is not null) { return Fail(locked ? WorktreeLocked : GitRefused, refused, checkout.Path); }
            }
            var changed = Changed(checkout.Private, entries);
            if (changed.Length != 0)
            {
                var back = checkout.Submodules ? MoveDirectory(checkout.Private, checkout.Path)
                    : (await Worktree(repository, ct, "worktree", "move", "--", checkout.Private, checkout.Path)).Error;
                if (back is { } stuck)
                {
                    return Fail(RemoveFailed, stuck, checkout.Private);
                }
                return new(Dirty, changed);
            }
            workspaces.BeginDelete(key, checkout.Private, Serialize(entries));
            checkout.Place = Place.Deleting;
        }

        var registered = checkout.Path;
        if (checkout.Place is Place.Deleting or Place.Deleted)
        {
            // A renamed checkout is still registered at its recorded path.
            if ((await RegisteredAsync(repository, ct))?.Contains(Physical(checkout.Private)) == true) { registered = checkout.Private; }
            if (checkout.Place == Place.Deleting)
            {
                try { Delete(checkout.Private); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Fail(RemoveFailed, Text(ex.Message), checkout.Private);
                }
            }
        }
        // The directory is gone, so git removes only its administrative files; the branch stays.
        if ((await RegisteredAsync(repository, ct))?.Contains(Physical(registered)) == true)
        {
            var (refused, locked) = await Worktree(repository, ct, "worktree", "remove", "--", registered);
            if (refused is not null) { return Fail(locked ? WorktreeLocked : GitRefused, refused, registered); }
        }
        if (checkout.Place is Place.Deleting or Place.Deleted) { workspaces.EndDelete(key); }
        return null;
    }

    /// <summary>Deletes a checkout; .NET does not follow links here.</summary>
    internal static void Delete(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows refuses to delete a read-only file.
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*",
                new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                file.IsReadOnly = false;
            }
        }
        Directory.Delete(directory, recursive: true);
    }

    static string Text(string message) => GitReason.Of(message) ?? "no reason";
}
