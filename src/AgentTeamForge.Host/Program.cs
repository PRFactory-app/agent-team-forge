using AgentTeamForge.Host.Features.Drain;
using AgentTeamForge.Host.Features.FakeBackend;
using AgentTeamForge.Host.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Features.Setup;
using AgentTeamForge.Host.Features.WebConsole;
using AgentTeamForge.Host.Hosting;

// Spike-only command surface; not an approved production CLI.
if (args.Length == 0)
{
    return Usage();
}

if (CommandLine.Check(args, Console.Out, Console.Error) is { } exit)
{
    return exit;
}

var options = ParseOptions([.. args.Skip(args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? 2 : 1)]);
if (args.Length > 2 && args[0] == "client" && args[1] == "stop" && !args[2].StartsWith("--", StringComparison.Ordinal))
{
    options["job"] = args[2];
}
try
{
    if (args is ["--version"])
    {
        Console.WriteLine($"atf {ProductVersion.Current}");
        return 0;
    }

    switch (args[0])
    {
        case "fake-backend":
            return FakeBackendCommand.Run();
        case "init" when options.TryGetValue("state-dir", out var initDir):
            return InitCommand.Run(initDir, options.ContainsKey("test-profile"),
                options.TryGetValue("queue-limit", out var q) ? int.Parse(q, System.Globalization.CultureInfo.InvariantCulture) : null,
                options.TryGetValue("max-runtime-seconds", out var m) ? int.Parse(m, System.Globalization.CultureInfo.InvariantCulture) : null,
                options.GetValueOrDefault("backends"));
        case "setup":
            return SetupCommand.Run(options);
        case "terminal-token":
            return TerminalTokenCommand.Run(options);
        case "doctor":
            options["check"] = "true";
            return SetupCommand.Run(options);
        case "start":
            // Here and not in StartAsync: a client that starts the daemon leaves the intake off.
            PRFactoryConnection.TurnIntakeOn(StateDirectory.Open(SetupCommand.ResolveStateDir(options)));
            return await SetupCommand.StartAsync(options);
        case "stop":
            return SetupCommand.Stop(options);
        case "drain":
            return await DrainCommand.RunAsync(options);
        case "uninstall":
            return InstallCommand.Uninstall(options);
        case "worktrees" when args.Length > 1 && args[1] == "prune":
            return await WorktreesCommand.RunAsync(StateDirectory.Open(SetupCommand.ResolveStateDir(options)), options);
        case "prune":
            return await PruneCommand.RunAsync(StateDirectory.Open(SetupCommand.ResolveStateDir(options)), options);
        case "login":
            return await PRFactoryLogin.RunAsync(StateDirectory.Open(SetupCommand.ResolveStateDir(options)), options, Console.Out, Console.Error);
        case "prfactory" when args.Length > 1:
            return PRFactoryConnection.Run(StateDirectory.Open(SetupCommand.ResolveStateDir(options)), args[1], options, args, Console.In);
        case "daemon" when options.TryGetValue("state-dir", out var inspectDir) && options.ContainsKey("inspect-work"):
            return await DaemonCommand.InspectWorkAsync(StateDirectory.Open(inspectDir));
        case "daemon" when options.TryGetValue("state-dir", out var daemonDir):
            return await DaemonCommand.RunAsync(StateDirectory.Open(daemonDir), options.GetValueOrDefault("test-crash-at"), options.GetValueOrDefault("test-fail-at"));
        case "mcp" when options.TryGetValue("state-dir", out var mcpDir):
            var mcpState = StateDirectory.Open(mcpDir);
            return await JobsMcpBridge.RunAsync(mcpState, ProfileFile.Load(mcpState).TestProfile, options.GetValueOrDefault("managed-context"));
        case "web":
            return WebConsoleCommand.Run(options);
        case "client" when args.Length > 1 && options.TryGetValue("state-dir", out var clientDir):
            return await ClientCommand.RunAsync(StateDirectory.Open(clientDir), args[1], options,
                args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal) ? args[2] : null);
        default:
            return Usage();
    }
}
catch (StateDirectoryException ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    // A refused database must not read as "no fenced items".
    if (args is ["prfactory", "status", ..]) { Console.Error.WriteLine("error: the fenced work items could not be listed"); }
    return 78;
}
catch (Exception ex) when (args[0] == "daemon")
{
    Console.Error.WriteLine($"[atf-daemon] fatal: {ex}");
    return 70;
}

static int Usage()
{
    Console.Error.WriteLine(CommandLine.Usage);
    return 64;
}

static Dictionary<string, string> ParseOptions(string[] rest)
{
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < rest.Length; i++)
    {
        if (!rest[i].StartsWith("--", StringComparison.Ordinal))
        {
            continue;
        }

        var name = rest[i][2..];
        var equals = name.IndexOf('=');
        if (equals >= 0)
        {
            options[name[..equals]] = name[(equals + 1)..];
            continue;
        }
        var hasValue = i + 1 < rest.Length && !rest[i + 1].StartsWith("--", StringComparison.Ordinal);
        options[name] = hasValue ? rest[++i] : "true";
    }

    return options;
}
