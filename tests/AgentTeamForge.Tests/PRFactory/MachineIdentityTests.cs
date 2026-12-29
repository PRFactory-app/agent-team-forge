using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class MachineIdentityTests
{
    const string Url = "https://example.test";
    const string Unreachable = "https://127.0.0.1:1";
    const string IdentityName = "prfactory-machine.json";
    const string Correct = "{\"fingerprint\":\"8ad6f5c0-a4f0-42dc-8c29-59677ea37949\"}";
    const string Shortened = "{\"fingerprint\":\"8ad6f5c0-a4f0-42dc-8c29-59677ea3794\"}";
    const string Truncated = "{\"fingerprint\":\"8ad6f5c0-";

    static string OldText => $"{Environment.MachineName}:{Environment.UserName}";

    [Fact]
    public async Task Pinned_ticket_runs_on_the_same_machine_after_a_host_name_change()
    {
        using var dir = new TempStateDir();
        var state = Connected(dir);
        using var h = new ChainHarness(new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            ReadOnly = true,
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Do work"
        });
        h.Server.Offered = false;
        var registrations = new RegistrationServer();

        await RunUntilRegistered(state, registrations, "host-a");
        var pinned = Assert.Single(registrations.Machines.Values).Id;
        h.Server.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/poll", StringComparison.Ordinal)
            && !request.RequestUri.Query.Contains($"machineId={pinned:D}", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK) { Content = new StringContent("{\"workItems\":[]}", Encoding.UTF8, "application/json") }
            : null;
        h.Server.Offered = true;

        using var stop = new CancellationTokenSource();
        var ran = 0;
        var ticks = 0;
        await PRFactoryHeartbeat.RunAsync(state, stop.Token, () => registrations.Handler(),
            (_, _) =>
            {
                ran += h.RunQueued(_ => { }).Count;
                if (++ticks == 3) { stop.Cancel(); }
                return Task.CompletedTask;
            },
            onConnected: (_, _, machine, intake, ct) => h.Adapter().TickAsync(machine, ct, intake), machineName: "host-b");

        Assert.Equal(2, registrations.Bodies.Count);
        Assert.Equal(pinned, Assert.Single(registrations.Machines.Values).Id);
        Assert.Equal(pinned, Assert.Single(h.Server.ClaimMachines));
        Assert.Equal(1, ran);
        Assert.Single(h.Server.Completions);
        Assert.Empty(h.Server.Failures);
    }

    [Fact]
    public async Task Host_name_change_updates_the_visible_name_without_an_added_machine()
    {
        using var dir = new TempStateDir();
        var state = Connected(dir);
        var server = new RegistrationServer();

        await RunUntilRegistered(state, server, "host-a");
        await RunUntilRegistered(state, server, "host-b");

        Assert.Equal(2, server.Bodies.Count);
        Assert.Equal("host-b", Assert.Single(server.Machines.Values).Name);
        Assert.Equal(["host-a", "host-b"], server.Bodies.Select(body => Property(body, "machineName")));
        var saved = Property(File.ReadAllText(dir.File(IdentityName)), "fingerprint");
        Assert.Equal([saved, saved], server.Bodies.Select(body => Property(body, "machineFingerprint")));
    }

    [Fact]
    public async Task Two_new_installations_on_one_host_are_two_machines()
    {
        using var a = new TempStateDir();
        using var b = new TempStateDir();
        var first = Connected(a);
        var second = Connected(b);
        var server = new RegistrationServer();

        await RunUntilRegistered(first, server, "host-a");
        await RunUntilRegistered(second, server, "host-a");
        Assert.Equal(2, server.Machines.Count);
        Assert.Equal(2, server.Machines.Values.Select(m => m.Id).Distinct().Count());
        var identity = File.ReadAllBytes(b.File(IdentityName));

        await RunUntilRegistered(first, server, "host-c");

        Assert.Equal(2, server.Machines.Count);
        Assert.Equal(["host-a", "host-c"], server.Machines.Values.Select(m => m.Name).Order());
        Assert.Equal(identity, File.ReadAllBytes(b.File(IdentityName)));
    }

    [Theory]
    [InlineData("accepted token")]
    [InlineData("rejected token")]
    [InlineData("settings not valid")]
    [InlineData("empty user part")]
    public async Task Upgrade_keeps_the_old_fingerprint_when_the_daemon_starts(string variant)
    {
        using var dir = new TempStateDir();
        var state = Upgraded(dir);
        var server = new RegistrationServer();

        switch (variant)
        {
            case "accepted token":
                var initial = server.Add(OldText, "before");
                await RunUntilRegistered(state, server, null);
                await RunUntilRegistered(state, server, "host-b");
                Assert.Equal(OldText, Saved(dir));
                Assert.Equal([OldText, OldText], server.Bodies.Select(body => Property(body, "machineFingerprint")));
                Assert.Equal((initial, "host-b"), Assert.Single(server.Machines.Values));
                break;
            case "rejected token":
                PRFactoryConnection.MarkRejected(state);
                await RunUntilRegistered(state, server, null);
                Assert.Equal(OldText, Saved(dir));
                Assert.Equal(0, server.Requests);
                break;
            case "settings not valid":
                Directory.Delete(dir.File("repo"));
                await RunUntilRegistered(state, server, null);
                Assert.Equal(OldText, Saved(dir));
                Assert.Equal(0, server.Requests);
                break;
            default:
                Write(dir, "{\"fingerprint\":\"old-host:\"}");
                var before = File.ReadAllBytes(dir.File(IdentityName));
                await RunUntilRegistered(state, server, "host-b");
                Assert.Equal("old-host:", Property(Assert.Single(server.Bodies), "machineFingerprint"));
                Assert.Equal(before, File.ReadAllBytes(dir.File(IdentityName)));
                break;
        }
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("login")]
    [InlineData("disconnect and connect")]
    public async Task Upgrade_keeps_the_old_fingerprint_when_a_connection_command_runs_first(string variant)
    {
        using var dir = new TempStateDir();
        var state = Upgraded(dir);
        var server = new RegistrationServer();
        var initial = server.Add(OldText, "before");

        if (variant == "login")
        {
            Assert.Equal(0, await Login(state, Url, new DeviceLink()));
        }
        else
        {
            if (variant == "disconnect and connect")
            {
                Assert.Equal(0, Command(state, "disconnect"));
                Assert.Equal(OldText, Saved(dir));
            }
            Assert.Equal(0, Connect(state, dir));
        }
        Assert.Equal(OldText, Saved(dir));
        await RunUntilRegistered(state, server, "host-b");

        Assert.Equal(OldText, Property(Assert.Single(server.Bodies), "machineFingerprint"));
        Assert.Equal(initial, Assert.Single(server.Machines.Values).Id);
    }

    [Fact]
    public async Task Disconnect_and_connect_keep_the_identity()
    {
        using var dir = new TempStateDir();
        var state = StateDirectory.Open(dir.Path);
        var server = new RegistrationServer();
        Assert.Equal(0, Connect(state, dir));
        await RunUntilRegistered(state, server, "host-a");
        var identity = File.ReadAllBytes(dir.File(IdentityName));

        Assert.Equal(0, Command(state, "disconnect"));
        Assert.False(File.Exists(dir.File("prfactory.json")));
        Assert.False(File.Exists(dir.File("prfactory.token")));
        Assert.Equal(identity, File.ReadAllBytes(dir.File(IdentityName)));
        Assert.Equal(0, Connect(state, dir));
        await RunUntilRegistered(state, server, "host-a");

        Assert.Equal(identity, File.ReadAllBytes(dir.File(IdentityName)));
        var sent = server.Bodies.Select(body => Property(body, "machineFingerprint")).ToArray();
        Assert.Equal(2, sent.Length);
        Assert.Equal(sent[0], sent[1]);
        Assert.True(Guid.TryParseExact(sent[0], "D", out _));
        Assert.Single(server.Machines);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("connect")]
    public async Task First_connection_saves_a_unique_identity(string command)
    {
        using var a = new TempStateDir();
        using var b = new TempStateDir();
        var server = new RegistrationServer();
        var saved = new List<string>();
        foreach (var dir in new[] { a, b })
        {
            var state = StateDirectory.Open(dir.Path);
            Assert.Equal(0, command == "login" ? await Login(state, Url, new DeviceLink()) : Connect(state, dir));
            var value = Property(File.ReadAllText(dir.File(IdentityName)), "fingerprint");
            Assert.True(Guid.TryParse(value, out var id));
            Assert.Equal(id.ToString("D"), value);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(StateDirectory.PrivateFile, File.GetUnixFileMode(dir.File(IdentityName)));
            }
            saved.Add(value);
            await RunUntilRegistered(state, server, "host-a");
        }

        Assert.NotEqual(saved[0], saved[1]);
        Assert.Equal(saved, server.Bodies.Select(body => Property(body, "machineFingerprint")));
        Assert.Equal(2, server.Machines.Count);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(Truncated, false)]
    [InlineData("{\"fingerprint\":\" \"}", false)]
    [InlineData(Shortened, false)]
    [InlineData(Correct, true)]
    public async Task Unusable_identity_is_shown_by_status_and_registers_nothing(string content, bool readableByOthers)
    {
        Assert.SkipWhen(readableByOthers && OperatingSystem.IsWindows(), "needs Unix file modes");
        using var dir = new TempStateDir();
        var state = Connected(dir);
        var path = dir.File(IdentityName);
        Write(dir, content);
        if (readableByOthers && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, StateDirectory.PrivateFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        var bytes = File.ReadAllBytes(path);
        var mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(path);
        var server = new RegistrationServer();
        var logs = new List<string>();
        var delays = new List<TimeSpan>();
        using var stop = new CancellationTokenSource();
        var requestsBeforeRepair = -1;
        (int Exit, string Output, string Error) status = default;
        byte[] after = [];
        UnixFileMode modeAfter = default;

        // The loop catches what a delay throws, so the delay only records; the assertions follow the loop.
        await PRFactoryHeartbeat.RunAsync(state, stop.Token, () => server.Handler(),
            async (span, _) =>
            {
                delays.Add(span);
                if (delays.Count == 3)
                {
                    requestsBeforeRepair = server.Requests;
                    status = await Atf(null, "prfactory", "status", "--state-dir", dir.Path);
                    after = File.ReadAllBytes(path);
                    if (!OperatingSystem.IsWindows()) { modeAfter = File.GetUnixFileMode(path); }
                    Write(dir, Correct);
                }
                else if (delays.Count > 3) { stop.Cancel(); }
            },
            logs.Add);

        Assert.Equal(0, requestsBeforeRepair);
        Assert.Equal(1, status.Exit); // The test runs no daemon process.
        Assert.Contains(path, status.Output, StringComparison.Ordinal);
        Assert.Contains("atf prfactory disconnect", status.Output, StringComparison.Ordinal);
        Assert.Contains("pins", status.Output, StringComparison.Ordinal);
        Assert.Equal(bytes, after);
        Assert.Equal(mode, modeAfter);
        Assert.All(delays.Take(3), wait => Assert.True(wait <= TimeSpan.FromSeconds(60)));
        Assert.Contains(logs, line => line.Contains(path, StringComparison.Ordinal));
        Assert.Equal("8ad6f5c0-a4f0-42dc-8c29-59677ea37949", Property(Assert.Single(server.Bodies), "machineFingerprint"));
    }

    [Theory]
    [InlineData("login", Truncated, false)]
    [InlineData("login", Truncated, true)]
    [InlineData("login", Shortened, false)]
    [InlineData("login", Shortened, true)]
    [InlineData("connect", Truncated, false)]
    [InlineData("connect", Truncated, true)]
    [InlineData("connect", Shortened, false)]
    [InlineData("connect", Shortened, true)]
    [InlineData("login", null, false)]
    [InlineData("connect", null, false)]
    public async Task Connection_command_fails_without_a_usable_identity(string command, string? content, bool connected)
    {
        Assert.SkipWhen(content is null && (OperatingSystem.IsWindows() || Environment.UserName == "root"), "needs file modes that refuse the write");
        using var dir = new TempStateDir();
        var state = StateDirectory.Open(dir.Path);
        if (connected) { Assert.Equal(0, await Login(state, Unreachable, new DeviceLink())); }
        if (content is not null) { Write(dir, content); }
        var before = Snapshot(dir);
        var link = new DeviceLink();
        if (content is null && !OperatingSystem.IsWindows()) { File.SetUnixFileMode(dir.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute); }
        try
        {
            var failure = await Assert.ThrowsAsync<StateDirectoryException>(async () =>
            {
                if (command == "login") { await Login(state, Unreachable, link); }
                else { Connect(state, dir, Unreachable); }
            });
            Assert.Equal(content is null ? "prfactory_identity_unsaved" : "prfactory_identity_unusable", failure.Code);
            Assert.Contains(dir.File(IdentityName), failure.Message, StringComparison.Ordinal);
            Assert.Equal(0, link.Requests);
        }
        finally
        {
            if (content is null && !OperatingSystem.IsWindows()) { File.SetUnixFileMode(dir.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }
        if (content is not null)
        {
            var run = command == "login"
                ? await Atf("", "login", "--url", Unreachable, "--no-browser", "--state-dir", dir.Path)
                : await Atf("fake-token\n", "prfactory", "connect", "--url", Unreachable, "--token-scope", "tenant-wide", "--state-dir", dir.Path);
            Assert.Equal(78, run.Exit);
            Assert.Contains(dir.File(IdentityName), run.Error, StringComparison.Ordinal);
        }
        Assert.Equal(before, Snapshot(dir));
    }

    [Fact]
    public async Task Existing_identity_is_never_replaced()
    {
        using var dir = new TempStateDir();
        var state = StateDirectory.Open(dir.Path);
        using var start = new ManualResetEventSlim();
        var calls = Enumerable.Range(0, 16).Select(_ => Task.Factory.StartNew(() =>
        {
            start.Wait();
            return PRFactoryMachineIdentity.Ensure(state);
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        start.Set();
        var values = (await Task.WhenAll(calls)).ToList();
        var saved = Saved(dir);
        values.Add(PRFactoryMachineIdentity.Ensure(state, "other-host"));

        Assert.All(values, value => Assert.Equal(saved, value));
        Assert.True(Guid.TryParseExact(saved, "D", out _));
        Assert.Single(Directory.GetFiles(dir.Path, "prfactory-machine*"));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    [Fact]
    public async Task Disconnect_completes_with_an_unusable_identity()
    {
        using var dir = new TempStateDir();
        Connected(dir);
        Write(dir, Truncated);
        var bytes = File.ReadAllBytes(dir.File(IdentityName));

        var run = await Atf(null, "prfactory", "disconnect", "--state-dir", dir.Path);

        Assert.Equal(0, run.Exit);
        Assert.Contains(dir.File(IdentityName), run.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(dir.File("prfactory.json")));
        Assert.False(File.Exists(dir.File("prfactory.token")));
        Assert.Equal(bytes, File.ReadAllBytes(dir.File(IdentityName)));
    }

    static int Command(StateDirectory state, string action) =>
        PRFactoryConnection.Run(state, action, new Dictionary<string, string>(), [], new StringReader(""));

    static int Connect(StateDirectory state, TempStateDir dir, string url = Url)
    {
        var repository = Directory.Exists(dir.File("repo")) ? dir.File("repo") : null;
        // A state directory without write access cannot get a new directory; its own path serves as the mapped one.
        if (repository is null)
        {
            repository = !OperatingSystem.IsWindows() && !File.GetUnixFileMode(dir.Path).HasFlag(UnixFileMode.UserWrite)
                ? dir.Path : Directory.CreateDirectory(dir.File("repo")).FullName;
        }
        return PRFactoryConnection.Run(state, "connect", new Dictionary<string, string> { ["url"] = url },
            ["--repo", $"8ad6f5c0-0000-0000-0000-000000000001={repository}"], new StringReader("fake-token\n"));
    }

    static StateDirectory Connected(TempStateDir dir)
    {
        var state = StateDirectory.Open(dir.Path);
        Assert.Equal(0, Connect(state, dir));
        return state;
    }

    /// <summary>The files of a connection that an older version saved: no identity.</summary>
    static StateDirectory Upgraded(TempStateDir dir)
    {
        var state = Connected(dir);
        File.Delete(dir.File(IdentityName));
        return state;
    }

    static async Task<int> Login(StateDirectory state, string url, DeviceLink link) =>
        await PRFactoryLogin.RunAsync(state, new Dictionary<string, string> { ["url"] = url }, new StringWriter(), new StringWriter(),
            link, _ => { }, (_, _) => Task.CompletedTask, ct: TestContext.Current.CancellationToken);

    static async Task RunUntilRegistered(StateDirectory state, RegistrationServer server, string? machineName)
    {
        using var stop = new CancellationTokenSource();
        await PRFactoryHeartbeat.RunAsync(state, stop.Token, () => server.Handler(),
            (_, _) => { stop.Cancel(); return Task.CompletedTask; }, machineName: machineName);
    }

    static void Write(TempStateDir dir, string content) =>
        PRFactoryConnection.WritePrivate(dir.File(IdentityName), Encoding.UTF8.GetBytes(content));

    static string Saved(TempStateDir dir) =>
        File.Exists(dir.File(IdentityName)) ? Property(File.ReadAllText(dir.File(IdentityName)), "fingerprint") : "(no identity file)";

    static string Property(string json, string name) => JsonElement.Parse(json).GetProperty(name).GetString()!;

    static string[] Snapshot(TempStateDir dir) =>
        [.. Directory.GetFiles(dir.Path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => file + " " + Convert.ToBase64String(File.ReadAllBytes(file)))];

    static async Task<(int Exit, string Output, string Error)> Atf(string? input, params string[] args)
    {
        var start = new ProcessStartInfo(SpikeRig.Binary)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) { start.ArgumentList.Add(arg); }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.StandardInput.WriteAsync(input ?? "");
        process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await process.WaitForExitAsync(deadline.Token);
        return (process.ExitCode, await output, await error);
    }

    /// <summary>One machine for each fingerprint; a known fingerprint keeps its ID and gets the new name.</summary>
    sealed class RegistrationServer
    {
        public Dictionary<string, (Guid Id, string Name)> Machines { get; } = [];
        public List<string> Bodies { get; } = [];
        public int Requests { get; private set; }

        public Guid Add(string fingerprint, string name)
        {
            var id = Machines.Count == 0 ? ChainHarness.Machine : Guid.NewGuid();
            Machines.Add(fingerprint, (id, name));
            return id;
        }

        public Fake Handler() => new(request =>
        {
            Requests++;
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/worker/capabilities") { return new(HttpStatusCode.NotFound); }
            if (path.EndsWith("/heartbeat", StringComparison.Ordinal)) { return new(HttpStatusCode.NoContent); }
            Assert.Equal("/api/worker/machines/register", path);
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Bodies.Add(body);
            var fingerprint = Property(body, "machineFingerprint");
            var name = Property(body, "machineName");
            var id = Machines.TryGetValue(fingerprint, out var known) ? known.Id : Add(fingerprint, name);
            Machines[fingerprint] = (id, name);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"machineId\":\"{id:D}\",\"heartbeatIntervalSeconds\":30}}", Encoding.UTF8, "application/json")
            };
        });
    }

    /// <summary>A device link that the person approves at once.</summary>
    sealed class DeviceLink : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var body = request.RequestUri!.AbsolutePath == "/api/device-link/code"
                ? """{"device_code":"d","user_code":"WDJB-MJHT","verification_uri":"https://example.test/link","verification_uri_complete":"https://example.test/link?code=x","expires_in":600,"interval":5}"""
                : """{"access_token":"fake-linked-token","tenant_name":"Acme","approved_by":"tester"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    internal sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(reply(request));
    }
}
