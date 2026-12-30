using System.Diagnostics;
using System.Net;
using System.Text;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class ConnectorTests
{
    [Theory]
    [InlineData("tenant-wide", null, 0)]
    [InlineData("tenant-wide", "false", 64)]
    [InlineData("repository", null, 64)]
    public void Scratch_only_connection_requires_declared_tenant_scope_and_enabled_repo_less(string scope, string? enabled, int exitCode)
    {
        using var dir = new TempStateDir();
        var state = StateDirectory.Open(dir.Path);
        var options = new Dictionary<string, string> { ["url"] = "https://example.test", ["token-scope"] = scope };
        if (enabled is not null) { options["repo-less"] = enabled; }
        Assert.Equal(exitCode, PRFactoryConnection.Run(state, "connect", options, [], new StringReader("fake-token")));
        if (exitCode == 0)
        {
            var settings = PRFactoryConnection.LoadSettings(state)!;
            Assert.True(settings.TenantWideToken);
            Assert.True(settings.RepoLess);
            Assert.Empty(settings.Repositories);
        }
        else { Assert.Null(PRFactoryConnection.LoadSettings(state)); }
    }

    [Fact]
    public async Task Disabled_by_default_makes_no_http_request()
    {
        using var dir = new TempStateDir();
        var state = StateDirectory.Open(dir.Path);
        using var stop = new CancellationTokenSource();
        var created = 0;
        await PRFactoryHeartbeat.RunAsync(state, stop.Token,
            () => { created++; return new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)); },
            (_, _) => { stop.Cancel(); return Task.CompletedTask; });
        Assert.Equal(0, created);
        Assert.Null(PRFactoryConnection.LoadSettings(state));
    }

    [Fact]
    public async Task Rejected_token_stops_registration_until_explicit_reconnect()
    {
        using var dir = new TempStateDir();
        var state = Connected(dir);
        using var stop = new CancellationTokenSource();
        var calls = 0;
        await PRFactoryHeartbeat.RunAsync(state, stop.Token,
            () => new FakeHandler(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.Unauthorized); }),
            (_, _) =>
            {
                if (PRFactoryConnection.IsRejected(state))
                {
                    stop.Cancel();
                }
                return Task.CompletedTask;
            });
        Assert.Equal(1, calls);
        Assert.True(PRFactoryConnection.IsRejected(state));
        Assert.NotNull(PRFactoryConnection.LoadSettings(state));
    }

    [Fact]
    public async Task Database_failure_while_suspending_does_not_end_the_connector_loop()
    {
        using var dir = new TempStateDir();
        var state = Connected(dir);
        using var stop = new CancellationTokenSource();
        var suspends = 0;
        var logs = new List<string>();
        await PRFactoryHeartbeat.RunAsync(state, stop.Token,
            () => new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
            (_, _) => Task.CompletedTask, logs.Add,
            onUnavailable: _ =>
            {
                if (++suspends == 2) { stop.Cancel(); }
                throw new AgentTeamForge.DAL.Sqlite.StorageException(AgentTeamForge.DAL.Sqlite.StorageFailure.Unavailable, "cannot open");
            });
        Assert.Equal(2, suspends);
        Assert.Contains(logs, l => l.Contains("/api/worker/machines/register", StringComparison.Ordinal) && l.Contains("503", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Heartbeat_failures_back_off_without_new_registration()
    {
        using var dir = new TempStateDir();
        var state = Connected(dir);
        using var stop = new CancellationTokenSource();
        var registrationCount = 0;
        var heartbeatCount = 0;
        var delays = new List<TimeSpan>();
        var clock = new ManualTimeProvider();
        await PRFactoryHeartbeat.RunAsync(state, stop.Token,
            () => new FakeHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/capabilities", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                if (request.RequestUri!.AbsolutePath.EndsWith("/register", StringComparison.Ordinal))
                {
                    registrationCount++;
                    var capabilities = System.Text.Json.JsonElement.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())
                        .GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()!).ToArray();
                    Assert.Equal(["authority-disposition-v1", "remote-publication-v1", "workspace-continuity-v1", "blob-attachments-v1", "base-branch-v1", "message-interrupt-v1"], capabilities);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"machineId\":\"8ad6f5c0-a4f0-42dc-8c29-59677ea37949\",\"heartbeatIntervalSeconds\":1}", Encoding.UTF8, "application/json")
                    };
                }
                heartbeatCount++;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }),
            (span, _) =>
            {
                delays.Add(span);
                clock.Advance(span);
                if (heartbeatCount == 2)
                {
                    stop.Cancel();
                }
                return Task.CompletedTask;
            }, clock: clock);
        Assert.Equal(1, registrationCount);
        Assert.Equal(2, heartbeatCount);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], delays);
    }

    [Fact]
    public async Task Active_work_takes_new_work_only_in_the_first_tick_after_a_heartbeat()
    {
        using var dir = new TempStateDir();
        var state = Connected(dir);
        using var stop = new CancellationTokenSource();
        var waited = TimeSpan.Zero;
        var intakes = new List<bool>();
        var clock = new ManualTimeProvider();
        await PRFactoryHeartbeat.RunAsync(state, stop.Token,
            () => new FakeHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/capabilities", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"machineId\":\"8ad6f5c0-a4f0-42dc-8c29-59677ea37949\",\"heartbeatIntervalSeconds\":15}", Encoding.UTF8, "application/json")
                }),
            (span, _) =>
            {
                waited += span;
                clock.Advance(span);
                if (waited >= TimeSpan.FromSeconds(30)) { stop.Cancel(); }
                return Task.CompletedTask;
            },
            onConnected: (_, _, _, intake, _) =>
            {
                intakes.Add(intake);
                return Task.CompletedTask;
            },
            activeWork: () => true, clock: clock);
        // Two heartbeats of 15 s with 8 ticks each.
        Assert.Equal(Enumerable.Range(0, 16).Select(i => i % 8 == 0), intakes);
    }

    [Fact]
    public async Task Capability_outage_allows_legacy_registration_but_not_cached_gating()
    {
        var clock = new ManualClock();
        var capabilityCalls = 0;
        var registrations = new List<(string Version, string[] Capabilities)>();
        using var http = PRFactoryClient.CreateHttpClient("https://example.test", "token", new FakeHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/worker/capabilities")
            {
                capabilityCalls++;
                return capabilityCalls <= 2 ? new(HttpStatusCode.ServiceUnavailable)
                    : new(HttpStatusCode.OK) { Content = new StringContent("{\"capabilities\":[\"base-wip-v1\"]}") };
            }
            using var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            registrations.Add((body.RootElement.GetProperty("workerVersion").GetString()!,
                [.. body.RootElement.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()!)]));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"machineId\":\"8ad6f5c0-a4f0-42dc-8c29-59677ea37949\",\"heartbeatIntervalSeconds\":30}")
            };
        }));
        var client = new PRFactoryClient(http, clock);
        await client.RegisterMachineAsync("test-host", "test-host:test-user", TestContext.Current.CancellationToken);
        Assert.Equal("1.0.0", registrations[0].Version);
        Assert.DoesNotContain("base-wip-v1", registrations[0].Capabilities);
        // An outage is not a legacy server: runtime gating retries instead of caching "unsupported".
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SupportsBaseWipAsync(TestContext.Current.CancellationToken));
        Assert.True(await client.SupportsBaseWipAsync(TestContext.Current.CancellationToken));
        await client.RegisterMachineAsync("test-host", "test-host:test-user", TestContext.Current.CancellationToken);
        Assert.Contains("base-wip-v1", registrations[1].Capabilities);
        Assert.Equal(3, capabilityCalls);
        clock.Advance(TimeSpan.FromSeconds(16));
        Assert.True(await client.SupportsBaseWipAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, capabilityCalls);
    }

    [Theory]
    [InlineData("multi-repo-v1", "1.1.0")]
    [InlineData("base-wip-v1", "1.0.0")]
    public async Task Base_conflict_sends_the_worker_version_for_the_server(string capability, string version)
    {
        string? query = null;
        using var http = PRFactoryClient.CreateHttpClient("https://example.test", "token", new FakeHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/worker/capabilities")
            {
                return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"capabilities\":[\"{capability}\"]}}") };
            }
            query = request.RequestUri.Query;
            return new(HttpStatusCode.OK);
        }));
        await new PRFactoryClient(http).ReportBaseConflictAsync(Guid.NewGuid(),
            new([Guid.NewGuid()], ["base.txt"], Guid.NewGuid()), TestContext.Current.CancellationToken);
        Assert.Equal($"?workerVersion={version}", query);
    }

    [Fact]
    public async Task Handover_poll_is_capability_gated_and_uses_acceptance_identity()
    {
        var id = Guid.NewGuid();
        var machine = Guid.NewGuid();
        var capabilityCalls = 0;
        var handoverCalls = 0;
        using var http = PRFactoryClient.CreateHttpClient("https://example.test", "token", new FakeHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/worker/capabilities")
            {
                capabilityCalls++;
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"capabilities\":[\"base-wip-v1\"]}") };
            }
            handoverCalls++;
            Assert.Equal($"/api/worker/work-items/{id:D}/handover-request", request.RequestUri.AbsolutePath);
            Assert.Contains($"machineId={machine:D}", request.RequestUri.Query);
            Assert.Contains("atfJobId=atf%3Ajob", request.RequestUri.Query);
            return handoverCalls == 1 ? new(HttpStatusCode.NoContent)
                : new(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"requestId\":\"handover-1\",\"reason\":\"move\",\"requestedAt\":\"2026-09-28T00:00:00Z\"}")
                };
        }));
        var client = new PRFactoryClient(http);
        Assert.Null(await client.GetHandoverRequestAsync(id, machine, "atf:job", TestContext.Current.CancellationToken));
        var request = await client.GetHandoverRequestAsync(id, machine, "atf:job", TestContext.Current.CancellationToken);
        Assert.Equal("handover-1", request?.RequestId);
        Assert.Equal(1, capabilityCalls);
        Assert.Equal(2, handoverCalls);
    }

    [Fact]
    public void Token_file_is_owner_only_and_unsafe_modes_are_rejected()
    {
        using var dir = new TempStateDir();
        var state = Connected(dir);
        var tokenPath = dir.File("prfactory.token");
        if (!OperatingSystem.IsWindows()) { Assert.Equal(StateDirectory.PrivateFile, File.GetUnixFileMode(tokenPath)); }
        Assert.Equal("test-worker-token", PRFactoryConnection.ReadToken(state));
        if (OperatingSystem.IsWindows())
        {
            // S-1-1-0 is Everyone. Windows protects the file with its ACL instead of a mode.
            using var icacls = Process.Start(new ProcessStartInfo("icacls", [tokenPath, "/grant", "*S-1-1-0:R"])
            { RedirectStandardOutput = true })!;
            icacls.StandardOutput.ReadToEnd();
            icacls.WaitForExit();
            Assert.Equal(0, icacls.ExitCode);
        }
        else { File.SetUnixFileMode(tokenPath, StateDirectory.PrivateFile | UnixFileMode.GroupRead); }
        Assert.Equal("private_file_unsafe", Assert.Throws<StateDirectoryException>(() => PRFactoryConnection.ReadToken(state)).Code);
    }

    [Fact]
    public void Reconnect_keeps_the_mappings_and_options_that_are_not_given_again()
    {
        using var dir = new TempStateDir();
        var state = StateDirectory.Open(dir.Path);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var other = Directory.CreateDirectory(dir.File("other")).FullName;
        int Reconnect(Dictionary<string, string> options, params string[] args) =>
            PRFactoryConnection.Run(state, "connect", options, args, new StringReader("token"));
        Assert.Equal(0, Reconnect(new() { ["url"] = "https://example.test", ["token-scope"] = "tenant-wide", ["repo-less"] = "false", ["github-user"] = "alice" },
            "--repo", $"{first:D}={dir.Path}", "--external", $"{first:D}:reviewer"));

        Assert.Equal(0, Reconnect([], "--repo", $"{second:D}={dir.Path}"));
        var settings = PRFactoryConnection.LoadSettings(state)!;
        Assert.Equal(("https://example.test", true, false, "alice"), (settings.Url, settings.TenantWideToken, settings.RepoLess, settings.GitHubUser));
        Assert.Equal([first, second], settings.Repositories.Select(r => r.Id));
        Assert.Equal(["reviewer"], settings.Repositories[0].ExternalMembers!);

        // A repository given again is changed, not duplicated.
        Assert.Equal(0, Reconnect([], "--repo", $"{first:D}={other}", "--external", $"{first:D}:tester"));
        var moved = PRFactoryConnection.LoadSettings(state)!.Repositories.Single(r => r.Id == first);
        Assert.Equal(other, moved.Directory);
        Assert.Equal(["tester"], moved.ExternalMembers!);

        // Repository IDs belong to one server.
        Assert.Equal(0, Reconnect(new() { ["url"] = "https://second.test" }, "--repo", $"{second:D}={dir.Path}"));
        Assert.Equal(second, Assert.Single(PRFactoryConnection.LoadSettings(state)!.Repositories).Id);
        Assert.Null(PRFactoryConnection.LoadSettings(state)!.GitHubUser);
    }

    [Fact]
    public void Token_is_refused_on_the_command_line()
    {
        using var dir = new TempStateDir();
        var state = StateDirectory.Open(dir.Path);
        var options = new Dictionary<string, string> { ["url"] = "https://example.test", ["token"] = "argv-token" };
        Assert.Equal(64, PRFactoryConnection.Run(state, "connect", options,
            ["--repo", $"{Guid.NewGuid():D}={dir.Path}"], new StringReader("stdin-token\n")));
        Assert.False(File.Exists(dir.File("prfactory.token")));
        Assert.Null(PRFactoryConnection.LoadSettings(state));
    }

    [Fact]
    public async Task Rejection_of_a_replaced_token_does_not_mark_the_new_token()
    {
        using var dir = new TempStateDir();
        var state = Connected(dir);
        using var stop = new CancellationTokenSource();
        var tokens = new List<string>();
        await PRFactoryHeartbeat.RunAsync(state, stop.Token,
            () => new FakeHandler(request =>
            {
                tokens.Add(request.Headers.Authorization!.Parameter!);
                if (tokens.Count == 1)
                {
                    Connect(state, dir, "new-worker-token"); // Reconnect lands while the old request is in flight.
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }
                stop.Cancel();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"machineId\":\"8ad6f5c0-a4f0-42dc-8c29-59677ea37949\",\"heartbeatIntervalSeconds\":1}", Encoding.UTF8, "application/json")
                };
            }),
            (_, _) => Task.CompletedTask);
        Assert.Equal(["test-worker-token", "new-worker-token"], tokens);
        Assert.False(PRFactoryConnection.IsRejected(state));
    }

    static StateDirectory Connected(TempStateDir dir)
    {
        var state = StateDirectory.Open(dir.Path);
        Connect(state, dir, "test-worker-token");
        Assert.Equal(dir.Path, Assert.Single(PRFactoryConnection.LoadSettings(state)!.Repositories).Directory);
        return state;
    }

    static void Connect(StateDirectory state, TempStateDir dir, string token)
    {
        var options = new Dictionary<string, string> { ["url"] = "https://example.test" };
        Assert.Equal(0, PRFactoryConnection.Run(state, "connect", options,
            ["--repo", $"{Guid.NewGuid():D}={dir.Path}"], new StringReader(token + "\n")));
    }

    sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }

    sealed class ManualClock : TimeProvider
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan span) => now += span;
    }
}
