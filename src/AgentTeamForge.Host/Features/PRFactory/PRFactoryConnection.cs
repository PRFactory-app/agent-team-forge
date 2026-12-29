using AgentTeamForge.Business;
using AgentTeamForge.DAL.Files;
using AgentTeamForge.Host.Transport;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.DAL.Features.External;

namespace AgentTeamForge.Host.Features.PRFactory;

// Remote/BaseBranch pin the approved origin URL and base; when absent they are read from the checkout once and recorded.
public sealed record RepositoryMapping(Guid Id, string Directory, string[]? ExternalMembers = null,
    string? Remote = null, string? BaseBranch = null);
public sealed record PRFactorySettings(string Url, RepositoryMapping[] Repositories,
    bool TenantWideToken = false, bool RepoLess = true, string? CaFile = null, string? GitHubUser = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(PRFactorySettings))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(PRFactoryServerLimit))]
[JsonSerializable(typeof(PRFactoryLink))]
internal sealed partial class PRFactorySettingsJson : JsonSerializerContext;

/// <summary>Owner-private, opt-in connector settings. The token is kept apart from printable settings.</summary>
public static class PRFactoryConnection
{
    const string SettingsName = "prfactory.json";
    const string TokenName = "prfactory.token";
    const string RejectedName = "prfactory.rejected";
    const string JoinsName = "prfactory-joins.json";
    const string LimitName = "prfactory-limit.json";
    // Who approved the `atf login` device link; not secret. Its presence marks the token file as a linked credential.
    const string LinkName = "prfactory-link.json";
    const string IntakeOffName = "prfactory-intake-off";

    public static int Run(StateDirectory state, string action, IReadOnlyDictionary<string, string> options, IReadOnlyList<string> args, TextReader tokenInput)
    {
        switch (action)
        {
            case "connect":
                return Connect(state, options, args, tokenInput);
            case "disconnect":
                // An upgraded installation loses the proof of its old fingerprint with the settings, so it is saved first.
                if (HasSettings(state))
                {
                    try { PRFactoryMachineIdentity.Ensure(state); }
                    catch (StateDirectoryException ex) { Console.Error.WriteLine($"warning: {ex.Message}"); }
                }
                File.Delete(Path.Combine(state.Path, SettingsName));
                File.Delete(Path.Combine(state.Path, TokenName));
                File.Delete(Path.Combine(state.Path, RejectedName));
                File.Delete(Path.Combine(state.Path, JoinsName));
                File.Delete(Path.Combine(state.Path, LimitName));
                File.Delete(Path.Combine(state.Path, LinkName));
                Console.WriteLine("PRFactory disconnected.");
                return 0;
            case "release":
                return Release(state, args);
            case "status":
                var settings = LoadSettings(state);
                if (settings is null)
                {
                    Console.WriteLine("PRFactory disabled.");
                    return PrintFences(state);
                }
                Console.WriteLine($"PRFactory enabled: {settings.Url}");
                if (IntakeIsOff(state))
                {
                    Console.WriteLine("Intake: off (atf drain prepared this machine for a stop). Run atf start to turn it on.");
                }
                try { PRFactoryMachineIdentity.Read(state); }
                catch (StateDirectoryException ex) { Console.WriteLine($"Machine identity unusable; this machine is not registered: {ex.Message}"); }
                if (LoadLink(state) is { } link)
                {
                    Console.WriteLine($"Linked with atf login: {link.TenantName} as {link.ApprovedBy}");
                }
                Console.WriteLine($"Repo-less intake: {(settings.TenantWideToken && settings.RepoLess ? "enabled (declared tenant-wide token)" : "disabled")}");
                if (settings.CaFile is not null)
                {
                    Console.WriteLine($"Extra CA file: {settings.CaFile}");
                }
                if (settings.GitHubUser is not null)
                {
                    Console.WriteLine($"GitHub user for pull requests: {settings.GitHubUser}");
                }
                foreach (var repository in settings.Repositories)
                {
                    Console.WriteLine($"{repository.Id:D}={repository.Directory}");
                    if (repository.ExternalMembers is { Length: > 0 })
                    {
                        Console.WriteLine($"  external members: {string.Join(", ", repository.ExternalMembers)}");
                    }
                }
                var limitPath = Path.Combine(state.Path, LimitName);
                if (File.Exists(limitPath)
                    && JsonSerializer.Deserialize(StateDirectory.ReadPrivateFile(limitPath), PRFactorySettingsJson.Default.PRFactoryServerLimit) is { } limit)
                {
                    Console.WriteLine($"Server limit: {limit.Active}/{limit.Max} active work items"
                        + (limit.AtCap ? " (intake paused)" : "") + $", seen {limit.At:u}");
                }
                var joinsPath = Path.Combine(state.Path, JoinsName);
                if (File.Exists(joinsPath))
                {
                    var prompts = JsonSerializer.Deserialize(StateDirectory.ReadPrivateFile(joinsPath), PRFactorySettingsJson.Default.StringArray) ?? [];
                    // An older version also saved fence lines here; the daemon's current fences replace them.
                    foreach (var prompt in prompts.Where(p => !p.Contains(": reconciliation needed", StringComparison.Ordinal)))
                    {
                        Console.WriteLine(prompt);
                    }
                }
                var listed = PrintFences(state);
                if (File.Exists(Path.Combine(state.Path, RejectedName)))
                {
                    Console.WriteLine("Worker token rejected; run atf login again, or reconnect with a valid token.");
                }
                return listed;
            default:
                Console.Error.WriteLine("usage: atf prfactory connect|disconnect|status|release [options]");
                return 64;
        }
    }

    /// <summary>
    /// Prints the daemon's current fenced items and returns the status exit code. The daemon owns the database, and a
    /// read command must not start it: that would start queued agent work.
    /// </summary>
    static int PrintFences(StateDirectory state)
    {
        if (!File.Exists(state.Database))
        {
            return 0;
        }
        string reason;
        try
        {
            var response = new IpcClient(state, new SpikeLimits(), TimeSpan.FromSeconds(10))
                .SendAsync(new IpcRequest { Op = IpcProtocol.PRFactoryFences }, CancellationToken.None).GetAwaiter().GetResult();
            if (response is { Ok: true, Fences: { } lines })
            {
                foreach (var line in lines)
                {
                    Console.WriteLine(line);
                }
                return 0;
            }
            reason = response.Error == IpcProtocol.DaemonUnavailable
                ? "the ATF daemon is not running; run atf start"
                : response.Error ?? "no list in the daemon's answer";
        }
        catch (Exception ex) when (ex is IOException or StateDirectoryException)
        {
            reason = ex.Message;
        }
        Console.Error.WriteLine($"error: the fenced work items could not be listed ({reason})");
        return 1;
    }

    /// <summary>Reads a line without echo; Ctrl+C aborts (null). Keys come from <paramref name="readKey"/> so tests can fake them.</summary>
    internal static string? ReadSecret(Func<ConsoleKeyInfo> readKey)
    {
        var buffer = new StringBuilder();
        while (true)
        {
            var key = readKey();
            if (key.Key == ConsoleKey.Enter)
            {
                return buffer.ToString();
            }
            if (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control))
            {
                return null;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length > 0)
                {
                    buffer.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                buffer.Append(key.KeyChar);
            }
        }
    }

    static int Connect(StateDirectory state, IReadOnlyDictionary<string, string> options, IReadOnlyList<string> args, TextReader tokenInput)
    {
        if (options.ContainsKey("token"))
        {
            // Command-line arguments are world-readable through ps and /proc.
            Console.Error.WriteLine("error: --token is not accepted; pipe the worker token on stdin");
            return 64;
        }
        // A credential from `atf login` belongs to the server it was linked with; that server is the default --url.
        var saved = LoadSettings(state);
        var linked = LoadLink(state) is not null ? saved : null;
        if ((options.TryGetValue("url", out var requested) ? requested : saved?.Url) is not { } given || ServerUrl(given) is not { } url)
        {
            Console.Error.WriteLine("error: require an HTTPS --url");
            return 64;
        }
        string? caFile = null;
        if (options.TryGetValue("ca-file", out var caPath))
        {
            caFile = CaFile(caPath);
            if (caFile is null)
            {
                Console.Error.WriteLine("error: --ca-file must be a readable PEM file with at least one certificate");
                return 64;
            }
        }
        // The linked credential is never sent to another server; it is reused only for the server that issued it.
        var reuse = linked is not null && linked.Url == url;
        // A reconnect to the same server changes only what is given again. Repository IDs and options of another server do not apply.
        var kept = saved?.Url == url ? saved : null;
        caFile ??= kept?.CaFile;
        var gitHubUser = kept?.GitHubUser;
        if (options.TryGetValue("github-user", out var login))
        {
            if (!PRFactoryPullRequests.IsGitHubLogin(login))
            {
                Console.Error.WriteLine("error: --github-user must be a GitHub login");
                return 64;
            }
            gitHubUser = login;
        }
        string? token;
        // The linked credential is reused without reading stdin; --replace-token asks for a new one instead.
        var usedLink = reuse && !options.ContainsKey("replace-token");
        if (usedLink)
        {
            token = ReadToken(state, url);
            Console.Error.WriteLine("Using the credential from atf login.");
        }
        else if (ReferenceEquals(tokenInput, Console.In) && !Console.IsInputRedirected)
        {
            Console.Error.Write("PRFactory worker token: ");
            token = ReadSecret(() => Console.ReadKey(intercept: true));
            Console.Error.WriteLine();
        }
        else
        {
            token = tokenInput.ReadLine();
        }
        token = token?.Trim();
        if (string.IsNullOrEmpty(token) || token.Any(char.IsControl))
        {
            Console.Error.WriteLine("error: enter a nonempty worker token (prompt, or pipe it on stdin)");
            return 64;
        }

        var specs = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--repo" && i + 1 < args.Count)
            {
                specs.Add(args[++i]);
            }
        }
        var mappings = new List<RepositoryMapping>();
        foreach (var spec in specs)
        {
            var split = spec.IndexOf('=');
            if (split < 1 || !Guid.TryParse(spec[..split], out var id) || id == Guid.Empty || split == spec.Length - 1)
            {
                return InvalidMapping();
            }
            var path = Path.GetFullPath(spec[(split + 1)..]);
            if (!System.IO.Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null || mappings.Any(m => m.Id == id))
            {
                return InvalidMapping();
            }
            // The pinned remote and base belong to the checkout, so they survive only when the directory is the same.
            var known = kept?.Repositories.FirstOrDefault(r => r.Id == id);
            mappings.Add(known is null ? new(id, path) : known.Directory == path ? known : new(id, path, known.ExternalMembers));
        }
        mappings.InsertRange(0, kept?.Repositories.Where(r => mappings.All(m => m.Id != r.Id)).ToArray() ?? []);
        // `atf login` saved a tenant-wide scope: a linked credential covers every repository of the workspace, including later ones.
        var tenantWide = options.TryGetValue("token-scope", out var scope) ? scope == "tenant-wide" : kept?.TenantWideToken ?? false;
        var repoLess = options.TryGetValue("repo-less", out var enabled) ? enabled != "false" : kept?.RepoLess ?? true;
        if (scope is not (null or "tenant-wide" or "repository") || enabled is not (null or "true" or "false"))
        {
            Console.Error.WriteLine("error: --token-scope tenant-wide|repository and --repo-less true|false");
            return 64;
        }
        if (mappings.Count == 0 && !(tenantWide && repoLess))
        {
            return InvalidMapping();
        }

        var externalSpecs = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--external" && i + 1 < args.Count)
            {
                externalSpecs.Add(args[++i]);
            }
        }

        var renewed = new HashSet<Guid>();
        foreach (var spec in externalSpecs)
        {
            var split = spec.IndexOf(':');
            if (split < 1 || !Guid.TryParse(spec[..split], out var id) || split == spec.Length - 1
                || !System.Text.RegularExpressions.Regex.IsMatch(spec[(split + 1)..], "^[A-Za-z0-9_-]{1,64}$"))
            {
                return InvalidMapping();
            }

            var index = mappings.FindIndex(m => m.Id == id);
            // The members given now replace the kept ones of that repository.
            if (index >= 0 && renewed.Add(id)) { mappings[index] = mappings[index] with { ExternalMembers = null }; }
            if (index < 0 || mappings[index].ExternalMembers?.Contains(spec[(split + 1)..], StringComparer.Ordinal) == true)
            {
                return InvalidMapping();
            }

            mappings[index] = mappings[index] with { ExternalMembers = [.. mappings[index].ExternalMembers ?? [], spec[(split + 1)..]] };
        }

        var settings = new PRFactorySettings(url, [.. mappings], tenantWide, repoLess, caFile, gitHubUser);
        // Before the settings: without an identity, saved settings mean a connection that an older version made.
        PRFactoryMachineIdentity.Ensure(state);
        // Publish the token first; a daemon racing this write sees either the old
        // configuration or the new token, and never a partial private file.
        WritePrivate(Path.Combine(state.Path, TokenName), BoundToken(url, token));
        WritePrivate(Path.Combine(state.Path, SettingsName), JsonSerializer.SerializeToUtf8Bytes(settings, PRFactorySettingsJson.Default.PRFactorySettings));
        File.Delete(Path.Combine(state.Path, RejectedName));
        File.Delete(Path.Combine(state.Path, JoinsName));
        if (!usedLink) { File.Delete(Path.Combine(state.Path, LinkName)); } // A pasted token is not the linked credential.
        Console.WriteLine("PRFactory enabled. The daemon will register this machine and poll for work items.");
        return 0;
    }

    /// <summary>Forgets a fenced team (atomic in the database, safe while the daemon runs) so the next poll re-claims the item.</summary>
    static int Release(StateDirectory state, IReadOnlyList<string> args)
    {
        var raw = args.Skip(2).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal) && Guid.TryParse(a, out _));
        if (raw is null)
        {
            Console.Error.WriteLine("usage: atf prfactory release <work-item-id> [--state-dir DIR]");
            return 64;
        }
        var id = Guid.Parse(raw);
        var settings = LoadSettings(state);
        if (!File.Exists(state.Database))
        {
            Console.Error.WriteLine("error: no ATF database in this state directory");
            return 1;
        }
        var teams = new PRFactoryTeamStore(JobDatabase.Open(state.Database, TimeSpan.FromSeconds(10)));
        var server = teams.ServerOf(id, settings?.Url);
        IReadOnlyList<PRFactoryReleaseResult> blockers = [];
        var result = server is null ? PRFactoryReleaseResult.NotFound : teams.ReleaseFenced(server, id, out blockers);
        var item = $"work item {id:D} of {server}";
        if (result == PRFactoryReleaseResult.NotFound)
        {
            Console.Error.WriteLine($"error: ATF has no work item {id:D}");
            return 1;
        }
        if (server != settings?.Url)
        {
            if (result == PRFactoryReleaseResult.Released)
            {
                Console.WriteLine($"Released {item}: the fence and ownership rows are gone; local worktrees, artefacts, jobs and logs are kept.");
                Console.WriteLine("This command does not call PRFactory, and ATF is not connected to that server.");
                return 0;
            }
            foreach (var refusal in blockers.Count > 0 ? blockers : [result])
            {
                Console.Error.WriteLine($"error: {item} " + OldItemRefusal(refusal));
            }
            return 1;
        }
        switch (result)
        {
            case PRFactoryReleaseResult.Released:
                Console.WriteLine($"Released {item}: the fence and ownership rows are gone; local worktrees, artefacts, jobs and logs are kept.");
                Console.WriteLine($"Next: release the acceptance on the PRFactory side too (POST /api/work-items/{id:D}/atf-acceptance/release), "
                    + "then the next poll claims the item afresh. This command does not call PRFactory.");
                return 0;
            case PRFactoryReleaseResult.StopNotAcknowledged:
                Console.Error.WriteLine($"error: {item} is fenced but the daemon has not yet confirmed that its agents and sessions are stopped "
                    + "(the daemon must be running to finish the stop); retry in a moment");
                return 1;
            case PRFactoryReleaseResult.NeedsReconciliation:
                Console.Error.WriteLine($"error: {item} has a job in needs_reconciliation that may still have a live process; "
                    + "cancel the team in PRFactory (connector jobs cannot be stopped with atf client stop) and retry");
                return 1;
            case PRFactoryReleaseResult.ExternalMemberOpen:
                Console.Error.WriteLine($"error: {item} still has an unclosed external member; let the daemon revoke it "
                    + "(it retries while running) or leave the team, then retry");
                return 1;
            default:
                Console.Error.WriteLine($"error: {item} is not fenced (reconciliation needed); only a fenced team can be released");
                return 1;
        }
    }

    static string OldItemRefusal(PRFactoryReleaseResult result) => result switch
    {
        PRFactoryReleaseResult.StopNotAcknowledged => "is fenced but its agents and sessions are not confirmed as stopped; ATF finishes the stop only while it is connected to that server",
        PRFactoryReleaseResult.NeedsReconciliation => "has a job in needs_reconciliation that may still have a live process; connect to that server and cancel the team in PRFactory, then retry",
        PRFactoryReleaseResult.ExternalMemberOpen => "still has an open external member; ATF finishes the stop only while it is connected to that server",
        _ => "is not fenced (reconciliation needed); only a fenced team can be released",
    };

    /// <summary>The server root as stored (no trailing slash), or null unless it is an HTTPS root without user info, query or fragment.</summary>
    internal static string? ServerUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
            && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath == "/"
            ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/') : null;

    /// <summary>The full path of a readable PEM file with at least one certificate, or null.</summary>
    internal static string? CaFile(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            _ = PRFactoryTrust.LoadCa(full);
            return full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    public static PRFactoryLink? LoadLink(StateDirectory state)
    {
        var path = Path.Combine(state.Path, LinkName);
        return File.Exists(path) ? JsonSerializer.Deserialize(StateDirectory.ReadPrivateFile(path), PRFactorySettingsJson.Default.PRFactoryLink) : null;
    }

    /// <summary>The server this machine is connected to when it is not <paramref name="url"/>; a link never replaces another server's connection.</summary>
    internal static string? LinkConflict(StateDirectory state, string url) => LoadSettings(state) is { } existing && existing.Url != url ? existing.Url : null;

    /// <summary>
    /// Stores a device-link credential: the token first (owner-only), then the settings, so a daemon racing this write never pairs the
    /// new token with another server. A first link serves the workspace's repo-less work; an existing connection keeps its repositories.
    /// Returns the other server's URL instead when this machine is connected elsewhere.
    /// </summary>
    internal static string? SaveLinked(StateDirectory state, string url, string? caFile, string token, PRFactoryLink link)
    {
        var existing = LoadSettings(state);
        if (existing is not null && existing.Url != url) { return existing.Url; }
        var settings = existing is null ? new PRFactorySettings(url, [], TenantWideToken: true, RepoLess: true, caFile)
            : existing with { TenantWideToken = true, CaFile = caFile ?? existing.CaFile };
        WritePrivate(Path.Combine(state.Path, TokenName), BoundToken(url, token));
        WritePrivate(Path.Combine(state.Path, SettingsName), JsonSerializer.SerializeToUtf8Bytes(settings, PRFactorySettingsJson.Default.PRFactorySettings));
        WritePrivate(Path.Combine(state.Path, LinkName), JsonSerializer.SerializeToUtf8Bytes(link, PRFactorySettingsJson.Default.PRFactoryLink));
        File.Delete(Path.Combine(state.Path, RejectedName));
        return null;
    }

    static int InvalidMapping()
    {
        Console.Error.WriteLine("error: require unique --repo <repository-guid>=<existing-local-directory> and optional --external <repository-guid>:<recipe-member>");
        return 64;
    }

    /// <summary>A connection is saved, whether or not its settings are still valid.</summary>
    internal static bool HasSettings(StateDirectory state) => File.Exists(Path.Combine(state.Path, SettingsName));

    public static PRFactorySettings? LoadSettings(StateDirectory state)
    {
        var path = Path.Combine(state.Path, SettingsName);
        if (!File.Exists(path))
        {
            return null;
        }
        var settings = JsonSerializer.Deserialize(StateDirectory.ReadPrivateFile(path), PRFactorySettingsJson.Default.PRFactorySettings);
        if (settings is null || !Uri.TryCreate(settings.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || url.AbsolutePath != "/" || settings.Repositories is null
            || settings.Repositories.Length == 0 && !(settings.TenantWideToken && settings.RepoLess)
            || settings.Repositories.Any(r => r.Id == Guid.Empty || !System.IO.Directory.Exists(r.Directory)
                || r.ExternalMembers is { } names && names.Any(n => !System.Text.RegularExpressions.Regex.IsMatch(n, "^[A-Za-z0-9_-]{1,64}$"))))
        {
            throw new StateDirectoryException("prfactory_settings_invalid");
        }
        return settings;
    }

    /// <summary>The stored token, whatever server it is bound to (for tests and the same-server reuse check).</summary>
    public static string ReadToken(StateDirectory state) => SplitToken(state).Token;

    /// <summary>
    /// The token only when it is bound to <paramref name="url"/>: the file holds the issuing server's URL on its first line, so a reader that
    /// loaded one server's settings never sends another server's token, whatever the write order. A one-line file (before the binding) is
    /// accepted for any URL.
    /// </summary>
    public static string? ReadToken(StateDirectory state, string url) => SplitToken(state) is var (bound, token) && (bound is null || bound == url) ? token : null;

    static (string? Url, string Token) SplitToken(StateDirectory state)
    {
        var text = Encoding.UTF8.GetString(StateDirectory.ReadPrivateFile(Path.Combine(state.Path, TokenName)));
        var split = text.IndexOf('\n');
        return split < 0 ? (null, text) : (text[..split], text[(split + 1)..]);
    }

    static byte[] BoundToken(string url, string token) => Encoding.UTF8.GetBytes(url + "\n" + token);

    public static void MarkRejected(StateDirectory state) => WritePrivate(Path.Combine(state.Path, RejectedName), "rejected"u8.ToArray());

    /// <summary>Persist the server's advertised cap for `atf prfactory status`; unchanged values are not rewritten.</summary>
    public static void PublishLimit(StateDirectory state, PRFactoryServerLimit? limit)
    {
        var path = Path.Combine(state.Path, LimitName);
        if (limit is null)
        {
            File.Delete(path);
            return;
        }
        if (File.Exists(path)
            && JsonSerializer.Deserialize(StateDirectory.ReadPrivateFile(path), PRFactorySettingsJson.Default.PRFactoryServerLimit) is { } last
            && last.Max == limit.Max && last.Active == limit.Active)
        {
            return;
        }
        WritePrivate(path, JsonSerializer.SerializeToUtf8Bytes(limit, PRFactorySettingsJson.Default.PRFactoryServerLimit));
    }

    public static bool IsRejected(StateDirectory state) => File.Exists(Path.Combine(state.Path, RejectedName));

    /// <summary>One status line for each fenced item of every server.</summary>
    public static string[] FenceLines(PRFactoryTeamStore teams, string? connected, string? bearer) =>
        [.. teams.ReconciliationNeeded(null).Select(team => team.Server == connected
            ? $"Work item {team.WorkItemId:D}: reconciliation needed{(team.FenceReason is { } reason ? $" ({PRFactoryClient.Mask(reason, PRFactoryWorkItems.Lease(team) is { } lease ? [lease] : [], bearer)})" : "")}; local results retained, remote publication fenced. Release with: atf prfactory release {team.WorkItemId:D}"
            // No reason: the old server's token is no longer stored, so it could not be masked reliably.
            : $"Work item {team.WorkItemId:D} of {team.Server}: reconciliation needed; ATF is not connected to this server, and the item uses no slot. Release with: atf prfactory release {team.WorkItemId:D}")];

    /// <summary>Publish a private, read-only CLI snapshot after a daemon connector tick.</summary>
    public static void PublishJoinTickets(StateDirectory state, PRFactoryTeamStore teams, string server, string? bearer)
    {
        var prompts = teams.Pending(server)
            .Where(team => team.AcceptanceState != "reconciliation_needed") // A fenced team takes no new joiners.
            .SelectMany(team => teams.ExternalMembers(server, team.WorkItemId)
                .Where(member => !member.Closed && member.TicketExpires > DateTimeOffset.UtcNow)
                .Select(member => $"Work item {team.WorkItemId:D}, external member {member.Member}: "
                    + new JoinTicket(member.TeamId, member.ActualName, member.TicketToken, member.TicketExpires).JoinPrompt))
            .ToArray();
        WritePrivate(Path.Combine(state.Path, JoinsName), JsonSerializer.SerializeToUtf8Bytes(prompts, PRFactorySettingsJson.Default.StringArray));
    }

    /// <summary>The file exists while ATF takes no work from PRFactory: from atf drain until atf start.</summary>
    public static bool IntakeIsOff(StateDirectory state) => File.Exists(Path.Combine(state.Path, IntakeOffName));

    public static void TurnIntakeOff(StateDirectory state) => WritePrivate(Path.Combine(state.Path, IntakeOffName), "off"u8.ToArray());

    public static void TurnIntakeOn(StateDirectory state) => File.Delete(Path.Combine(state.Path, IntakeOffName));

    public static void WritePrivate(string path, byte[] content, bool overwrite = true)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, PrivateFiles.Options(FileMode.CreateNew, FileAccess.Write)))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            if (overwrite) { File.Move(temporary, path, overwrite: true); }
            // A link fails atomically when the file exists; File.Move checks first and then renames on Unix.
            else { File.CreateHardLink(path, temporary); }
        }
        finally { File.Delete(temporary); }
    }
}
