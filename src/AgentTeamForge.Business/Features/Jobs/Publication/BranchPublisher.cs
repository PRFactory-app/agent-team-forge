using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;

namespace AgentTeamForge.Business.Features.Jobs.Publication;

/// <summary>
/// Projection of slice 5's persisted canonical workspace, not a workspace creator.
/// Caller must quiesce all writers and finish integration/finalization before calling.
/// </summary>
public sealed record PublicationRequest(string PublicationId, string Server, Guid WorkItemId, Guid LeaseToken,
    string MachineId, string JobId, string RepositoryId, string WorkspaceKey, string LeadPath,
    string Remote, string InternalBranch, string PublishBranch, string BaseSha,
    string Type, bool ReadOnly = false, bool ProjectInit = false, string? ArtefactFolder = null, string? ReplaceUpTo = null);

/// <summary>Return false without invoking the effect if current server authority is unconfirmed/fenced.</summary>
public delegate Task<bool> PublicationAuthority(Guid workItemId, Func<Task> effect, CancellationToken cancellationToken);

public sealed class BranchPublisher(PRFactoryPublicationStore store, PublicationAuthority authority,
    DurabilityCheckpoints? checkpoints = null) : IDisposable
{
    readonly SemaphoreSlim gate = new(1, 1);
    public void Dispose() => gate.Dispose();

    public static bool ShouldPublish(PublicationRequest request) =>
        ShouldPublish(request.ReadOnly, request.ProjectInit, request.Type);

    public static bool ShouldPublish(bool readOnly, bool projectInit, string? type) => !readOnly && type != "ConflictReview" &&
        (projectInit || type is "Implementation" or "CodeReview" or "CustomStep" or "ConflictResolution");

    /// <summary>Freeze every repository head before a caller starts any push.</summary>
    public async Task<PublicationReceipt?> FreezeAsync(PublicationRequest request, CancellationToken ct = default)
    {
        if (!ShouldPublish(request)) { return null; }
        await gate.WaitAsync(ct);
        try { return await FreezeCore(request, ct); }
        finally { gate.Release(); }
    }

    public async Task<PublicationReceipt?> PublishAsync(PublicationRequest request, CancellationToken ct = default)
    {
        if (!ShouldPublish(request)) { return null; }
        await gate.WaitAsync(ct);
        try
        {
            return await PushCore(request, await FreezeCore(request, ct), request.Remote, ct);
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Publishes a commit that an earlier work item froze. The request names the new publication; its lead checkout only has to
    /// share the repository that holds the commit, so no clean tree or checked-out branch is required.
    /// </summary>
    public async Task<PublicationReceipt> PublishRetainedAsync(PublicationRequest request, string headSha, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var saved = store.Get(request.PublicationId) ?? store.SaveIntent(Intent(request, headSha, null));
            if (saved.Intent.HeadSha != headSha || saved.Intent.PublishBranch != request.PublishBranch || saved.Intent.Remote != request.Remote)
            {
                throw new InvalidOperationException("Publication identity or frozen output changed; reconciliation required.");
            }
            checkpoints?.Hit("publication.after-intent");
            await Git(request.LeadPath, ct, "check-ref-format", "refs/heads/" + request.PublishBranch);
            await ValidateRemote(request, ct);
            // "origin" was just checked against the approved remote, so git applies the same URL configuration that was checked.
            return await PushCore(request, saved, "origin", ct);
        }
        finally { gate.Release(); }
    }

    async Task<PublicationReceipt> PushCore(PublicationRequest request, PublicationReceipt saved, string remote, CancellationToken ct)
    {
        var intent = saved.Intent;
        var head = intent.HeadSha;
        var current = await RemoteHead(request, remote, ct);
        if (current != head)
        {
            // An acknowledged receipt is historical evidence, not permission to overwrite later work.
            if (saved.VerifiedAt is not null) { throw new InvalidOperationException("Published remote SHA changed; reconciliation required."); }
            await ValidateRemote(request, ct);
            string[] lease = request.ReplaceUpTo is { } upTo ? [await Lease(request, current, upTo, ct)] : [];
            var allowed = await authority(request.WorkItemId, async () =>
            {
                await Git(request.LeadPath, ct, ["push", "--no-follow-tags", .. lease, "--", remote,
                    head + ":refs/heads/" + request.PublishBranch]);
            }, ct);
            if (!allowed) { throw new InvalidOperationException("Publication authority is not confirmed."); }
            checkpoints?.Hit("publication.after-push");
        }
        if (await RemoteHead(request, remote, CancellationToken.None) != head)
        {
            throw new InvalidOperationException("Remote SHA does not match frozen publication head; reconciliation required.");
        }
        checkpoints?.Hit("publication.before-receipt");
        return store.Verify(intent);
    }

    // History is replaced only while the branch has no commit beyond the named one; the lease holds the head that was read.
    static async Task<string> Lease(PublicationRequest request, string? current, string upTo, CancellationToken ct)
    {
        if (current is null || !current.Equals(upTo, StringComparison.OrdinalIgnoreCase)
            && await JobWorktree.RunAsync(request.LeadPath, TimeSpan.FromMinutes(2), ct,
                ["merge-base", "--is-ancestor", current, upTo]) is not { ExitCode: 0 })
        {
            throw new InvalidOperationException(current is null ? "The remote branch does not exist; nothing was pushed."
                : $"The remote branch has another commit ({current}); it stays unchanged.");
        }
        return $"--force-with-lease=refs/heads/{request.PublishBranch}:{current}";
    }

    static PublicationIntent Intent(PublicationRequest request, string head, string? expectedRemote) => new(request.PublicationId,
        request.Server, request.WorkItemId, request.LeaseToken, request.MachineId, request.JobId, request.RepositoryId,
        request.WorkspaceKey, request.LeadPath, request.Remote, request.InternalBranch, request.PublishBranch, request.BaseSha, head, expectedRemote);

    async Task<PublicationReceipt> FreezeCore(PublicationRequest request, CancellationToken ct)
    {
        var cwd = request.LeadPath;
        await Git(cwd, ct, "check-ref-format", "refs/heads/" + request.PublishBranch);
        await Git(cwd, ct, "check-ref-format", "refs/heads/" + request.InternalBranch);
        if (await Git(cwd, ct, "symbolic-ref", "HEAD") != "refs/heads/" + request.InternalBranch)
        {
            throw new InvalidOperationException("Canonical lead branch changed.");
        }
        var dirty = string.Join('\n', (await Git(cwd, ct, "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !IsStagedArtefact(line, request.ArtefactFolder) && !IsGeneratedUntracked(line)));
        if (dirty.Length != 0) { throw new InvalidOperationException("Publication requires committed output. Dirty files:\n" + dirty); }
        var head = await Git(cwd, ct, "rev-parse", "--verify", "HEAD^{commit}");
        var prior = store.Get(request.PublicationId);
        // FULL SQLite durability before any contact with the remote, so a failed publication keeps the finished commit.
        var saved = store.SaveIntent(Intent(request, head, prior?.Intent.ExpectedRemoteSha));
        checkpoints?.Hit("publication.after-intent");
        await ValidateRemote(request, ct);
        await RemoteHead(request, request.Remote, ct); // Every repository of a set must be readable before the first push.
        return saved;
    }

    // Untracked phase documents and allowlisted attachment outputs are uploaded separately.
    // Tracked changes there still count as dirty.
    public static bool IsStagedArtefact(string porcelain, string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !porcelain.StartsWith("?? ", StringComparison.Ordinal)) { return false; }
        var prefix = folder.Replace('\\', '/').Trim('/') + "/";
        var path = porcelain[3..].Trim('"');
        // Only the exact collector locations qualify. Never hide source files or arbitrary
        // nested directories merely because the claim names their ancestor as the folder.
        if (prefix == "/" || Path.IsPathRooted(folder) || prefix.Contains("..", StringComparison.Ordinal)
            || !path.StartsWith(prefix, StringComparison.Ordinal)) { return false; }
        var relative = path[prefix.Length..];
        return !relative.Contains('/') && Path.GetExtension(path).ToLowerInvariant() is ".md" or ".html"
            || relative.StartsWith("attachments/", StringComparison.Ordinal)
            && !relative["attachments/".Length..].Contains('/') && AttachmentFiles.MediaType(path) is not null;
    }

    // Git status already honours .gitignore, .git/info/exclude and core.excludesFile.
    // Only discard untracked build output: a tracked change always requires a commit.
    // Names that also hold real source (bin/, build/, dist/, coverage/, obj/) are left to
    // the repository's own ignore rules, so a forgotten source file there still blocks.
    public static bool IsGeneratedUntracked(string porcelain)
    {
        if (!porcelain.StartsWith("?? ", StringComparison.Ordinal)) { return false; }
        var path = porcelain[3..].Trim('"').Replace('\\', '/');
        var parts = path.Split('/');
        if (parts[..^1].Any(part => part is "__pycache__" or ".pytest_cache" or "node_modules" or
                ".venv" or ".mypy_cache" or ".ruff_cache" or ".tox" or ".nox" or ".next" or
                ".turbo" or ".parcel-cache" or "htmlcov")) { return true; }
        var name = parts[^1];
        return name.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase) ||
            name is ".coverage" or "coverage.xml" or "lcov.info" ||
            name.StartsWith(".coverage.", StringComparison.Ordinal) ||
            name.EndsWith(".lcov", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".gcda", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".gcno", StringComparison.OrdinalIgnoreCase);
    }

    static async Task ValidateRemote(PublicationRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Remote) || request.Remote.StartsWith('-'))
        {
            throw new InvalidOperationException("Publication remote identity mismatch.");
        }
        var fetch = await Git(request.LeadPath, ct, "remote", "get-url", "--all", "origin");
        var push = await Git(request.LeadPath, ct, "remote", "get-url", "--push", "--all", "origin");
        if (fetch != request.Remote || push != request.Remote)
        {
            var (kind, actual) = fetch != request.Remote ? ("fetch", fetch) : ("push", push);
            throw new InvalidOperationException($"Publication remote identity mismatch: expected {Redact(request.Remote)}, origin {kind} URL is {Redact(actual)}."
                + (kind == "push" ? " Push is disabled or redirected for origin." : ""));
        }
        // Match worker's invariant: local destinations must be bare, never another working checkout.
        var local = request.Remote.StartsWith("file://", StringComparison.Ordinal) ? new Uri(request.Remote).LocalPath : request.Remote;
        if (!local.Contains(':') && !local.Contains("://", StringComparison.Ordinal))
        {
            var path = Path.GetFullPath(local, request.LeadPath);
            if (await Git(path, ct, "rev-parse", "--is-bare-repository") != "true")
            {
                throw new InvalidOperationException("Local publication remote must be bare.");
            }
        }
    }

    /// <summary>Removes the user-info part (user name, password or token), the query and the fragment of each URL line, so an error text never holds credentials.</summary>
    internal static string Redact(string urls) => string.Join('\n', urls.Split('\n').Select(url =>
    {
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        var start = scheme < 0 ? 0 : scheme + 3;
        var end = url.IndexOf('/', start);
        if (end < 0) { end = url.Length; }
        var at = end > start ? url.LastIndexOf('@', end - 1, end - start) : -1;
        var bare = at < 0 ? url : url[..start] + url[(at + 1)..];
        var cut = bare.IndexOfAny(['?', '#']);
        return cut < 0 ? bare : bare[..cut];
    }));

    static async Task<string?> RemoteHead(PublicationRequest request, string remote, CancellationToken ct)
    {
        var reference = "refs/heads/" + request.PublishBranch;
        var output = await Git(request.LeadPath, ct, "ls-remote", "--refs", "--", remote, reference);
        if (output.Length == 0) { return null; }
        var parts = output.Split('\t');
        if (parts.Length != 2 || parts[1] != reference) { throw new InvalidOperationException("Ambiguous remote publication ref."); }
        return parts[0];
    }

    const int MaxReasonChars = 1000;

    static async Task<string> Git(string cwd, CancellationToken ct, params string[] args)
    {
        var result = await JobWorktree.RunAsync(cwd, TimeSpan.FromMinutes(2), ct, args);
        if (result is { ExitCode: 0 }) { return result.Output.Trim(); }
        // Redact the full text first: a cut could leave a credential without the part that identifies it.
        var reason = GitReason.Redact(result?.Error.Trim() ?? "");
        if (reason.Length > MaxReasonChars) { reason = reason[..MaxReasonChars]; }
        throw new InvalidOperationException($"Git {args[0]} failed; publication retained for retry."
            + (reason.Length == 0 ? "" : "\n" + reason));
    }
}
