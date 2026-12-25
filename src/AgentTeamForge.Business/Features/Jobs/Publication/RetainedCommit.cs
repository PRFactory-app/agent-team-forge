namespace AgentTeamForge.Business.Features.Jobs.Publication;

/// <summary>Finds a frozen commit in the mapped repository and gives it a checkout to publish from.</summary>
public static class RetainedCommit
{
    static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// False only when the commit is provably absent. A repository that cannot be read throws, because
    /// "not found" starts a new implementation and must never follow from an access problem.
    /// </summary>
    public static async Task<bool> ExistsAsync(string repository, string sha, CancellationToken ct = default)
    {
        var common = await Git(repository, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
        var result = await JobWorktree.RunAsync(repository, Timeout, ct, "cat-file", "-e", sha);
        if (result is { ExitCode: 0 }) { return true; }
        if (result is not { ExitCode: 1 } || result.Error.Trim().Length != 0)
        {
            throw new InvalidOperationException("Cannot read the repository to find the finished commit: "
                + RemoteDisplay.RedactText(result?.Error.Trim() ?? "git did not answer"));
        }
        // Git also answers 1, without a message, for an object file that it cannot open.
        try { OpenObjects(Path.Combine(common, "objects"), sha); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Cannot read the repository to find the finished commit: " + ex.Message);
        }
        return false;
    }

    static void OpenObjects(string objects, string sha)
    {
        var pack = Path.Combine(objects, "pack");
        if (Directory.Exists(pack))
        {
            foreach (var file in Directory.EnumerateFiles(pack)) { using var _ = File.OpenRead(file); }
        }
        var fan = Path.Combine(objects, sha[..2]);
        if (Directory.Exists(fan))
        {
            foreach (var _ in Directory.EnumerateFiles(fan)) { } // Throws when the directory is not readable.
        }
    }

    /// <summary>The source lead checkout when it still belongs to the repository; otherwise a new checkout at the commit.</summary>
    public static async Task<string> CheckoutAsync(string repository, string leadPath, string recoveryPath, string branch,
        string sha, CancellationToken ct = default)
    {
        if (Directory.Exists(leadPath)
            && await JobWorktree.GitAsync(leadPath, Timeout, ct, "rev-parse", "--path-format=absolute", "--git-common-dir")
                == await Git(repository, ct, "rev-parse", "--path-format=absolute", "--git-common-dir"))
        {
            return leadPath;
        }
        try
        {
            if (JobWorktree.Prepare(repository, recoveryPath, branch, sha, ct)) { return recoveryPath; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The checkout of the finished commit could not be recovered: " + ex.Message);
        }
        throw new InvalidOperationException("The checkout of the finished commit could not be recovered.");
    }

    static async Task<string> Git(string cwd, CancellationToken ct, params string[] args) =>
        await JobWorktree.GitAsync(cwd, Timeout, ct, args)
        ?? throw new InvalidOperationException("Cannot read the repository to find the finished commit.");
}
