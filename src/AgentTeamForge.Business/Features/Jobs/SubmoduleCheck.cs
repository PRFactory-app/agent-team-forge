using System.Text;
using AgentTeamForge.Business.Features.Agents.Terminals;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>What the submodules of one checkout can lose. Each text starts with the submodule path, relative to the checkout.</summary>
internal sealed record SubmoduleState(bool Present, IReadOnlyList<string> Unknown, IReadOnlyList<string> Undelivered,
    IReadOnlyList<string> Dirty, IReadOnlyList<string> Ignored, IReadOnlyList<string> Trees)
{
    /// <summary>The first reason that stops the removal. Force skips changed, new and ignored files.</summary>
    public (string Reason, IReadOnlyList<string> Details)? Block(string undelivered, bool force)
    {
        var (reason, details) = Unknown.Count != 0 ? (PhaseWorkspaceReasons.GitUnknown, Unknown)
            : Undelivered.Count != 0 ? (undelivered, Undelivered)
            : !force && Dirty.Count != 0 ? (PhaseWorkspaceReasons.Dirty, Dirty)
            : !force && Ignored.Count != 0 ? (PhaseWorkspaceReasons.IgnoredFiles, Ignored)
            : ("", Array.Empty<string>());
        return reason.Length == 0 ? null : (reason, [.. details.Distinct().Take(20)]);
    }
}

/// <summary>
/// Finds the work that a removal of a checkout loses in its submodules: files in the checkout, and commits and stashes in the git data,
/// which git deletes together with the worktree. "Delivered" means that a remote-tracking branch of the submodule contains the commit.
/// </summary>
internal static class SubmoduleCheck
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    // The index list has each tracked file, so it can be larger than the usual cap.
    const int ListCap = 64 * 1024 * 1024;

    /// <summary>Null when git cannot list the checkout itself.</summary>
    public static async Task<SubmoduleState?> ExamineAsync(string checkout, CancellationToken ct)
    {
        var modules = await JobWorktree.GitAsync(checkout, Timeout, ct, "rev-parse", "--path-format=absolute", "--git-path", "modules");
        if (string.IsNullOrEmpty(modules) || await Gitlinks(checkout, ct) is not { } top) { return null; }
        var scan = new Scan(checkout, SandboxedWorktrees.IsRegistered(checkout), ct);
        var present = Directory.Exists(modules);
        foreach (var path in top) { present |= await scan.Submodule(Path.Combine(checkout, path), path); }
        await scan.GitData(modules);
        return new(present, scan.Unknown, scan.Undelivered, scan.Dirty, scan.Ignored, scan.Trees);
    }

    /// <summary>The submodule paths in the index; null when git gave no complete answer.</summary>
    static async Task<string[]?> Gitlinks(string directory, CancellationToken ct)
    {
        var listing = (await JobWorktree.RunCoreAsync(directory, Timeout, null, ListCap, ct, "ls-files", "-s", "-z")).Result;
        if (listing is not { ExitCode: 0 } || Encoding.UTF8.GetByteCount(listing.Output) >= ListCap) { return null; }
        return [.. listing.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry => entry.StartsWith("160000 ", StringComparison.Ordinal))
            .Select(entry => entry[(entry.IndexOf('\t') + 1)..]).Distinct()];
    }

    static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    static string Physical(string path) => PhysicalPath.Resolve(path) ?? Path.GetFullPath(path);

    sealed class Scan(string checkout, bool sandboxed, CancellationToken ct)
    {
        const string NoAnswer = "git gave no answer";
        const string Sandboxed = "ATF does not run git in a submodule of a sandboxed worktree";

        public List<string> Unknown { get; } = [];
        public List<string> Undelivered { get; } = [];
        public List<string> Dirty { get; } = [];
        public List<string> Ignored { get; } = [];
        public List<string> Trees { get; } = [];
        /// <summary>The git directories to examine, each with the submodule path that names it.</summary>
        readonly Dictionary<string, string> gitDirectories = new(StringComparer.Ordinal);
        readonly HashSet<string> walked = new(StringComparer.Ordinal);

        /// <summary>The files of one submodule and of its nested submodules; true when it is checked out.</summary>
        public async Task<bool> Submodule(string directory, string name)
        {
            // An absent path or a link is a change that the status of the parent shows.
            if (IsLink(directory) || !Directory.Exists(directory)) { return false; }
            var marker = Path.Combine(directory, ".git");
            var checkedOut = File.Exists(marker) || Directory.Exists(marker);
            try
            {
                var entries = Directory.EnumerateFileSystemEntries(directory).Select(e => Path.GetFileName(e)!).Order(StringComparer.Ordinal).ToArray();
                if (entries.Length == 0) { return false; }
                if (sandboxed)
                {
                    // The configuration of a submodule can start programs that the agent chose.
                    Unknown.Add($"{name}: {Sandboxed}");
                    return checkedOut;
                }
                if (!checkedOut)
                {
                    Dirty.AddRange(entries.Take(20).Select(e => $"{name}: {e}"));
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Unknown.Add($"{name}: {NoAnswer}");
                return checkedOut;
            }

            var found = await JobWorktree.GitAsync(directory, Timeout, ct, "rev-parse", "--show-toplevel", "--absolute-git-dir");
            if (found?.Split('\n', StringSplitOptions.TrimEntries) is not [var toplevel, var gitDirectory]
                || Path.GetFullPath(toplevel) != Physical(directory))
            {
                Unknown.Add($"{name}: {NoAnswer}");
                return true;
            }
            gitDirectories.TryAdd(Physical(gitDirectory), name);

            var hidden = await PhaseWorkspaceCleanup.HiddenEdits(directory, ct);
            var status = await PhaseWorkspaceCleanup.Listed(directory, ct, "status", "--porcelain", "-z", "--untracked-files=all",
                "--ignore-submodules=dirty");
            var ignored = await WorktreeCleanup.IgnoredEntriesAsync(directory, ct);
            var nested = await Gitlinks(directory, ct);
            if (hidden is null || status is null || ignored is null || nested is null)
            {
                Unknown.Add($"{name}: {NoAnswer}");
                return true;
            }
            Dirty.AddRange(hidden.Select(file => $"{name}: {file}"));
            for (var i = 0; i < status.Length; i++)
            {
                Dirty.Add($"{name}: {status[i][3..]}");
                if (status[i][..2].Contains('R') || status[i][..2].Contains('C')) { i++; } // The next entry is the source path.
            }
            foreach (var entry in ignored)
            {
                var file = entry.TrimEnd('/');
                var disposable = WorktreeCleanup.Disposable.Contains(file.Split('/')[^1], StringComparer.Ordinal);
                if (disposable && IsLink(Path.Combine(directory, file))) { continue; }
                if (disposable && entry.EndsWith('/')) { Trees.Add($"{name}/{file}"); }
                else { Ignored.Add($"{name}: {entry}"); }
            }
            foreach (var path in nested) { await Submodule(Path.Combine(directory, path), $"{name}/{path}"); }
            return true;
        }

        /// <summary>The commits and stashes of all git data, also of a submodule that is no longer checked out.</summary>
        public async Task GitData(string modules)
        {
            var checkedOut = gitDirectories.ToArray();
            await Walk(modules, modules, "", await Paths(checkout));
            foreach (var (gitDirectory, name) in checkedOut)
            {
                var nested = Path.Combine(gitDirectory, "modules");
                await Walk(nested, nested, name + "/", await Paths(Path.Combine(checkout, name)));
            }
            foreach (var (gitDirectory, name) in gitDirectories)
            {
                if (sandboxed)
                {
                    Unknown.Add($"{name}: {Sandboxed}");
                    continue;
                }
                // The work tree of the submodule can be absent, and safe.bareRepository can forbid a bare directory.
                var environment = new Dictionary<string, string>
                {
                    ["GIT_DIR"] = gitDirectory,
                    ["GIT_COMMON_DIR"] = gitDirectory,
                    ["GIT_WORK_TREE"] = gitDirectory,
                };
                async Task<string[]?> Git(params string[] args)
                {
                    var result = (await JobWorktree.RunCoreAsync(gitDirectory, Timeout, environment, JobWorktree.OutputCap, ct, args)).Result;
                    return result is { ExitCode: 0 } ? result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
                }

                var commits = await Git("rev-list", "--max-count=20", "HEAD", "--branches", "--not", "--remotes");
                var stash = await Git("for-each-ref", "--format=%(objectname)", "refs/stash");
                if (commits is null || stash is null) { Unknown.Add($"{name}: {NoAnswer}"); }
                Undelivered.AddRange((commits ?? []).Select(sha => $"{name}: commit {sha}"));
                Undelivered.AddRange((stash ?? []).Select(sha => $"{name}: stash {sha}"));
            }
        }

        /// <summary>The path of each submodule name that the .gitmodules file of a parent defines; empty when there is none.</summary>
        async Task<Dictionary<string, string>> Paths(string parent)
        {
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            var file = Path.Combine(parent, ".gitmodules");
            if (!File.Exists(file)) { return paths; }
            var listing = await JobWorktree.RunAsync(checkout, Timeout, ct, "config", "-z", "-f", file, "--get-regexp", @"^submodule\..*\.path$");
            if (listing is not { ExitCode: 0 }) { return paths; }
            foreach (var entry in listing.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                // Each entry is "submodule.<name>.path", a line break and the path.
                if (entry.Split('\n', 2) is [var key, var path]) { paths[key["submodule.".Length..^".path".Length]] = path; }
            }
            return paths;
        }

        /// <summary>A directory with a HEAD file is git data; a directory above it is a part of a submodule name.</summary>
        async Task Walk(string root, string directory, string prefix, Dictionary<string, string> paths)
        {
            if (!Directory.Exists(directory) || !walked.Add(Physical(directory))) { return; }
            var relative = directory == root ? "" : Path.GetRelativePath(root, directory).Replace(Path.DirectorySeparatorChar, '/');
            // The result gives the path; the name of the git data stays when no definition exists.
            var name = relative.Length == 0 ? prefix.TrimEnd('/') : prefix + paths.GetValueOrDefault(relative, relative);
            try
            {
                if (directory != root && File.Exists(Path.Combine(directory, "HEAD")))
                {
                    var physical = Physical(directory);
                    if (!gitDirectories.TryGetValue(physical, out var known)) { gitDirectories[physical] = known = name; }
                    var nested = Path.Combine(directory, "modules");
                    await Walk(nested, nested, known + "/", await Paths(Path.Combine(checkout, known)));
                    return;
                }
                var entries = new DirectoryInfo(directory).GetFileSystemInfos();
                if (entries.Any(e => e is not DirectoryInfo || e.LinkTarget is not null))
                {
                    Unknown.Add($"{(name.Length == 0 ? "modules" : name)}: {NoAnswer}");
                    return;
                }
                foreach (var entry in entries) { await Walk(root, entry.FullName, prefix, paths); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Unknown.Add($"{(name.Length == 0 ? "modules" : name)}: {NoAnswer}");
            }
        }
    }
}
