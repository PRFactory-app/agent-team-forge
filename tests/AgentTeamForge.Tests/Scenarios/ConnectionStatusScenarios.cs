using System.Net;
using System.Net.Sockets;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Scenarios;

/// <summary><c>atf prfactory status</c> with the real binary, the real daemon and a PRFactory over TLS.</summary>
public sealed class ConnectionStatusScenarios
{
    static Task<(int Exit, string Stdout, string Stderr)> Status(SpikeRig rig, params string[] extra) =>
        rig.RunToExitAsync(["prfactory", "status", "--state-dir", rig.StateDir, .. extra]);

    static string Error(string stderr) => Assert.Single(stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public async Task Online_machine_is_connected_and_exits_0()
    {
        using var server = new TlsServer();
        using var rig = new SpikeRig();
        await rig.InitAsync();
        server.Connect(rig.StateDir);
        await rig.StartDaemonAsync();

        var (exit, stdout, stderr) = await Status(rig, "--wait-seconds", "60");

        Assert.True(exit == 0, stderr);
        Assert.Contains("Connected to PRFactory", stdout, StringComparison.Ordinal);
        Assert.Empty(stderr);
        Assert.DoesNotContain(TlsServer.Token, stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rejected_token_exits_1_with_one_line()
    {
        using var server = new TlsServer { Rejecting = true };
        using var rig = new SpikeRig();
        await rig.InitAsync();
        server.Connect(rig.StateDir);
        await rig.StartDaemonAsync();
        await Bounded.Until(() => File.Exists(Path.Combine(rig.StateDir, "prfactory.rejected")), "the token rejection");

        var (exit, stdout, stderr) = await Status(rig, "--wait-seconds", "3600");

        Assert.Equal(1, exit);
        Assert.Contains("rejected the worker token", Error(stderr), StringComparison.Ordinal);
        Assert.DoesNotContain(TlsServer.Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Closed_port_is_not_reachable()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Assert.Equal(0, PRFactoryConnection.Run(StateDirectory.Open(rig.StateDir), "connect",
            new Dictionary<string, string> { ["url"] = $"https://127.0.0.1:{port}/", ["token-scope"] = "tenant-wide" },
            [], new StringReader(TlsServer.Token)));
        await rig.StartDaemonAsync();

        (int Exit, string Stdout, string Stderr) result = (0, "", "");
        await Bounded.Until<string>(async () =>
        {
            result = await Status(rig);
            return result.Stderr.Contains("has not answered yet", StringComparison.Ordinal) ? null : result.Stderr;
        }, "a failed attempt");
        var (exit, stdout, stderr) = result;

        Assert.Equal(1, exit);
        Assert.StartsWith("error: PRFactory is not reachable: ", Error(stderr), StringComparison.Ordinal);
        Assert.DoesNotContain(TlsServer.Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stopped_daemon_and_missing_connection_are_named_and_start_no_daemon()
    {
        using var server = new TlsServer();
        using var rig = new SpikeRig();
        await rig.InitAsync();

        var unconnected = await Status(rig);
        server.Connect(rig.StateDir);
        var stopped = await Status(rig);

        Assert.Equal(1, unconnected.Exit);
        Assert.Contains("not connected to a PRFactory workspace", Error(unconnected.Stderr), StringComparison.Ordinal);
        Assert.Equal(1, stopped.Exit);
        Assert.Contains("daemon is not started", Error(stopped.Stderr), StringComparison.Ordinal);
        using var free = DaemonLock.TryAcquire(Path.Combine(rig.StateDir, "daemon.lock"));
        Assert.NotNull(free);
        Assert.Equal(0, server.Heartbeats);
    }

    [Fact]
    public async Task Wait_after_start_ends_when_the_machine_connects()
    {
        using var server = new TlsServer { Failing = true };
        using var rig = new SpikeRig();
        await rig.InitAsync();
        server.Connect(rig.StateDir);
        var (started, _, error) = await rig.RunToExitAsync(["start", "--state-dir", rig.StateDir]);
        Assert.True(started == 0, error);

        var waiting = Status(rig, "--wait-seconds", "3600");
        await Bounded.Until(() => Volatile.Read(ref server.Refused) >= 2, "a failed attempt");
        Assert.False(waiting.IsCompleted);
        server.Failing = false;
        var (exit, _, stderr) = await waiting;

        Assert.True(exit == 0, stderr);
    }
}
