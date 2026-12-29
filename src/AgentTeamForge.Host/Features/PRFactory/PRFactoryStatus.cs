using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>The effects of the command, so that a test can control the daemon and the clock.</summary>
internal sealed record StatusPorts(
    Func<IpcRequest, CancellationToken, Task<IpcResponse>> Send,
    Func<TimeSpan, CancellationToken, Task> Delay,
    TimeProvider Clock);

/// <summary>
/// <c>atf prfactory status</c>: exit code 0 only when the daemon runs and PRFactory accepted this machine recently. It never
/// contacts PRFactory and never starts the daemon, because that would start queued agent work.
/// </summary>
internal static class PRFactoryStatus
{
    static readonly TimeSpan WaitPoll = TimeSpan.FromSeconds(1);
    const string NotStarted = "the ATF daemon is not started; run atf start";

    // Final: a wait cannot change this result.
    sealed record Check(PRFactorySettings? Settings, string? Error, bool Final = false, DateTimeOffset? AcceptedAt = null);

    public static int Run(StateDirectory state, IReadOnlyDictionary<string, string> options)
    {
        var ports = new StatusPorts(
            (request, ct) => new IpcClient(state, new SpikeLimits(), TimeSpan.FromSeconds(10)).SendAsync(request, ct),
            Task.Delay, TimeProvider.System);
        return RunAsync(state, options, ports, Console.Out, Console.Error).GetAwaiter().GetResult();
    }

    internal static async Task<int> RunAsync(StateDirectory state, IReadOnlyDictionary<string, string> options, StatusPorts ports,
        TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        if (!CommandLine.TryReadSeconds(options, "wait-seconds", "prfactory status", stderr, out var seconds)) { return 64; }
        var wait = TimeSpan.FromSeconds(seconds ?? 0);
        var started = ports.Clock.GetTimestamp();
        Check check;
        while (true)
        {
            check = await CheckAsync(state, ports, ct);
            var remaining = wait - ports.Clock.GetElapsedTime(started);
            if (check.Final || remaining <= TimeSpan.Zero) { break; }
            await ports.Delay(remaining < WaitPoll ? remaining : WaitPoll, ct);
        }

        if (check.Settings is { } settings) { PrintDetails(state, settings, stdout); }
        else { stdout.WriteLine("PRFactory disabled."); }
        // Without a connection, stderr holds only the line with the reason.
        await PrintFencesAsync(state, ports, stdout, check.Error is null ? stderr : stdout, ct);

        if (check.Error is not null)
        {
            stderr.WriteLine("error: " + check.Error);
            return 1;
        }
        stdout.WriteLine($"Connected to PRFactory: this machine was last accepted at {check.AcceptedAt:u}.");
        return 0;
    }

    static async Task<Check> CheckAsync(StateDirectory state, StatusPorts ports, CancellationToken ct)
    {
        var settings = PRFactoryConnection.LoadSettings(state);
        if (settings is null)
        {
            return new(null, "this machine is not connected to a PRFactory workspace; run atf login or atf prfactory connect", Final: true);
        }
        if (PRFactoryConnection.IsRejected(state))
        {
            return new(settings, "PRFactory rejected the worker token; run atf login again, or reconnect with a valid token", Final: true);
        }
        if (!File.Exists(state.Database)) { return new(settings, NotStarted); }

        string reason;
        try
        {
            var response = await ports.Send(new IpcRequest { Op = IpcProtocol.PRFactoryConnection }, ct);
            if (response is { Ok: true, Connection: { } connection })
            {
                return connection.State switch
                {
                    PRFactoryContactState.Connected => new(settings, null, Final: true, connection.AcceptedAt),
                    PRFactoryContactState.Waiting => new(settings, "PRFactory has not answered yet"),
                    PRFactoryContactState.Unreachable => new(settings, $"PRFactory is not reachable: {connection.Detail}"),
                    PRFactoryContactState.Stale => new(settings, $"PRFactory last accepted this machine at {connection.AcceptedAt:u}, which is too long ago"),
                    _ => new(settings, $"this machine is not connected to PRFactory: {connection.Detail}"),
                };
            }
            if (response.Error == IpcProtocol.UnknownOp)
            {
                return new(settings, "the ATF daemon is older than this command; run atf stop and then atf start", Final: true);
            }
            if (response.Error == IpcProtocol.DaemonUnavailable) { return new(settings, NotStarted); }
            reason = response.Error ?? "no state in the daemon's answer";
        }
        catch (Exception ex) when (ex is IOException or StateDirectoryException)
        {
            reason = ex.Message;
        }
        return new(settings, $"the ATF daemon did not give the connection state ({reason})");
    }

    static void PrintDetails(StateDirectory state, PRFactorySettings settings, TextWriter stdout)
    {
        stdout.WriteLine($"PRFactory enabled: {settings.Url}");
        if (PRFactoryConnection.IntakeIsOff(state))
        {
            stdout.WriteLine("Intake: off (atf drain prepared this machine for a stop). Run atf start to turn it on.");
        }
        try { PRFactoryMachineIdentity.Read(state); }
        catch (StateDirectoryException ex) { stdout.WriteLine($"Machine identity unusable; this machine is not registered: {ex.Message}"); }
        if (PRFactoryConnection.LoadLink(state) is { } link)
        {
            stdout.WriteLine($"Linked with atf login: {link.TenantName} as {link.ApprovedBy}");
        }
        stdout.WriteLine($"Repo-less intake: {(settings.TenantWideToken && settings.RepoLess ? "enabled (declared tenant-wide token)" : "disabled")}");
        if (settings.CaFile is not null)
        {
            stdout.WriteLine($"Extra CA file: {settings.CaFile}");
        }
        if (settings.GitHubUser is not null)
        {
            stdout.WriteLine($"GitHub user for pull requests: {settings.GitHubUser}");
        }
        foreach (var repository in settings.Repositories)
        {
            stdout.WriteLine($"{repository.Id:D}={repository.Directory}");
            if (repository.ExternalMembers is { Length: > 0 })
            {
                stdout.WriteLine($"  external members: {string.Join(", ", repository.ExternalMembers)}");
            }
        }
        var limitPath = Path.Combine(state.Path, PRFactoryConnection.LimitName);
        if (File.Exists(limitPath)
            && JsonSerializer.Deserialize(StateDirectory.ReadPrivateFile(limitPath), PRFactorySettingsJson.Default.PRFactoryServerLimit) is { } limit)
        {
            stdout.WriteLine($"Server limit: {limit.Active}/{limit.Max} active work items"
                + (limit.AtCap ? " (intake paused)" : "") + $", seen {limit.At:u}");
        }
        var joinsPath = Path.Combine(state.Path, PRFactoryConnection.JoinsName);
        if (File.Exists(joinsPath))
        {
            var prompts = JsonSerializer.Deserialize(StateDirectory.ReadPrivateFile(joinsPath), PRFactorySettingsJson.Default.StringArray) ?? [];
            // An older version also saved fence lines here; the daemon's current fences replace them.
            foreach (var prompt in prompts.Where(p => !p.Contains(": reconciliation needed", StringComparison.Ordinal)))
            {
                stdout.WriteLine(prompt);
            }
        }
    }

    /// <summary>Prints the daemon's current fenced items. A list that is not available does not change the exit code.</summary>
    static async Task PrintFencesAsync(StateDirectory state, StatusPorts ports, TextWriter stdout, TextWriter errors, CancellationToken ct)
    {
        if (!File.Exists(state.Database)) { return; }
        string reason;
        try
        {
            var response = await ports.Send(new IpcRequest { Op = IpcProtocol.PRFactoryFences }, ct);
            if (response is { Ok: true, Fences: { } lines })
            {
                foreach (var line in lines) { stdout.WriteLine(line); }
                return;
            }
            reason = response.Error == IpcProtocol.DaemonUnavailable
                ? "the ATF daemon is not running; run atf start"
                : response.Error ?? "no list in the daemon's answer";
        }
        catch (Exception ex) when (ex is IOException or StateDirectoryException)
        {
            reason = ex.Message;
        }
        errors.WriteLine($"error: the fenced work items could not be listed ({reason})");
    }
}
