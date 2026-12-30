using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary><c>atf prfactory status</c> with a fake daemon call and clock, and the heartbeat loop that records the result.</summary>
public sealed class ConnectionStatusTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    const string Url = "https://example.test";
    const string Token = "secret-worker-token";

    [Fact]
    public async Task Timeout_and_connection_errors_are_not_reachable()
    {
        using var rig = new Rig();
        Exception[] errors =
        [
            new TaskCanceledException(),
            new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"),
            new HttpRequestException(HttpRequestError.NameResolutionError, "Name or service not known"),
            new HttpRequestException(HttpRequestError.Unknown, "reset", new IOException("reset", new SocketException((int)SocketError.ConnectionReset))),
        ];
        foreach (var error in errors)
        {
            var state = await rig.HeartbeatAsync(_ => throw error);

            Assert.Equal("unreachable", state.State);
            var (exit, _, stderr) = await rig.StatusAsync(state);
            Assert.Equal(1, exit);
            Assert.StartsWith("error: PRFactory is not reachable: ", Assert.Single(Lines(stderr)), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("ca")]
    [InlineData("identity")]
    [InlineData("503")]
    [InlineData("tls")]
    public async Task Other_causes_are_named(string cause)
    {
        using var rig = new Rig();
        var expected = cause;
        Func<HttpRequestMessage, HttpResponseMessage>? server = null;
        if (cause == "ca")
        {
            var (ca, _) = TestTls.Issue();
            var file = TestTls.WritePem(rig.Dir.Path, ca);
            rig.Connect(Token, caFile: file);
            File.WriteAllText(file, "not a certificate");
            expected = "CA file " + file;
        }
        else if (cause == "identity")
        {
            PRFactoryConnection.WritePrivate(rig.Dir.File("prfactory-machine.json"), "{"u8.ToArray());
            server = Registered;
            expected = "prfactory-machine.json";
        }
        else if (cause == "503") { server = _ => new(HttpStatusCode.ServiceUnavailable); }
        else
        {
            server = _ => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established",
                new AuthenticationException("untrusted"));
            expected = "SSL connection";
        }

        var state = await rig.HeartbeatAsync(server);
        var (exit, _, stderr) = await rig.StatusAsync(state);

        Assert.Equal(1, exit);
        var line = Assert.Single(Lines(stderr));
        Assert.Contains(expected, line, StringComparison.Ordinal);
        Assert.DoesNotContain("not reachable", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tick_error_keeps_the_connection()
    {
        using var rig = new Rig();

        var state = await rig.HeartbeatAsync(Registered, tick: () => throw new InvalidOperationException("tick"));

        Assert.Equal("connected", state.State);
        var (exit, stdout, stderr) = await rig.StatusAsync(state);
        Assert.Equal(0, exit);
        Assert.Contains("Connected to PRFactory", stdout, StringComparison.Ordinal);
        Assert.Empty(stderr);
    }

    [Fact]
    public async Task Unreachable_heartbeat_after_slow_ticks_is_reported_and_retried()
    {
        using var rig = new Rig();
        var clock = new ManualTimeProvider();
        var contact = new PRFactoryContact();
        using var stop = new CancellationTokenSource();
        var events = new List<string>();
        PRFactoryContactState? failed = null;
        var heartbeats = 0;
        await PRFactoryHeartbeat.RunAsync(rig.State, stop.Token,
            () => new MachineIdentityTests.Fake(request =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/heartbeat", StringComparison.Ordinal)) { return Registered(request); }
                events.Add("heartbeat");
                if (++heartbeats == 1) { throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"); }
                stop.Cancel();
                return Registered(request);
            }),
            (span, _) =>
            {
                if (heartbeats == 1)
                {
                    events.Add($"wait {span.TotalSeconds}");
                    failed = contact.Read(PRFactoryConnection.SettingsVersion(rig.State));
                }
                clock.Advance(span);
                return Task.CompletedTask;
            },
            onConnected: (_, _, _, _, _) => { clock.Advance(TimeSpan.FromSeconds(8)); return Task.CompletedTask; },
            activeWork: () => true, contact: contact, clock: clock);

        Assert.Equal(["heartbeat", "wait 1", "heartbeat"], events.Take(3));
        var (exit, _, stderr) = await rig.StatusAsync(failed!);
        Assert.Equal(1, exit);
        Assert.StartsWith("error: PRFactory is not reachable: ", Assert.Single(Lines(stderr)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_tick_between_heartbeats_keeps_the_connection_and_retries()
    {
        using var rig = new Rig();
        var clock = new ManualTimeProvider();
        var contact = new PRFactoryContact();
        using var stop = new CancellationTokenSource();
        var events = new List<string>();
        var logs = new List<string>();
        PRFactoryContactState? afterFailure = null;
        var thrown = false;
        await PRFactoryHeartbeat.RunAsync(rig.State, stop.Token,
            () => new MachineIdentityTests.Fake(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/heartbeat", StringComparison.Ordinal))
                {
                    events.Add("heartbeat");
                    stop.Cancel();
                }
                return Registered(request);
            }),
            (span, _) =>
            {
                if (thrown)
                {
                    events.Add($"wait {span.TotalSeconds}");
                    afterFailure ??= contact.Read(PRFactoryConnection.SettingsVersion(rig.State));
                }
                clock.Advance(span);
                return Task.CompletedTask;
            },
            logs.Add,
            (_, _, _, intake, _) =>
            {
                if (intake || thrown) { return Task.CompletedTask; }
                thrown = true;
                throw new InvalidOperationException("tick");
            },
            activeWork: () => true, contact: contact, clock: clock);

        Assert.Equal(["wait 1", "heartbeat"], events.Take(2));
        Assert.Contains(logs, line => line.Contains("InvalidOperationException", StringComparison.Ordinal) && line.Contains("retry in 1s", StringComparison.Ordinal));
        Assert.Equal(0, (await rig.StatusAsync(afterFailure!)).Exit);
    }

    [Theory]
    [InlineData(Token)]
    [InlineData("another-token")]
    public async Task New_connect_makes_the_earlier_contact_invalid(string token)
    {
        using var rig = new Rig();
        var contact = new PRFactoryContact();
        Assert.Equal("connected", (await rig.HeartbeatAsync(Registered, contact: contact)).State);
        // The write time has a coarse resolution.
        await Task.Delay(50, Ct);

        rig.Connect(token);

        var state = contact.Read(PRFactoryConnection.SettingsVersion(rig.State));
        Assert.Equal("waiting", state.State);
        Assert.Equal(1, (await rig.StatusAsync(state)).Exit);
    }

    [Fact]
    public async Task New_daemon_has_no_earlier_contact()
    {
        using var rig = new Rig();
        await rig.HeartbeatAsync(Registered);

        var state = new PRFactoryContact().Read(PRFactoryConnection.SettingsVersion(rig.State));

        Assert.Equal("waiting", state.State);
    }

    [Theory]
    [InlineData(1, 180)]
    [InlineData(30, 180)]
    [InlineData(120, 240)]
    public async Task Old_contact_gives_its_time(int interval, int limit)
    {
        using var rig = new Rig();
        var clock = new UtcClock();
        var contact = new PRFactoryContact(clock);
        var settings = DateTime.UtcNow;
        var accepted = clock.Now;
        contact.Accepted(settings, TimeSpan.FromSeconds(interval));

        clock.Now = accepted.AddSeconds(limit);
        Assert.Equal("connected", contact.Read(settings).State);
        clock.Now = accepted.AddSeconds(limit + 1);
        var (exit, _, stderr) = await rig.StatusAsync(contact.Read(settings));

        Assert.Equal(1, exit);
        Assert.Contains($"{accepted:u}", Assert.Single(Lines(stderr)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Daemon_without_a_result_has_no_answer_yet()
    {
        using var rig = new Rig();

        var (exit, _, stderr) = await rig.StatusAsync(new("waiting"));

        Assert.Equal(1, exit);
        Assert.Equal("error: PRFactory has not answered yet", Assert.Single(Lines(stderr)));
    }

    [Fact]
    public async Task Wait_that_ends_gives_the_last_reason()
    {
        using var rig = new Rig();

        var (exit, _, stderr) = await rig.StatusSequenceAsync(
            asked => asked < 3 ? new("waiting") : new("unreachable", Detail: "refused"), wait: "5");

        Assert.Equal(1, exit);
        Assert.Equal("error: PRFactory is not reachable: refused", Assert.Single(Lines(stderr)));
        Assert.Equal(TimeSpan.FromSeconds(5), rig.Waited);
    }

    [Theory]
    [InlineData("unconnected", "not connected to a PRFactory workspace")]
    [InlineData("rejected", "rejected the worker token")]
    [InlineData("older", "older than this command")]
    public async Task Wait_ends_at_once_for_a_final_reason(string reason, string expected)
    {
        using var rig = new Rig();
        if (reason == "unconnected") { File.Delete(rig.Dir.File("prfactory.json")); }
        if (reason == "rejected") { PRFactoryConnection.MarkRejected(rig.State); }

        var (exit, _, stderr) = await rig.StatusAsync(
            _ => new IpcResponse(false, IpcProtocol.UnknownOp), wait: "60");

        Assert.Equal(1, exit);
        Assert.Contains(expected, Assert.Single(Lines(stderr)), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.Zero, rig.Waited);
    }

    [Fact]
    public async Task Older_daemon_asks_for_a_restart()
    {
        using var rig = new Rig();

        var (exit, _, stderr) = await rig.StatusAsync(_ => new IpcResponse(false, IpcProtocol.UnknownOp));

        Assert.Equal(1, exit);
        Assert.Contains("atf stop and then atf start", Assert.Single(Lines(stderr)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fence_list_error_keeps_exit_0()
    {
        using var rig = new Rig();

        var (exit, stdout, stderr) = await rig.StatusAsync(request => request.Op == IpcProtocol.PRFactoryFences
            ? new IpcResponse(false, "internal_error")
            : Answer(new("connected", DateTimeOffset.UtcNow)));

        Assert.Equal(0, exit);
        Assert.Contains("Connected to PRFactory", stdout, StringComparison.Ordinal);
        Assert.Contains("could not be listed (internal_error)", Assert.Single(Lines(stderr)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("x")]
    [InlineData("2147483648")]
    [InlineData("true")]
    public async Task Invalid_wait_value_exits_64(string value)
    {
        using var rig = new Rig();

        var (exit, stdout, stderr) = await rig.StatusAsync(_ => throw new InvalidOperationException("no call"), wait: value);

        Assert.Equal(64, exit);
        Assert.Empty(stdout);
        Assert.Contains("usage: atf prfactory status [--wait-seconds SECONDS]", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    public async Task No_state_shows_the_token(string wait)
    {
        using var rig = new Rig();
        var failed = await rig.HeartbeatAsync(_ => new(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent($"{{\"message\":\"bad token {Token}\"}}", Encoding.UTF8, "application/json"),
        });
        Assert.Contains("***", failed.Detail, StringComparison.Ordinal);

        foreach (var state in new PRFactoryContactState[] { failed, new("waiting"), new("connected", DateTimeOffset.UtcNow) })
        {
            var (_, stdout, stderr) = await rig.StatusAsync(_ => Answer(state), wait);
            Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
        }
    }

    static IpcResponse Answer(PRFactoryContactState state) => new(true) { Connection = state, Fences = [] };

    static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static HttpResponseMessage Registered(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        "/api/worker/capabilities" => new(HttpStatusCode.NotFound),
        _ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"machineId\":\"0f7c3a55-1f8e-4a52-9c1c-2f7c2b9b1d11\",\"heartbeatIntervalSeconds\":30}",
                Encoding.UTF8, "application/json"),
        },
    };

    sealed class UtcClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A connected state directory with a database file, so that the command asks the fake daemon.</summary>
    sealed class Rig : IDisposable
    {
        public TempStateDir Dir { get; } = new();
        public StateDirectory State { get; }
        public TimeSpan Waited { get; private set; }

        public Rig()
        {
            State = StateDirectory.Open(Dir.Path);
            Connect(Token);
            PRFactoryConnection.WritePrivate(State.Database, []);
        }

        public void Connect(string token, string? caFile = null)
        {
            var options = new Dictionary<string, string> { ["url"] = Url, ["token-scope"] = "tenant-wide" };
            if (caFile is not null) { options["ca-file"] = caFile; }
            Assert.Equal(0, PRFactoryConnection.Run(State, "connect", options, [], new StringReader(token)));
        }

        /// <summary>One pass of the real loop; a null server leaves the HTTP handler to the loop.</summary>
        public async Task<PRFactoryContactState> HeartbeatAsync(Func<HttpRequestMessage, HttpResponseMessage>? server,
            Action? tick = null, PRFactoryContact? contact = null)
        {
            contact ??= new PRFactoryContact();
            using var stop = new CancellationTokenSource();
            await PRFactoryHeartbeat.RunAsync(State, stop.Token,
                server is null ? null : () => new MachineIdentityTests.Fake(server),
                (_, _) => { stop.Cancel(); return Task.CompletedTask; },
                onConnected: (_, _, _, _, _) => { tick?.Invoke(); return Task.CompletedTask; },
                contact: contact);
            return contact.Read(PRFactoryConnection.SettingsVersion(State));
        }

        public Task<(int Exit, string Stdout, string Stderr)> StatusAsync(PRFactoryContactState state) => StatusAsync(_ => Answer(state));

        public Task<(int Exit, string Stdout, string Stderr)> StatusSequenceAsync(Func<int, PRFactoryContactState> state, string wait)
        {
            var asked = 0;
            return StatusAsync(request => Answer(request.Op == IpcProtocol.PRFactoryConnection ? state(++asked) : new("waiting")), wait);
        }

        public async Task<(int Exit, string Stdout, string Stderr)> StatusAsync(Func<IpcRequest, IpcResponse> daemon, string? wait = null)
        {
            var clock = new ManualTimeProvider();
            Waited = TimeSpan.Zero;
            var ports = new StatusPorts((request, _) => Task.FromResult(daemon(request)),
                (span, _) => { Waited += span; clock.Advance(span); return Task.CompletedTask; }, clock);
            var options = new Dictionary<string, string>();
            if (wait is not null) { options["wait-seconds"] = wait; }
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = await PRFactoryStatus.RunAsync(State, options, ports, stdout, stderr, Ct);
            return (exit, stdout.ToString(), stderr.ToString());
        }

        public void Dispose() => Dir.Dispose();
    }
}
