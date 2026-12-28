using System.Diagnostics;
using System.Globalization;
using AgentTeamForge.Business;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Load;

/// <summary>
/// One measured daemon: a new state directory below <c>ATF_TEST_TMP_ROOT</c> with a copy of the generated database.
/// It never accepts an existing state directory. Linux only, because it reads <c>/proc</c>.
/// </summary>
internal sealed class LoadRig : IDisposable
{
    readonly Stopwatch _sinceReady = new();
    CancellationTokenSource _stop = new();
    readonly List<Task> _clients = [];
    Process? _daemon;
    string? _relayFailure;

    public SpikeRig Rig { get; } = new();
    public string State => Rig.StateDir;
    public string Database => Path.Combine(State, "jobs.db");
    public string Workspace => Path.GetDirectoryName(State)!;
    static string Profile => "sql-profile.tsv";

    public static string Setting(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value
            : throw new InvalidOperationException($"set {name}; see CONTRIBUTING.md, load measurement");

    public static async Task<LoadRig> CreateAsync()
    {
        Assert.True(OperatingSystem.IsLinux(), "load measurements run on Linux only");
        _ = Setting("ATF_TEST_TMP_ROOT");
        var source = Setting("ATF_TEST_LOAD_DATABASE");
        var load = new LoadRig();
        await load.Rig.InitAsync(maxRuntimeSeconds: 600);
        if (!File.Exists(source))
        {
            // The first run must use the 0.2.19 binary, which creates schema 41.
            var made = source + ".making";
            File.Copy(load.Database, made, overwrite: true);
            LoadDatabase.Generate(made);
            File.Move(made, source);
        }
        LoadDatabase.AssertSize(source);
        File.Copy(source, load.Database, overwrite: true);
        File.SetUnixFileMode(load.Database, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return load;
    }

    public async Task StartAsync()
    {
        _daemon = await Rig.StartDaemonWithEnvironmentAsync(new Dictionary<string, string>
        {
            ["ATF_SQL_PROFILE_FILE"] = Path.Combine(State, Profile),
        });
        _sinceReady.Restart();
    }

    public async Task StopAsync()
    {
        await StopClientsAsync();
        Assert.Equal(0, (await Rig.RunToExitAsync(["stop", "--state-dir", State])).Exit);
    }

    public Task<IpcResponse> SendAsync(IpcRequest request) =>
        new IpcClient(StateDirectory.Open(State), new SpikeLimits()).SendAsync(request, CancellationToken.None);

    public async Task<IpcResponse> OkAsync(IpcRequest request)
    {
        var response = await SendAsync(request);
        Assert.True(response.Ok, $"{request.Op}: {response.Error} {response.ErrorDetail}");
        return response;
    }

    public async Task<string> SubmitAsync(string key, bool hold = false, string? lead = null)
    {
        var response = await OkAsync(new IpcRequest
        {
            Op = IpcProtocol.JobSubmit,
            IdempotencyKey = key,
            Instruction = "load measurement",
            Hold = hold,
            LeadSessionId = lead,
            Workspace = lead is null ? null : Workspace,
        });
        return response.Job!.JobId;
    }

    public async Task<string> StatusAsync(string jobId) =>
        (await OkAsync(new IpcRequest { Op = IpcProtocol.JobGet, JobId = jobId })).Job!.Status;

    public Task WaitForAsync(string jobId, string status) =>
        Bounded.Until<string>(async () => await StatusAsync(jobId) == status ? status : null, $"{jobId} {status}");

    public async Task<List<string>> HoldJobsAsync(int count, string prefix = "held")
    {
        var held = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var id = await SubmitAsync($"{prefix}-{i}", hold: true);
            await Rig.WaitForAckAsync(id);
            held.Add(id);
        }
        return held;
    }

    async Task<string> LeadAsync(string binding) =>
        (await OkAsync(new IpcRequest { Op = IpcProtocol.SessionStart, Workspace = Workspace, BindingKey = binding })).Session!.SessionId;

    /// <summary>A lead with a registered <c>pi</c> wake target; its notices are lines of the returned file.</summary>
    public async Task<(string Lead, string WakeFile)> PiLeadAsync()
    {
        var lead = await LeadAsync("load-lead");
        var file = Path.Combine(State, $"pi-wake-{Environment.ProcessId}.jsonl");
        await OkAsync(new IpcRequest
        {
            Op = IpcProtocol.WakeRegister,
            LeadSessionId = lead,
            Workspace = Workspace,
            WakeKey = "pi:" + Environment.ProcessId,
            WakeKind = "pi",
            WakeAddress = file,
        });
        return (lead, file);
    }

    /// <summary>Simulated managed Claude relays: both requests each 500 ms, as <c>ClaudeWakeRelay</c> does.</summary>
    public async Task StartRelaysAsync(IReadOnlyList<string> jobs)
    {
        for (var i = 0; i < jobs.Count; i++)
        {
            var lead = await LeadAsync("managed-child:" + jobs[i]);
            var socket = Path.Combine(Workspace, $"claude-{i}.sock");
            await File.WriteAllTextAsync(socket, "");
            var wake = new IpcRequest
            {
                Op = IpcProtocol.WakeRegister,
                LeadSessionId = lead,
                Workspace = Workspace,
                WakeKey = "claude:load-" + i,
                WakeKind = "claude",
                WakeAddress = socket,
                WakeSecret = "load",
                WakeHome = Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            };
            await OkAsync(wake);
            var job = jobs[i];
            var stop = _stop.Token;
            _clients.Add(Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    foreach (var request in new[]
                    {
                        wake with { Op = IpcProtocol.ClaudeWakeTake },
                        wake with { Op = IpcProtocol.ClaudeDeliveryTake, JobId = job, Text = Path.Combine(Workspace, "claude-home") },
                    })
                    {
                        var response = await SendAsync(request);
                        if (!response.Ok) { _relayFailure = $"{request.Op}: {response.Error}"; }
                    }
                    try { await Task.Delay(500, stop); }
                    catch (OperationCanceledException) { return; }
                }
            }));
        }
    }

    public async Task StopClientsAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_clients);
        _clients.Clear();
        _stop.Dispose();
        _stop = new();
        Assert.Null(_relayFailure);
    }

    LoadSnapshot Snapshot()
    {
        var at = _sinceReady.Elapsed.TotalSeconds;
        var io = File.ReadAllLines($"/proc/{_daemon!.Id}/io").Select(l => l.Split(": "))
            .ToDictionary(p => p[0], p => long.Parse(p[1], CultureInfo.InvariantCulture));
        var stat = File.ReadAllText($"/proc/{_daemon.Id}/stat");
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        // utime and stime are fields 14 and 15; the split starts at field 3.
        var ticks = long.Parse(fields[11], CultureInfo.InvariantCulture) + long.Parse(fields[12], CultureInfo.InvariantCulture);
        var queries = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        var profile = Path.Combine(State, Profile);
        if (File.Exists(profile))
        {
            foreach (var parts in File.ReadAllLines(profile).Select(l => l.Split('\t', 3)))
            {
                queries[parts[2]] = (long.Parse(parts[0], CultureInfo.InvariantCulture), long.Parse(parts[1], CultureInfo.InvariantCulture));
            }
        }
        return new(at, io["rchar"], io["syscr"], ticks, queries);
    }

    /// <summary>Waits until 10 s after the ready line, then measures 60 s.</summary>
    public async Task<MeasurementWindow> MeasureAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, MeasurementWindow.WarmUpSeconds - _sinceReady.Elapsed.TotalSeconds)));
        var snapshots = new List<LoadSnapshot> { Snapshot() };
        // The window starts at the first sample that is at least 10 s after the ready line.
        while (snapshots.FirstOrDefault(s => s.Seconds >= MeasurementWindow.WarmUpSeconds) is not { } first
            || snapshots[^1].Seconds < first.Seconds + MeasurementWindow.WindowSeconds)
        {
            await Task.Delay(500);
            snapshots.Add(Snapshot());
        }
        return MeasurementWindow.From(snapshots);
    }

    public static void Report(string name, params string[] lines)
    {
        var directory = Setting("ATF_TEST_LOAD_RESULTS");
        Directory.CreateDirectory(directory);
        File.AppendAllLines(Path.Combine(directory, name + ".txt"),
            [$"## {DateTimeOffset.UtcNow:O} binary={SpikeRig.Binary}", .. lines]);
    }

    public static void Report(string name, MeasurementWindow window)
    {
        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture,
                $"cpu_percent={window.CpuPercent:F2} rchar_per_s={window.ReadBytesPerSecond:F0} syscr_per_s={window.ReadCalls / window.Seconds:F0} seconds={window.Seconds:F2}"),
        };
        if (window.Queries.Count > 0)
        {
            var bytes = Math.Max(1, window.ReadBytes);
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"byte_residual={window.ByteResidual} ({100.0 * window.ByteResidual / bytes:F2} %) call_residual={window.CallResidual}"));
            foreach (var (sql, load) in window.Queries.Where(q => q.Value.Calls > 0).OrderByDescending(q => q.Value.PageMisses).Take(25))
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture,
                    $"calls_per_s={load.CallsPerSecond:F2} read_share={100 * load.PageMisses * MeasurementWindow.PageBytes / bytes:F2} % sql={sql}"));
            }
        }
        Report(name, [.. lines]);
    }

    public static async Task<double> EventTimeAsync(string database, string jobId, string kind)
    {
        await using var db = LoadDatabase.Open(database, readOnly: true);
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT created_at FROM events WHERE job_id=$id AND kind=$kind";
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$kind", kind);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), $"{jobId} has no {kind} event");
        var at = DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        Assert.False(await reader.ReadAsync(), $"{jobId} has more than one {kind} event");
        return at;
    }

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { Task.WaitAll([.. _clients], TimeSpan.FromSeconds(10)); }
        catch (AggregateException) { }
        Rig.Dispose();
        _stop.Dispose();
    }
}
