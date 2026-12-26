using System.Net.Http.Headers;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.Jobs;
using AgentTeamForge.Host.Features.WebConsole;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

/// <summary>The Pi model list with a slow, failing or empty CLI, replaced by a shell script.</summary>
public sealed class PiModelCatalogTests : IDisposable
{
    static readonly string[] Both = [IpcProtocol.JobCapabilities, IpcProtocol.TierSettingsGet];
    static readonly TimeSpan NoWait = TimeSpan.FromSeconds(5);
    static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    const string Opus = "anthropic/claude-opus-5-6";
    const string Luna = "openai-codex/gpt-6-luna";

    readonly TempStateDir _dir = new();
    readonly FakeCli _pi;
    readonly FakeCli _codex;
    readonly FakeCli _cursor;

    public PiModelCatalogTests()
    {
        _pi = new(_dir, "pi");
        _codex = new(_dir, "codex");
        _cursor = new(_dir, "cursor");
    }

    public void Dispose()
    {
        _pi.Release();
        _codex.Release();
        _cursor.Release();
        _dir.Dispose();
    }

    // T01
    [Fact]
    public async Task Slow_pi_beyond_the_shared_limit_fills_the_catalog_when_warm_ends()
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Answer("sleep 1\n" + Rows(Opus, Luna));
        var discovery = Discovery(shared: TimeSpan.FromMilliseconds(200), pi: TimeSpan.FromSeconds(10));

        await Warm(discovery);

        Assert.Equal([Opus, Luna], discovery.CachedModels("pi"));
        Assert.Equal(1, _pi.Starts);
    }

    // T02
    [Fact]
    public async Task Finished_read_is_visible_in_settings_and_list_backends_without_a_submit()
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Answer("sleep 1\n" + Rows(Opus, Luna));
        var discovery = Discovery(shared: TimeSpan.FromMilliseconds(200), pi: TimeSpan.FromSeconds(10));
        using var f = new JobFixture();
        var endpoint = Endpoint(f, discovery, "pi");

        await Warm(discovery);

        foreach (var op in Both) { Assert.Equal([Opus, Luna], Pi(endpoint, op).Models); }
        Assert.Empty(Jobs(f));
    }

    // T03
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pi_read_is_stopped_at_its_limit_and_reported_as_failed(bool childKeepsOutputOpen)
    {
        if (OperatingSystem.IsWindows()) { return; }
        Assert.Equal(TimeSpan.FromSeconds(60), new BackendModelDiscovery().TimeoutFor("pi"));
        var pid = _dir.File("pid");
        _pi.Answer(childKeepsOutputOpen ? "sleep 20 &" : $"echo $$ > '{pid}'\nexec sleep 20");
        var discovery = Discovery(pi: TimeSpan.FromSeconds(1));

        await Warm(discovery).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var status = discovery.Snapshot("pi").Status;
        Assert.Equal("failed", status?.State);
        Assert.Matches(@"\b1\b", status!.Message);
        if (!childKeepsOutputOpen)
        {
            var process = int.Parse(File.ReadAllText(pid).Trim());
            await Bounded.Until(() => !Directory.Exists("/proc/" + process), "Pi exit", NoWait);
        }
    }

    // T04
    [Fact]
    public async Task Submit_during_the_first_read_is_accepted_unchecked_without_waiting()
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Hold(Rows(Opus));
        var discovery = Discovery();
        using var f = new JobFixture();
        var endpoint = Endpoint(f, discovery, "pi");
        var accept = Accept(f, discovery);
        _ = discovery.Warm(["pi"]);
        await Bounded.Until(() => _pi.Starts == 1, "Pi start");

        var named = await Submit(accept, "named", "pi", "vendor/unknown");
        var tier = await Submit(accept, "tier", "pi", "high");

        Assert.Equal(("accepted", "vendor/unknown"), (named.Outcome, named.Job!.Model));
        var builtIn = ModelSelection.Resolve("pi", "high", null, _ => []);
        Assert.Equal(("accepted", builtIn.Model, builtIn.Effort), (tier.Outcome, tier.Job!.Model, tier.Job.Effort));
        foreach (var op in Both) { Assert.Equal("reading", Pi(endpoint, op).State); }
        Assert.Equal(2, Jobs(f).Count);
        Assert.Equal(1, _pi.Starts);
    }

    // T05
    [Fact]
    public async Task Old_list_resolves_at_once_and_refreshes_in_the_background()
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Answer(Rows(Opus, Luna));
        var discovery = Discovery(ttl: TimeSpan.FromSeconds(1));
        await Warm(discovery);
        using var f = new JobFixture();
        using var overrides = new TempStateDir();
        new TierMap(overrides.Path, _ => []).Change("pi", "high", "vendor/gone", "low");
        var accept = Accept(f, discovery, new TierMap(overrides.Path, discovery.CachedModels));
        await Task.Delay(1100, TestContext.Current.CancellationToken);
        _pi.Hold(Rows("vendor/new"));

        var listed = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Submit(accept, "listed" + i, "pi", Opus)));
        var raw = await Submit(accept, "raw", "pi", "vendor/not-listed");
        var tier = await Submit(accept, "tier", "pi", "high");

        Assert.All(listed, result => Assert.Equal(Opus, result.Job!.Model));
        Assert.Null(raw.Job!.Model);
        Assert.Null(tier.Job);
        Assert.Contains("vendor/gone", tier.Error, StringComparison.Ordinal);
        Assert.Equal(11, Jobs(f).Count);
        await Bounded.Until(() => _pi.Starts == 2, "second Pi start");

        _pi.Release();
        await Bounded.Until(() => discovery.CachedModels("pi").Contains("vendor/new"), "new list");
        Assert.Equal(["vendor/new"], discovery.CachedModels("pi"));
        Assert.Equal(2, _pi.Starts);
    }

    // T06
    [Theory]
    [InlineData("exit 1")]
    [InlineData("exec sleep 20")]
    [InlineData("echo 'Authentication required'")]
    [InlineData("true")]
    [InlineData("echo 'No models could be loaded because authentication failed'")]
    [InlineData("echo 'No models available. Authentication failed'")]
    [InlineData("printf 'No models available.\\nAuthentication failed\\n'")]
    [InlineData("printf 'provider model context\\nAuthentication required\\n'")]
    [InlineData("printf 'provider model context\\nAuthentication token expired\\n'")]
    [InlineData("printf 'provider model context\\nanthropic claude-opus-5-6 1M\\nAuthentication required\\n'")]
    public async Task Failed_or_timed_out_refresh_keeps_the_last_list_everywhere(string failure)
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Answer(Rows(Opus, Luna));
        var discovery = Discovery(pi: TimeSpan.FromSeconds(1), ttl: TimeSpan.FromMilliseconds(100), retry: TimeSpan.FromHours(1));
        await Warm(discovery);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        using var f = new JobFixture();
        var endpoint = Endpoint(f, discovery, "pi");
        var accept = Accept(f, discovery);
        _pi.Answer(failure);

        await Warm(discovery);

        foreach (var op in Both)
        {
            var pi = Pi(endpoint, op);
            Assert.Equal([Opus, Luna], pi.Models);
            Assert.Equal("failed", pi.State);
        }
        Assert.Equal(Opus, (await Submit(accept, "listed", "pi", Opus)).Job!.Model);
        Assert.Null((await Submit(accept, "raw", "pi", "vendor/not-listed")).Job!.Model);
    }

    // T07
    [Fact]
    public async Task Submit_retries_a_failed_read_only_after_the_retry_interval()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var f = new JobFixture();

        _pi.Answer("exit 1");
        var patient = Discovery(retry: TimeSpan.FromHours(1));
        await Warm(patient);
        await Submit(Accept(f, patient), "early", "pi", Opus);
        Assert.Equal(1, _pi.Starts);

        var discovery = Discovery(retry: TimeSpan.FromMilliseconds(200));
        await Warm(discovery);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        _pi.Hold(Rows(Opus));
        await Submit(Accept(f, discovery), "due", "pi", Luna);
        await Bounded.Until(() => _pi.Starts == 3, "retry");
        _pi.Release();
        await Bounded.Until(() => discovery.CachedModels("pi").Count == 1, "retried list");
        Assert.Equal([Opus], discovery.CachedModels("pi"));
        Assert.Equal(3, _pi.Starts);

        // The interval counts from the start of the failed read, not from its end.
        _pi.Answer("sleep 0.4\nexit 1");
        var slow = Discovery(retry: TimeSpan.FromMilliseconds(200));
        await Warm(slow);
        await Submit(Accept(f, slow), "slow", "pi", Opus);
        await Bounded.Until(() => _pi.Starts == 5, "immediate retry", NoWait);
    }

    // T08
    [Fact]
    public async Task Successful_read_replaces_the_list_even_when_empty()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var shortLife = TimeSpan.FromMilliseconds(100);
        _pi.Answer(Rows("vendor/a"));
        var discovery = Discovery(ttl: shortLife, retry: shortLife);
        await Warm(discovery);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        _pi.Answer(Rows("vendor/b"));
        await Warm(discovery);
        Assert.Equal(["vendor/b"], discovery.CachedModels("pi"));
        await Task.Delay(200, TestContext.Current.CancellationToken);

        _pi.Answer(NoModels);
        await Warm(discovery);
        Assert.Empty(discovery.CachedModels("pi"));
        Assert.Equal("empty", discovery.Snapshot("pi").Status?.State);
        using var f = new JobFixture();
        Assert.Equal("vendor/raw", (await Submit(Accept(f, discovery), "raw", "pi", "vendor/raw")).Job!.Model);
    }

    // T10
    [Theory]
    [InlineData("missing")]
    [InlineData("slow")]
    [InlineData("error")]
    public async Task List_backends_reports_the_same_reason_as_settings(string failure)
    {
        if (OperatingSystem.IsWindows()) { return; }
        _codex.Answer(CodexList("gpt-6-sol"));
        _pi.Answer(failure == "slow" ? "exec sleep 20" : "echo boom >&2\nexit 3");
        var discovery = Discovery(pi: TimeSpan.FromSeconds(1), piPath: failure == "missing" ? _dir.File("absent") : null);
        await discovery.Warm(["pi", "codex"]);
        using var f = new JobFixture();
        var endpoint = Endpoint(f, discovery, "pi", "codex");

        var (request, rejection) = JobsMcpBridge.Map("list_backends", new Dictionary<string, JsonElement>(), testProfile: false);
        Assert.Null(rejection);
        var mcp = Json(endpoint.Handle(request!).ForMcp());
        var token = WebConsoleServer.NewToken();
        await using var console = await WebConsoleServer.StartAsync(0, token, (r, _) => Task.FromResult(endpoint.Handle(r)));
        using var http = new HttpClient();
        var config = await Get(http, console.Url + "api/config", token);
        var tiers = await Get(http, console.Url + "api/settings/tiers", token);

        var expected = mcp.GetProperty("model_catalog_status").GetProperty("pi");
        Assert.Equal(["state", "message"], expected.EnumerateObject().Select(p => p.Name));
        Assert.Equal("failed", expected.GetProperty("state").GetString());
        foreach (var body in new[] { mcp, config, tiers })
        {
            var status = body.GetProperty("model_catalog_status");
            Assert.Equal(["pi"], status.EnumerateObject().Select(p => p.Name));
            Assert.Equal(expected.GetRawText(), status.GetProperty("pi").GetRawText());
            Assert.Equal(["gpt-6-sol"], body.GetProperty("model_catalog").GetProperty("codex").EnumerateArray().Select(m => m.GetString()));
        }
        var withoutPi = Endpoint(f, discovery, "codex");
        foreach (var op in Both) { Assert.False(Json(withoutPi.Handle(new IpcRequest { Op = op })).TryGetProperty("model_catalog_status", out _)); }
    }

    // T11
    [Fact]
    public async Task Failed_refresh_returns_models_and_an_out_of_date_reason()
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Answer(Rows(Opus));
        var discovery = Discovery(ttl: TimeSpan.FromMilliseconds(100), retry: TimeSpan.FromHours(1));
        await Warm(discovery);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        _pi.Answer("exit 1");
        await Warm(discovery);
        using var f = new JobFixture();

        var first = Discovery(retry: TimeSpan.FromHours(1));
        await Warm(first);
        foreach (var op in Both)
        {
            var none = Pi(Endpoint(f, first, "pi"), op);
            Assert.Empty(none.Models);
            Assert.Equal("failed", none.State);
            Assert.Matches(@"\b1\b", none.Message);

            var old = Pi(Endpoint(f, discovery, "pi"), op);
            Assert.Equal([Opus], old.Models);
            Assert.Equal("failed", old.State);
            // The same reason, plus the note that the list is old.
            Assert.StartsWith(none.Message!, old.Message, StringComparison.Ordinal);
            Assert.True(old.Message!.Length > none.Message!.Length);
        }
    }

    // T12
    [Fact]
    public async Task Successful_read_clears_the_reason()
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Answer("exit 1");
        var discovery = Discovery(retry: TimeSpan.FromMilliseconds(200));
        await Warm(discovery);
        using var f = new JobFixture();
        var endpoint = Endpoint(f, discovery, "pi");
        foreach (var op in Both) { Assert.Equal("failed", Pi(endpoint, op).State); }

        await Task.Delay(300, TestContext.Current.CancellationToken);
        _pi.Hold(Rows(Opus));
        _ = discovery.Warm(["pi"]);
        await Bounded.Until(() => _pi.Starts == 2, "second Pi start");
        foreach (var op in Both) { Assert.Equal("failed", Pi(endpoint, op).State); }

        _pi.Release();
        await Bounded.Until(() => discovery.CachedModels("pi").Count == 1, "new list");
        foreach (var op in Both)
        {
            Assert.Equal([Opus], Pi(endpoint, op).Models);
            Assert.False(Json(endpoint.Handle(new IpcRequest { Op = op })).TryGetProperty("model_catalog_status", out _));
        }
    }

    // T13
    [Fact]
    public async Task No_models_is_reported_as_empty_not_failed()
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Answer(NoModels);
        var discovery = Discovery();
        await Warm(discovery);
        using var f = new JobFixture();

        foreach (var op in Both)
        {
            var pi = Pi(Endpoint(f, discovery, "pi"), op);
            Assert.Empty(pi.Models);
            Assert.Equal("empty", pi.State);
            Assert.NotEmpty(pi.Message!);
        }
    }

    // Pi's full answer with its login help, and a table without rows.
    [Theory]
    [InlineData("printf '%s\\n' 'No models available. Use /login to log into a provider via OAuth or API key. See:' '  /opt/pi docs/providers.md' '  /opt/pi docs/models.md'")]
    [InlineData("echo 'No models available.'")]
    [InlineData("echo 'provider  model  context  max-out  thinking  images'")]
    public async Task Documented_empty_answers_are_empty_not_failed(string answer)
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Answer(answer);
        var discovery = Discovery();

        await Warm(discovery);

        Assert.Empty(discovery.CachedModels("pi"));
        Assert.Equal("empty", discovery.Snapshot("pi").Status?.State);
    }

    // T15
    [Fact]
    public async Task Pi_tier_is_saved_while_the_first_read_is_running()
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Hold(Rows(Opus));
        var discovery = Discovery();
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var endpoint = Endpoint(f, discovery, new TierMap(state.Path, discovery.CachedModels), "pi");
        _ = discovery.Warm(["pi"]);
        await Bounded.Until(() => _pi.Starts == 1, "Pi start");

        var saved = await Task.Run(() => endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.TierSettingsPut,
            Backend = "pi",
            Tier = "high",
            Model = "vendor/mine",
            Effort = "high",
        })).WaitAsync(NoWait, TestContext.Current.CancellationToken);

        Assert.True(saved.Ok, saved.ErrorDetail);
        Assert.Equal(("vendor/mine", "high"), new TierMap(state.Path, _ => []).Override("pi", "high"));
    }

    // T16
    [Fact]
    public async Task Codex_and_cursor_keep_their_limit_and_blocking_submit()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var defaults = new BackendModelDiscovery();
        foreach (var backend in new[] { "codex", "cursor", "antigravity" })
        {
            Assert.Equal(TimeSpan.FromSeconds(20), defaults.TimeoutFor(backend));
        }
        _codex.Hold(CodexList("gpt-6-sol"));
        _cursor.Hold("echo cursor-model");
        var discovery = Discovery(pi: TimeSpan.FromSeconds(45));
        using var f = new JobFixture();
        var accept = Accept(f, discovery);

        var codex = Task.Run(() => accept.Execute(Request("codex", "codex", "gpt-6-sol")));
        var cursor = Task.Run(() => accept.Execute(Request("cursor", "cursor", "cursor-model")));
        await Bounded.Until(() => _codex.Starts == 1 && _cursor.Starts == 1, "lookups");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(codex.IsCompleted || cursor.IsCompleted);
        _codex.Release();
        _cursor.Release();
        Assert.Equal("accepted", (await codex).Outcome);
        Assert.Equal("accepted", (await cursor).Outcome);

        _codex.Answer("exec sleep 20");
        var impatient = Discovery(shared: TimeSpan.FromMilliseconds(200), pi: TimeSpan.FromSeconds(45));
        var models = await Task.Run(() => impatient.GetModels("codex")).WaitAsync(NoWait, TestContext.Current.CancellationToken);
        Assert.Equal(UnreadableModelCollection.NoAnswer, Assert.IsType<UnreadableModelCollection>(models).Reason);
    }

    // T17
    [Fact]
    public async Task Other_backends_do_not_wait_for_a_running_pi_read()
    {
        if (OperatingSystem.IsWindows()) { return; }
        _pi.Hold(Rows(Opus));
        _codex.Answer(CodexList("gpt-6-sol"));
        _cursor.Answer("echo cursor-model");
        var discovery = Discovery();
        using var f = new JobFixture();
        var accept = Accept(f, discovery);
        var reading = discovery.Warm(["pi"]);
        await Bounded.Until(() => _pi.Starts == 1, "Pi start");

        foreach (var (backend, model) in new[] { ("codex", "gpt-6-sol"), ("cursor", "cursor-model"), ("claude", "opus"), ("droid", "droid-model") })
        {
            Assert.Equal("accepted", (await Submit(accept, backend, backend, model)).Outcome);
        }

        Assert.Equal(4, Jobs(f).Count);
        Assert.False(reading.IsCompleted);
    }

    // T19
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rows_and_status_stay_consistent_when_a_refresh_ends(bool newModels)
    {
        if (OperatingSystem.IsWindows()) { return; }
        var life = TimeSpan.FromMilliseconds(300);
        _pi.Answer(Rows(Opus));
        var discovery = Discovery(ttl: life, retry: life);
        await Warm(discovery);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        _pi.Answer("exit 1");
        await Warm(discovery);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        _pi.Hold(newModels ? Rows(Luna) : NoModels);
        using var f = new JobFixture();
        var endpoint = Endpoint(f, discovery, "pi");

        var oldMessage = Pi(endpoint, Both[0]).Message;
        foreach (var op in Both)
        {
            var before = Pi(endpoint, op);
            Assert.Equal([Opus], before.Models);
            Assert.Equal(("failed", oldMessage), (before.State, before.Message));
        }
        _pi.Release();
        var until = DateTime.UtcNow + Bounded.ScenarioDeadline;
        var done = 0;
        for (var i = 0; done != 3 && DateTime.UtcNow < until; i++)
        {
            var pi = Pi(endpoint, Both[i % 2]);
            var old = pi.Models is [Opus] && pi.State == "failed" && pi.Message == oldMessage;
            var fresh = newModels ? pi.Models is [Luna] && pi.State is null : pi.Models.Length == 0 && pi.State == "empty";
            Assert.True(old || fresh, $"mixed response: {string.Join(",", pi.Models)} {pi.State} {pi.Message}");
            if (fresh) { done |= 1 << (i % 2); }
        }
        Assert.Equal(3, done);
    }

    const string NoModels = "echo 'No models available. Use /login to log into a provider.'";

    static string Rows(params string[] models) =>
        "printf 'provider model context\\n" + string.Concat(models.Select(m => m.Replace('/', ' ') + " 1M\\n")) + "'";

    static string CodexList(string slug) =>
        "echo '{\"models\":[{\"slug\":\"" + slug + "\",\"supported_in_api\":true,\"visibility\":\"list\"}]}'";

    BackendModelDiscovery Discovery(TimeSpan? shared = null, TimeSpan? pi = null, TimeSpan? ttl = null, TimeSpan? retry = null, string? piPath = null) =>
        new(shared ?? Long, name => name switch { "pi" => piPath ?? _pi.Path, "codex" => _codex.Path, _ => _cursor.Path },
            ttl, retry, piTimeout: pi ?? Long);

    static Task Warm(BackendModelDiscovery discovery) => discovery.Warm(["pi"]);

    static AcceptJob Accept(JobFixture f, BackendModelDiscovery discovery, TierMap? tiers = null) =>
        new(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, ["codex", "pi", "cursor", "claude", "droid"],
            discovery.GetModels, tiers);

    static SubmitJobRequest Request(string key, string backend, string model) =>
        new(key, "task", null, false) { Backend = backend, Model = model };

    /// <summary>A submit that must not wait for a lookup.</summary>
    static Task<JobResult> Submit(AcceptJob accept, string key, string backend, string model) =>
        Task.Run(() => accept.Execute(Request(key, backend, model))).WaitAsync(NoWait, TestContext.Current.CancellationToken);

    static IReadOnlyList<JobSummary> Jobs(JobFixture f) => f.List().Execute(new ListJobsRequest { Limit = 50 }).Page!.Jobs;

    static JobsEndpoint Endpoint(JobFixture f, BackendModelDiscovery discovery, params string[] backends) =>
        Endpoint(f, discovery, tiers: null, backends);

    static JobsEndpoint Endpoint(JobFixture f, BackendModelDiscovery discovery, TierMap? tiers, params string[] backends)
    {
        var accept = f.Accept();
        tiers ??= new TierMap(Path.GetDirectoryName(f.DatabasePath)!, discovery.CachedModels);
        return new JobsEndpoint(accept, f.Get(), new FollowUpJob(f.Store, JobFixture.Operator, accept), f.List(),
            new StopJob(f.Store, JobFixture.Operator, _ => { }), DurabilityCheckpoints.None, () => { },
            configuredBackends: backends, tierMap: tiers, modelDiscovery: discovery);
    }

    static JsonElement Json(IpcResponse response) =>
        JsonElement.Parse(JsonSerializer.Serialize(response, IpcJson.Default.IpcResponse));

    static (string[] Models, string? State, string? Message) Pi(JobsEndpoint endpoint, string op)
    {
        var body = Json(endpoint.Handle(new IpcRequest { Op = op }));
        string[] models = [.. body.GetProperty("model_catalog").GetProperty("pi").EnumerateArray().Select(m => m.GetString()!)];
        return body.TryGetProperty("model_catalog_status", out var all) && all.TryGetProperty("pi", out var status)
            ? (models, status.GetProperty("state").GetString(), status.GetProperty("message").GetString())
            : (models, null, null);
    }

    static async Task<JsonElement> Get(HttpClient http, string url, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return JsonElement.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A CLI that counts its starts and runs the current body; a held body waits for <see cref="Release"/>.</summary>
    sealed class FakeCli
    {
        readonly string _body;
        readonly string _count;
        readonly string _release;

        public FakeCli(TempStateDir dir, string name)
        {
            Path = dir.File(name);
            _body = dir.File(name + ".body");
            _count = dir.File(name + ".count");
            _release = dir.File(name + ".release");
            if (OperatingSystem.IsWindows()) { return; }
            File.WriteAllText(Path, $"#!/bin/sh\nprintf x >> '{_count}'\n. '{_body}'\n");
            File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public string Path { get; }

        public int Starts => File.Exists(_count) ? (int)new FileInfo(_count).Length : 0;

        public void Answer(string body)
        {
            File.WriteAllText(_body + ".new", body + "\n");
            File.Move(_body + ".new", _body, overwrite: true);
        }

        public void Hold(string body)
        {
            File.Delete(_release);
            Answer($"while [ ! -f '{_release}' ]; do [ -f '{_body}' ] || exit 1; sleep 0.05; done\n{body}");
        }

        public void Release() => File.WriteAllText(_release, "");
    }
}
