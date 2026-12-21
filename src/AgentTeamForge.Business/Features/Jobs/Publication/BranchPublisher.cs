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
    string Type, bool ReadOnly = false, bool ProjectInit = false, string? ArtefactFolder = null);

/// <summary>Return false without invoking the effect if current server authority is unconfirmed/fenced.</summary>
public delegate Task<bool> PublicationAuthority(Guid workItemId, Func<Task> effect, CancellationToken cancellationToken);

public sealed class BranchPublisher(PRFactoryPublicationStore store, PublicationAuthority authority,
    DurabilityCheckpoints? checkpoints = null) : IDisposable
{
    readonly SemaphoreSlim gate = new(1, 1);
    public void Dispose() => gate.Dispose();

    public static bool ShouldPublish(PublicationRequest request) =>
        ShouldPublish(request.ReadOnly, request.ProjectInit, request.Type);

    public static bool ShouldPublish(bool readOnly, bool projectInit, string? type) => !readOnly &&
        (projectInit || type is "Implementation" or "CodeReview" or "CustomStep");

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
            var saved = await FreezeCore(request, ct);
            var intent = saved.Intent;
            var head = intent.HeadSha;
            var remoteHead = await RemoteHead(request, ct);
            if (remoteHead != head)
            {
                // An acknowledged receipt is historical evidence, not permission to overwrite later work.
                if (saved.VerifiedAt is not null) { throw new InvalidOperationException("Published remote SHA changed; reconciliation required."); }
                await ValidateRemote(request, ct);
                var allowed = await authority(request.WorkItemId, async () =>
                {
                    await Git(request.LeadPath, ct, "push", "--no-follow-tags", "--", request.Remote,
                        head + ":refs/heads/" + request.PublishBranch);
                }, ct);
                if (!allowed) { throw new InvalidOperationException("Publication authority is not confirmed."); }
                checkpoints?.Hit("publication.after-push");
            }
            if (await RemoteHead(request, CancellationToken.None) != head)
            {
                throw new InvalidOperationException("Remote SHA does not match frozen publication head; reconciliation required.");
            }
            checkpoints?.Hit("publication.before-receipt");
            return store.Verify(intent);
        }
        finally { gate.Release(); }
    }

    async Task<PublicationReceipt> FreezeCore(PublicationRequest request, CancellationToken ct)
    {
        var cwd = request.LeadPath;
        await Git(cwd, ct, "check-ref-format", "refs/heads/" + request.PublishBranch);
        await Git(cwd, ct, "check-ref-format", "refs/heads/" + request.InternalBranch);
        await ValidateRemote(request, ct);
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
        var remoteHead = await RemoteHead(request, ct);
        var intent = new PublicationIntent(request.PublicationId, request.Server, request.WorkItemId, request.LeaseToken,
            request.MachineId, request.JobId, request.RepositoryId, request.WorkspaceKey, cwd, request.Remote,
            request.InternalBranch, request.PublishBranch, request.BaseSha, head, prior is null ? remoteHead : prior.Intent.ExpectedRemoteSha);
        var saved = store.SaveIntent(intent); // FULL SQLite durability before any push.
        checkpoints?.Hit("publication.after-intent");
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
    internal static bool IsGeneratedUntracked(string porcelain)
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

    static async Task<string?> RemoteHead(PublicationRequest request, CancellationToken ct)
    {
        var reference = "refs/heads/" + request.PublishBranch;
        var output = await Git(request.LeadPath, ct, "ls-remote", "--refs", "--", request.Remote, reference);
        if (output.Length == 0) { return null; }
        var parts = output.Split('\t');
        if (parts.Length != 2 || parts[1] != reference) { throw new InvalidOperationException("Ambiguous remote publication ref."); }
        return parts[0];
    }

    static async Task<string> Git(string cwd, CancellationToken ct, params string[] args) =>
        await JobWorktree.GitAsync(cwd, TimeSpan.FromMinutes(2), ct, args) ??
        throw new InvalidOperationException($"Git {args[0]} failed; publication retained for retry.");
}
