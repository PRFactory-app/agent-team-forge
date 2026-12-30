using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;
using Microsoft.Data.Sqlite;

namespace AgentTeamForge.Tests.Scenarios;

/// <summary><c>atf drain</c> with the real binary, the socket, the signals and the state directory.</summary>
public sealed class DrainScenarios
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static Task<(int Exit, string Stdout, string Stderr)> Drain(SpikeRig rig, params string[] extra) =>
        rig.RunToExitAsync(["drain", "--state-dir", rig.StateDir, .. extra]);

    static string Intake(SpikeRig rig) => Path.Combine(rig.StateDir, "prfactory-intake-off");

    static JobStore Store(SpikeRig rig) => new(JobDatabase.Open(StateDirectory.Open(rig.StateDir).Database, TimeSpan.FromSeconds(10)),
        DurabilityCheckpoints.None);

    static string[] Errors(string stderr) => [.. stderr.Split('\n').Where(l => l.StartsWith("error:", StringComparison.Ordinal))];

    static async Task<string> HeldJob(SpikeRig rig)
    {
        var accepted = await rig.SubmitAsync("held", "work", hold: true);
        await rig.WaitForAckAsync(accepted.Job!.JobId);
        return accepted.Job.JobId;
    }

    [Fact]
    public async Task Drain_without_work_stops_the_daemon_and_returns_0()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        var daemon = await rig.StartDaemonAsync();

        var (exit, _, stderr) = await Drain(rig);

        Assert.True(exit == 0, stderr);
        await daemon.WaitForExitAsync(Ct).WaitAsync(Bounded.ScenarioDeadline, Ct);
        Assert.Empty(Errors(stderr));
        Assert.True(File.Exists(Intake(rig)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Intake(rig)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_turns_the_intake_on_with_a_stopped_and_with_a_running_daemon(bool daemonRuns)
    {
        using var server = new TlsServer();
        using var rig = new SpikeRig();
        await rig.InitAsync();
        server.Connect(rig.StateDir);
        var (prepared, _, stderr) = await Drain(rig);
        Assert.True(prepared == 0, stderr);
        if (daemonRuns)
        {
            await rig.StartDaemonAsync();
            await server.HeartbeatsAsync(2);
        }
        Assert.Equal(0, server.Claims);

        var (exit, _, error) = await rig.RunToExitAsync(["start", "--state-dir", rig.StateDir]);

        Assert.True(exit == 0, error);
        Assert.False(File.Exists(Intake(rig)));
        await Bounded.Until(() => server.Claims > 0, "a claim after atf start");
    }

    [Fact]
    public async Task Drain_without_a_terminal_ends_with_an_exit_code_and_reads_no_input()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        using var processes = new OwnedProcesses();
        var info = new ProcessStartInfo(SpikeRig.Binary)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in (string[])["drain", "--state-dir", rig.StateDir, "--timeout-seconds", "0"]) { info.ArgumentList.Add(arg); }

        var process = processes.Start(info); // stdin stays open and never gets data.
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct).WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.True(process.ExitCode == 0, await error);
        await output;
    }

    [Fact]
    public async Task Script_runs_the_stop_command_after_a_check_that_is_slower_than_the_old_limit()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var rig = new SpikeRig();
        await rig.InitAsync();
        using var holder = new SqliteConnection($"Data Source={StateDirectory.Open(rig.StateDir).Database};Pooling=False");
        await holder.OpenAsync(Ct);
        using var command = holder.CreateCommand();
        command.CommandText = "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE;";
        await command.ExecuteNonQueryAsync(Ct);
        var marker = Path.Combine(rig.StateDir, "stopped-the-computer");
        using var processes = new OwnedProcesses();
        var info = new ProcessStartInfo("/bin/sh", ["-c", "if \"$1\" drain --state-dir \"$2\"; then touch \"$3\"; fi", "sh",
            SpikeRig.Binary, rig.StateDir, marker])
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        var script = processes.Start(info);
        var output = script.StandardOutput.ReadToEndAsync(Ct);
        var error = script.StandardError.ReadToEndAsync(Ct);
        // Longer than the old limit of 15 seconds, shorter than the busy timeout of 20 seconds.
        await Task.Delay(TimeSpan.FromSeconds(17), Ct);
        holder.Close();
        await script.WaitForExitAsync(Ct).WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.True(File.Exists(marker), await error);
        Assert.Contains("ATF reads the stored work.", await output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Damaged_database_gives_exit_code_1_and_says_that_the_work_was_not_read()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        var database = StateDirectory.Open(rig.StateDir).Database;
        using (var stream = new FileStream(database, FileMode.Open, FileAccess.Write))
        {
            var wrong = new byte[stream.Length - 4096];
            Array.Fill(wrong, (byte)0xAB);
            stream.Position = 4096; // The first page stays, so the file is still a SQLite database.
            stream.Write(wrong);
        }

        var (exit, _, stderr) = await Drain(rig);

        Assert.Equal(1, exit);
        Assert.Contains("error: ATF could not read the stored work", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_during_a_check_that_holds_the_start_lock_fails_and_names_the_other_start()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        using var gate = DaemonLock.TryAcquire(Path.Combine(rig.StateDir, "start.lock"));
        Assert.NotNull(gate);

        var (exit, _, stderr) = await rig.RunToExitAsync(["start", "--state-dir", rig.StateDir]);

        Assert.Equal(1, exit);
        Assert.Contains("another daemon start did not finish", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_makes_no_backup_and_the_next_daemon_start_makes_it()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        var state = StateDirectory.Open(rig.StateDir);

        var (exit, _, stderr) = await Drain(rig);

        Assert.True(exit == 0, stderr);
        Assert.Empty(StartupBackup.List(state));
        await rig.StartDaemonAsync();
        Assert.Single(StartupBackup.List(state));
    }

    [Fact]
    public async Task Local_job_at_the_limit_is_stopped_and_reported_with_exit_code_1()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        var daemon = await rig.StartDaemonAsync();
        var job = await HeldJob(rig);

        var (exit, _, stderr) = await Drain(rig, "--timeout-seconds", "0");

        Assert.Equal(1, exit);
        var line = Assert.Single(Errors(stderr));
        Assert.Contains(job, line, StringComparison.Ordinal);
        Assert.Contains("not finished at the time limit; ATF stopped it", line, StringComparison.Ordinal);
        Assert.True(daemon.HasExited);
        Assert.Equal(JobStatus.Cancelled, Store(rig).GetJob(job)!.Status);
    }

    [Fact]
    public async Task Unfinished_ticket_without_a_daemon_is_reported_with_exit_code_1()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        var database = StateDirectory.Open(rig.StateDir).Database;
        File.Delete(database); // A state directory without stored work: the inspection must not create a database.
        var (empty, _, _) = await Drain(rig);
        Assert.Equal(0, empty);
        Assert.False(File.Exists(database));
        var store = new JobStore(JobDatabase.Create(database, TimeSpan.FromSeconds(10)), DurabilityCheckpoints.None);
        var teams = new PRFactoryTeamStore(JobDatabase.Open(database, TimeSpan.FromSeconds(10)));
        var id = Guid.NewGuid();
        Assert.True(teams.CreateIfAbsent("https://example.test", id, "{\"id\":\"" + id + "\",\"ticketKey\":\"PRF-42\"}", Guid.NewGuid()));
        var accepted = store.AcceptOrGet(new NewJob("operator", "local", "writer", "submit_job", "key", "key", "work", "")
        {
            Backend = "fake"
        }, 64);
        var job = Assert.IsType<Accepted>(accepted.Value).Job.JobId;

        var (exit, _, stderr) = await Drain(rig);

        Assert.Equal(1, exit);
        const string reason = "the daemon does not run, so ATF could not hand it over";
        var lines = Errors(stderr);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, l => Assert.EndsWith(reason, l, StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("ticket PRF-42 (work item " + id, StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("local job " + job, StringComparison.Ordinal));
        Assert.Equal(JobStatus.Queued, store.GetJob(job)!.Status);
        Assert.Equal(0, rig.Invocations(job));
        using var free = DaemonLock.TryAcquire(StateDirectory.Open(rig.StateDir).LockFile);
        Assert.NotNull(free);
    }

    [Fact]
    public async Task Second_run_after_a_killed_run_completes_with_the_intake_off_all_the_time()
    {
        using var server = new TlsServer { Offering = false };
        using var rig = new SpikeRig();
        await rig.InitAsync();
        server.Connect(rig.StateDir);
        var daemon = await rig.StartDaemonAsync();
        var job = await HeldJob(rig);
        using var processes = new OwnedProcesses();
        var info = new ProcessStartInfo(SpikeRig.Binary) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var arg in (string[])["drain", "--state-dir", rig.StateDir, "--timeout-seconds", "5"]) { info.ArgumentList.Add(arg); }

        var first = processes.Start(info);
        var line = await first.StandardOutput.ReadLineAsync(Ct).AsTask().WaitAsync(Bounded.ScenarioDeadline, Ct);
        Assert.StartsWith("Waiting for local job", line, StringComparison.Ordinal);
        server.Offering = true;
        var elapsed = Stopwatch.StartNew();
        OwnedProcesses.KillAbruptly(first);
        await Bounded.Until(() => elapsed.Elapsed > TimeSpan.FromSeconds(6), "the limit of the killed command");
        await server.HeartbeatsAsync(1);
        Assert.False(daemon.HasExited);
        Assert.Equal(JobStatus.Running, (await rig.GetAsync(job)).Job!.Status);

        rig.Release(job);
        var (exit, _, stderr) = await Drain(rig);

        Assert.True(exit == 0, stderr);
        Assert.True(daemon.HasExited);
        Assert.Equal(0, server.Claims);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Client_start_keeps_the_intake_off_and_the_status_names_atf_start(bool clientStarts)
    {
        using var server = new TlsServer();
        using var rig = new SpikeRig();
        await rig.InitAsync();
        server.Connect(rig.StateDir);
        var (prepared, _, stderr) = await Drain(rig);
        Assert.True(prepared == 0, stderr);

        if (clientStarts) { await rig.StartBridgeAsync(); }
        else { await rig.StartDaemonAsync(); }
        await server.HeartbeatsAsync(3);
        var (exit, stdout, error) = await rig.RunToExitAsync(["prfactory", "status", "--state-dir", rig.StateDir]);

        Assert.True(exit == 0, error);
        Assert.Contains("Intake: off (atf drain prepared this machine for a stop). Run atf start to turn it on.", stdout, StringComparison.Ordinal);
        Assert.Equal(0, server.Claims);
        Assert.DoesNotContain(TlsServer.Token, stdout + error + string.Join('\n', rig.DaemonLog), StringComparison.Ordinal);
    }

    /// <summary>One hello and one request on a raw socket; the answer is the JSON text of the daemon.</summary>
    static async Task<JsonElement> SendRaw(SpikeRig rig, IpcRequest request, string? credential = null, string? principal = null)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(rig.SocketPath), Ct);
        await using var stream = new NetworkStream(socket);

        async Task<JsonElement> Exchange(IpcRequest sent)
        {
            await Frames.WriteAsync(stream, sent with { ProtocolVersion = IpcProtocol.Version }, IpcJson.Default.IpcRequest, Ct);
            var header = new byte[4];
            await stream.ReadExactlyAsync(header, Ct);
            var body = new byte[System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header)];
            await stream.ReadExactlyAsync(body, Ct);
            return JsonElement.Parse(body);
        }

        var hello = await Exchange(new IpcRequest { Op = IpcProtocol.Hello, Credential = credential ?? rig.Credential, Principal = principal });
        return hello.GetProperty("ok").GetBoolean() ? await Exchange(request) : hello;
    }

    static string[] Names(JsonElement element) => [.. element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Drain_operations_use_the_exact_field_names_on_the_socket()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var rig = new SpikeRig();
        await rig.InitAsync();
        await rig.StartDaemonAsync();
        var job = await HeldJob(rig);
        var run = Guid.NewGuid().ToString("D");

        var waiting = (await SendRaw(rig, new IpcRequest { Op = "drain_status" })).GetProperty("drain");
        Assert.Equal(["phase", "run", "settled", "work"], Names(waiting));
        Assert.Equal(["holds", "id", "kind", "name", "reason", "state"], Names(Assert.Single(waiting.GetProperty("work").EnumerateArray())));
        Assert.Equal("invalid_request", (await SendRaw(rig, new IpcRequest { Op = "drain_handover" })).GetProperty("error").GetString());
        Assert.Equal("intake_on", (await SendRaw(rig, new IpcRequest { Op = "drain_handover", DrainRun = run })).GetProperty("error").GetString());
        Assert.Equal(JobStatus.Running, (await rig.GetAsync(job)).Job!.Status);
        PRFactoryConnection.TurnIntakeOff(StateDirectory.Open(rig.StateDir));

        var started = (await SendRaw(rig, new IpcRequest { Op = "drain_handover", DrainRun = run })).GetProperty("drain");

        Assert.Equal(run, started.GetProperty("run").GetString());
        await Bounded.Until<object>(async () =>
        {
            var status = (await SendRaw(rig, new IpcRequest { Op = "drain_status", DrainRun = run })).GetProperty("drain");
            return status.GetProperty("phase").GetString() == "done" ? "done" : null;
        }, "phase done");
    }

    [Theory]
    [InlineData("wrong credential", null, IpcProtocol.Unauthenticated)]
    [InlineData(null, "root", IpcProtocol.IdentityMismatch)]
    public async Task Drain_handover_with_a_wrong_credential_or_principal_is_refused_and_stops_nothing(string? credential, string? principal, string refusal)
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var rig = new SpikeRig();
        await rig.InitAsync();
        await rig.StartDaemonAsync();
        var job = await HeldJob(rig);
        PRFactoryConnection.TurnIntakeOff(StateDirectory.Open(rig.StateDir));

        var refused = await SendRaw(rig, new IpcRequest { Op = "drain_handover", DrainRun = Guid.NewGuid().ToString("D") }, credential, principal);

        Assert.Equal(refusal, refused.GetProperty("error").GetString());
        Assert.Equal(JobStatus.Running, (await rig.GetAsync(job)).Job!.Status);
        var status = (await SendRaw(rig, new IpcRequest { Op = "drain_status" })).GetProperty("drain");
        Assert.Equal("waiting", status.GetProperty("phase").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("run").ValueKind);
    }
}
