using System.Diagnostics;
using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Host.Features.Setup;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;

namespace AgentTeamForge.Host.Features.Drain;

/// <summary><c>Exit</c> is the exit code of the one-shot inspection; 75 means that a daemon owns the database.</summary>
internal sealed record DrainInspection(int Exit, DrainState? State = null, string? Error = null);

/// <summary>The effects of the command, so that a test can control the daemon and the clock.</summary>
internal sealed record DrainPorts(
    Func<IpcRequest, CancellationToken, Task<IpcResponse>> Send,
    Func<bool> DaemonRunning,
    Func<TimeSpan, int> Stop,
    Func<TimeSpan, CancellationToken, Task<DrainInspection>> Inspect,
    Func<TimeSpan, CancellationToken, Task> Delay,
    TimeProvider Clock);

/// <summary>
/// <c>atf drain</c>: prepares this machine for a stop. It reads no input and handles no signal, so an interruption ends only
/// the command: the intake stays off and the work continues.
/// </summary>
internal static class DrainCommand
{
    static readonly TimeSpan WaitPoll = TimeSpan.FromSeconds(2);
    static readonly TimeSpan HandoverPoll = TimeSpan.FromSeconds(1);
    // 4:25 for the handover and 0:15 for the stop take at most about 4:40; the inspection gets the rest of the 5 minutes.
    static readonly TimeSpan HandoverPollLimit = new(0, 4, 25);
    static readonly TimeSpan StopWait = TimeSpan.FromSeconds(15);
    static readonly TimeSpan InspectLimit = TimeSpan.FromMinutes(2);
    // The documented time that the command can use after the limit of the user.
    static readonly TimeSpan Overrun = TimeSpan.FromMinutes(5);
    static readonly TimeSpan ReadNotice = TimeSpan.FromSeconds(5);
    const string NoResult = "the daemon did not report a result";
    const string NoDaemon = "the daemon does not run, so ATF could not hand it over";

    public static Task<int> RunAsync(IReadOnlyDictionary<string, string> options) =>
        RunAsync(options, Ports, Console.Out, Console.Error);

    internal static async Task<int> RunAsync(IReadOnlyDictionary<string, string> options,
        Func<StateDirectory, IReadOnlyDictionary<string, string>, DrainPorts> connect, TextWriter stdout, TextWriter stderr,
        CancellationToken ct = default)
    {
        if (!CommandLine.TryReadSeconds(options, "timeout-seconds", "drain", stderr, out var seconds)) { return 64; }
        TimeSpan? limit = seconds is { } value ? TimeSpan.FromSeconds(value) : null;
        var state = StateDirectory.Open(SetupCommand.ResolveStateDir(options));
        PRFactory.PRFactoryConnection.TurnIntakeOff(state);
        var ports = connect(state, options);
        var run = new Session(state, ports, limit, stdout, stderr);
        return await run.RunAsync(ct);
    }

    static DrainPorts Ports(StateDirectory state, IReadOnlyDictionary<string, string> options)
    {
        var client = new IpcClient(state, new SpikeLimits(), TimeSpan.FromSeconds(10));
        return new(client.SendAsync, () => !SetupCommand.LockIsFree(state), wait => SetupCommand.Stop(options, wait),
            (time, ct) => InspectAsync(state, Environment.ProcessPath!, time, ct), Task.Delay, TimeProvider.System);
    }

    // The command never opens the database: it starts a daemon that only reads the stored work.
    internal static async Task<DrainInspection> InspectAsync(StateDirectory state, string binary, TimeSpan time, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(time);
        try
        {
            // Held, so that no client start examines daemon.lock while the inspection holds it.
            using var gate = await SetupCommand.AcquireStartGateAsync(state).WaitAsync(limit.Token);
            if (gate is null) { return new(-1, Error: "another start holds start.lock"); }
            var info = new ProcessStartInfo(binary)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in (string[])["daemon", "--state-dir", state.Path, "--inspect-work"]) { info.ArgumentList.Add(arg); }
            using var process = Process.Start(info) ?? throw new IOException("the inspection did not start");
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                var error = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                if (process.ExitCode != 0) { return new(process.ExitCode, Error: (await error).Trim()); }
                var inventory = JsonSerializer.Deserialize((await output).Trim(), IpcJson.Default.DrainState);
                return inventory is null ? new(-1, Error: "the inspection gave no result") : new(0, inventory);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(); }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(-1, Error: DidNotEnd(time)); }
        catch (Exception ex) when (ex is IOException or JsonException or System.ComponentModel.Win32Exception) { return new(-1, Error: ex.Message); }
    }

    internal static string DidNotEnd(TimeSpan time) => $"it did not end in {Seconds(time)} seconds";

    static long Seconds(TimeSpan time) => (long)time.TotalSeconds;

    sealed class Session(StateDirectory state, DrainPorts ports, TimeSpan? limit, TextWriter stdout, TextWriter stderr)
    {
        // The work that the command knows about and that has a reason to stay.
        readonly Dictionary<(string Kind, string Id), DrainWork> retained = [];
        readonly Dictionary<(string Kind, string Id), string> printed = [];
        DrainState? last;
        string? lastError;
        long started;

        public async Task<int> RunAsync(CancellationToken ct)
        {
            started = ports.Clock.GetTimestamp();
            var running = ports.DaemonRunning();
            if (running)
            {
                if (await WaitAsync(ct) is { } ended) { return ended; }
                if (ports.DaemonRunning() && ports.Stop(StopWait) != 0)
                {
                    stderr.WriteLine("error: the daemon still runs");
                    foreach (var item in retained.Values) { Report(item); }
                    return 1;
                }
            }
            var inventory = await InventoryAsync(ct);
            var left = new Dictionary<(string, string), DrainWork>();
            foreach (var item in inventory ?? [])
            {
                left[(item.Kind, item.Id)] = item with
                {
                    Reason = item.Reason ?? (running ? "ATF accepted it before the daemon stopped" : NoDaemon)
                };
            }
            // A stopped local job is not unfinished in the database, so an empty inventory does not remove a failure.
            foreach (var (key, item) in retained) { left[key] = item; }
            foreach (var item in left.Values) { Report(item); }
            return left.Count == 0 && inventory is not null ? 0 : 1;
        }

        bool IntakeOn => !PRFactory.PRFactoryConnection.IntakeIsOff(state);

        // Null when the daemon must now stop; else the exit code of the command.
        async Task<int?> WaitAsync(CancellationToken ct)
        {
            while (true)
            {
                if (IntakeOn) { return Restarted(); }
                var response = await ports.Send(new IpcRequest { Op = IpcProtocol.DrainStatus }, ct);
                if (response is { Ok: true, Drain: { } status })
                {
                    lastError = null;
                    last = status;
                    PrintWaiting(status);
                    if (status.Settled && !status.Work.Any(w => w.Holds)) { break; }
                }
                else if (response.Error == IpcProtocol.UnknownOp)
                {
                    stderr.WriteLine("error: the daemon is older than this command; run atf stop, atf start and then atf drain again");
                    return 1;
                }
                else
                {
                    if (!ports.DaemonRunning()) { break; }
                    PrintError(response.Error);
                }
                var remaining = limit - ports.Clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) { break; }
                await ports.Delay(remaining < WaitPoll ? remaining.Value : WaitPoll, ct);
            }
            if (limit is null)
            {
                // Without a limit nothing is handed over; what is left cannot end by itself.
                foreach (var item in last?.Work ?? []) { retained[(item.Kind, item.Id)] = item with { Reason = item.State }; }
                return null;
            }
            foreach (var item in last?.Work ?? []) { retained[(item.Kind, item.Id)] = item with { Reason = NoResult }; }
            return last is { Settled: true, Work.Count: 0 } || !ports.DaemonRunning() ? null : await HandoverAsync(ct);
        }

        async Task<int?> HandoverAsync(CancellationToken ct)
        {
            var run = Guid.NewGuid().ToString("D");
            var started = ports.Clock.GetTimestamp();
            var op = IpcProtocol.DrainHandover;
            while (ports.Clock.GetElapsedTime(started) < HandoverPollLimit)
            {
                if (IntakeOn) { return Restarted(); }
                var response = await ports.Send(new IpcRequest { Op = op, DrainRun = run }, ct);
                if (response is { Ok: true, Drain: { } status })
                {
                    lastError = null;
                    op = IpcProtocol.DrainStatus;
                    // A daemon that no longer knows this run has restarted: it answers with the waiting view.
                    if (status.Run != run) { break; }
                    if (status.Phase == DrainState.Done) { retained.Clear(); }
                    foreach (var item in status.Work.Where(w => w.Reason is not null)) { retained[(item.Kind, item.Id)] = item; }
                    if (status.Phase == DrainState.Done) { break; }
                }
                else if (response.Error == IpcProtocol.IntakeOn) { return Restarted(); }
                else
                {
                    if (!ports.DaemonRunning()) { break; }
                    PrintError(response.Error);
                }
                await ports.Delay(HandoverPoll, ct);
            }
            return null;
        }

        int Restarted()
        {
            stderr.WriteLine("error: atf start ran during the preparation; the machine takes work again");
            return 1;
        }

        async Task<IReadOnlyList<DrainWork>?> InventoryAsync(CancellationToken ct)
        {
            var inspection = await InspectInTimeAsync(ct);
            var error = inspection.Error;
            if (inspection.Exit == 75)
            {
                // A client already started the next daemon; it owns the database.
                var response = await ports.Send(new IpcRequest { Op = IpcProtocol.DrainStatus }, ct);
                if (response is { Ok: true, Drain: { } status }) { return status.Work; }
                error = response.Error;
            }
            else if (inspection is { Exit: 0, State: { } found }) { return found.Work; }
            stderr.WriteLine($"error: ATF could not read the stored work: {error ?? "exit code " + inspection.Exit}");
            return null;
        }

        async Task<DrainInspection> InspectInTimeAsync(CancellationToken ct)
        {
            var time = InspectLimit;
            if (limit + Overrun - ports.Clock.GetElapsedTime(started) is { } rest && rest < time)
            {
                time = rest > TimeSpan.Zero ? rest : TimeSpan.Zero;
            }
            if (time == TimeSpan.Zero) { return new(-1, Error: DidNotEnd(time)); }
            var check = ports.Inspect(time, ct);
            using var notice = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (await Task.WhenAny(check, ports.Delay(ReadNotice, notice.Token)) != check)
            {
                stdout.WriteLine($"ATF reads the stored work. This can take up to {Seconds(time)} seconds.");
            }
            await notice.CancelAsync();
            return await check;
        }

        void PrintWaiting(DrainState status)
        {
            foreach (var item in status.Work)
            {
                var key = (item.Kind, item.Id);
                if (printed.TryGetValue(key, out var was) && was == item.State) { continue; }
                printed[key] = item.State;
                stdout.WriteLine($"Waiting for {Describe(item)}: {item.State}");
            }
        }

        void PrintError(string? error)
        {
            if (error == lastError) { return; }
            lastError = error;
            stderr.WriteLine($"error: the daemon did not answer: {error}; ATF tries again");
        }

        void Report(DrainWork item) => stderr.WriteLine(item.Kind == DrainWork.Ticket
            ? $"error: {Describe(item)} is left on this machine: {item.Reason}"
            : $"error: {Describe(item)} is not finished: {item.Reason}");

        static string Describe(DrainWork item) => item.Kind == DrainWork.Ticket
            ? item.Name is null ? $"ticket (work item {item.Id})" : $"ticket {item.Name} (work item {item.Id})"
            : $"local job {item.Id} ({item.Name})";
    }
}
