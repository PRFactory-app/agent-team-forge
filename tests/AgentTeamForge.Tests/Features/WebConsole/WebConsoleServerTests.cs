using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Jint;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Host.Features.Setup;
using AgentTeamForge.Tests.Support;
using AgentTeamForge.Host.Features.WebConsole;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;

namespace AgentTeamForge.Tests.Features.WebConsole;

public sealed class WebConsoleServerTests : IAsyncLifetime
{
    readonly string _token = WebConsoleServer.NewToken();
    readonly List<IpcRequest> _forwarded = [];
    readonly HttpClient _http = new();
    WebConsoleServer _server = null!;

    Func<IpcRequest, Task<IpcResponse>> Daemon { get; set; } = r => Task.FromResult(new IpcResponse(true, Outcome: "fake", Job: new JobView("j1", "completed", "done", null, 1)));

    public async ValueTask InitializeAsync() =>
        _server = await WebConsoleServer.StartAsync(0, _token, (r, _) =>
        {
            lock (_forwarded)
            {
                _forwarded.Add(r);
            }

            return Daemon(r);
        });

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
    }

    HttpRequestMessage Api(HttpMethod method, string path, string? token = null, string? origin = null, string? json = null)
    {
        var request = new HttpRequestMessage(method, _server.Url + path.TrimStart('/'));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? _token);
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    string Origin => _server.Url.TrimEnd('/');

    HttpRequestMessage FollowUp(string json = """{"instruction":"next","idempotency_key":"k1"}""", string? origin = null, string? token = null) =>
        Api(HttpMethod.Post, "/api/jobs/j1/follow-up", token, origin ?? Origin, json);

    HttpRequestMessage Submit(WebSubmitBody body, string? token = null, string? origin = null) =>
        Api(HttpMethod.Post, "/api/jobs", token, origin ?? Origin,
            JsonSerializer.Serialize(body, WebConsoleJson.Default.WebSubmitBody));

    HttpRequestMessage Ticket(string leadId, WebJoinTicketBody body, string? token = null, string? origin = null) =>
        Api(HttpMethod.Post, $"/api/leads/{leadId}/join-ticket", token, origin ?? Origin,
            JsonSerializer.Serialize(body, WebConsoleJson.Default.WebJoinTicketBody));

    [Theory]
    [InlineData("needs_reconciliation", "interactive_delivery_not_confirmed", "ATF found no record of the task in the agent's session log (56623104 bytes, 54.0 MiB). ATF does not send the task again.", "unconfirmed")]
    [InlineData("failed", "backend_not_started", "agent_not_ready", "unconfirmed")]
    [InlineData("failed", "provider_policy_block", "Codex: blocked", "unconfirmed")]
    [InlineData("failed", "prompt_not_sent", "The prompt was not sent: interactive agent not ready before prompt delivery.", "not_sent")]
    [InlineData("failed", "prompt_not_sent", "The prompt was not sent: the agent waits for an answer in its tab. Answer it there, then send the follow-up again.", "not_sent")]
    [InlineData("failed", "prompt_not_sent", "The prompt was not sent: ATF could not close the old tab (close_failed), so it did not open a second tab for the session.", "not_sent")]
    [InlineData("failed", "agent_login_required", "The prompt was not sent: Claude may require login; run `claude` once in a terminal to log in.", "not_sent")]
    [InlineData("needs_reconciliation", "launch_failed", "The prompt was not sent: interactive agent launch is uncertain: lost the start", "not_sent")]
    public async Task Job_list_and_detail_carry_the_reason_code_and_the_result(string status, string code, string result, string delivery)
    {
        using var fixture = new JobFixture();
        var job = fixture.Submit("console");
        var claim = fixture.Store.BeginNextAttempt()!;
        var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        if (delivery == "not_sent") { fixture.Store.RecordPromptNotSent(run); }
        Assert.True(fixture.Store.EndUnsuccessfully(run, status, code, result));
        var accept = fixture.Accept();
        var endpoint = new JobsEndpoint(accept, fixture.Get(), new FollowUpJob(fixture.Store, JobFixture.Operator, accept),
            fixture.List(), new StopJob(fixture.Store, JobFixture.Operator, _ => { }), DurabilityCheckpoints.None, () => { });
        Daemon = request => Task.FromResult(endpoint.Handle(request));

        using var list = await _http.SendAsync(Api(HttpMethod.Get, "/api/jobs"), TestContext.Current.CancellationToken);
        using var detail = await _http.SendAsync(Api(HttpMethod.Get, "/api/jobs/" + job.JobId), TestContext.Current.CancellationToken);
        var listJson = await list.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var detailJson = JsonDocument.Parse(await detail.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var listed = JsonDocument.Parse(listJson);

        static IEnumerable<JsonElement> Objects(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Objects(p.Value)).Prepend(element),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Objects),
            _ => [],
        };
        JsonElement View(JsonElement root) => Objects(root).Single(o => o.TryGetProperty("job_id", out var id) && id.GetString() == job.JobId);
        foreach (var view in new[] { View(listed.RootElement), View(detailJson.RootElement) })
        {
            Assert.Equal((status, code), (view.GetProperty("status").GetString(), view.GetProperty("reason_code").GetString()));
        }
        Assert.Equal(result, View(detailJson.RootElement).GetProperty("result").GetString());
        Assert.Equal(delivery, View(detailJson.RootElement).GetProperty("delivery").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Refused_follow_up_names_the_live_processes_in_the_console()
    {
        var detail = "Processes of job j1 still run: node (PID 1234), cmd (PID 5678). stop_agent({\"job_id\":\"j1\"}), then retry.";
        Daemon = _ => Task.FromResult(new IpcResponse(false, JobErrors.ParentNotReady, ErrorDetail: detail));

        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(FollowUp(token: WebConsoleServer.NewToken()))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(FollowUp(origin: "http://attacker.example"))).Status);
        Assert.Empty(_forwarded);
        Assert.Equal("Processes of this agent still run: node (PID 1234), cmd (PID 5678). Use Stop agent, then send again.",
            (await Send(FollowUp())).Body.ErrorDetail);

        detail = "Parent j1 is not idle; wait for it to finish or stop_job({\"job_id\":\"j1\"}), then retry.";
        Assert.Equal("This agent cannot take a message yet. Wait for its current turn to finish, then send again.",
            (await Send(FollowUp())).Body.ErrorDetail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Job_detail_carries_stop_incomplete_with_its_exact_name(bool failed)
    {
        const string sentence = "The stop is not complete. These processes still run: node (PID 1234). Stop the agent again.";
        using var fixture = new JobFixture();
        var job = fixture.Submit("incomplete");
        var claim = fixture.Store.BeginNextAttempt()!;
        if (failed)
        {
            Assert.True(fixture.Store.EndUnsuccessfully(new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation),
                JobStatus.Failed, "launch_failed", "broke"));
        }
        fixture.Store.MarkStopIncomplete(job.JobId, sentence);

        foreach (var store in new[] { fixture.Store, fixture.NewStore() })
        {
            var accept = fixture.Accept(store);
            var endpoint = new JobsEndpoint(accept, new GetJob(store, JobFixture.Operator), new FollowUpJob(store, JobFixture.Operator, accept),
                fixture.List(), new StopJob(store, JobFixture.Operator, _ => { }), DurabilityCheckpoints.None, () => { });
            Daemon = request => Task.FromResult(endpoint.Handle(request));

            using var response = await _http.SendAsync(Api(HttpMethod.Get, "/api/jobs/" + job.JobId), TestContext.Current.CancellationToken);
            var json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            Assert.Contains("\"stop_incomplete\":", json, StringComparison.Ordinal);
            var view = store.GetJob(job.JobId)!;
            Assert.Equal(sentence, new GetJob(store, JobFixture.Operator).Execute(job.JobId).Job!.StopIncomplete);
            Assert.Equal(failed ? (JobStatus.Failed, "launch_failed", "broke") : (JobStatus.NeedsReconciliation, "stop_incomplete", null),
                (view.Status, view.ReasonCode, view.ResultText));
        }
    }

    [Fact]
    public async Task Release_of_nonnative_reconciled_job_never_closes_the_agent()
    {
        using var fixture = new JobFixture();
        var job = fixture.Submit("nonnative");
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(fixture.Store.EndUnsuccessfully(new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation),
            JobStatus.NeedsReconciliation, "daemon_restart_uncertain"));
        var closed = 0;
        var accept = fixture.Accept();
        var stop = new StopJob(fixture.Store, JobFixture.Operator, _ => closed++,
            stopReconciled: _ => { closed++; return ReconcileStop.Stopped; },
            releaseNative: _ => false);
        var endpoint = new JobsEndpoint(accept, fixture.Get(), new FollowUpJob(fixture.Store, JobFixture.Operator, accept),
            fixture.List(), stop, DurabilityCheckpoints.None, () => { });
        Daemon = request => Task.FromResult(endpoint.Handle(request));
        var path = "/api/jobs/" + job.JobId + "/release";
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Api(HttpMethod.Post, path, token: WebConsoleServer.NewToken(), origin: Origin))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(Api(HttpMethod.Post, path, origin: "http://attacker.example"))).Status);
        Assert.Empty(_forwarded);
        var (status, body) = await Send(Api(HttpMethod.Post, path, origin: Origin));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.Ok);
        Assert.Equal(JobErrors.NativeReleaseUnavailable, body.Error);
        Assert.Equal(0, closed);
        var view = fixture.Get().Execute(job.JobId).Job!;
        Assert.False(view.ReleaseAvailable);
        Assert.False(Assert.Single(fixture.List().Execute(new ListJobsRequest()).Page!.Jobs).ReleaseAvailable);
        using var asset = typeof(WebConsoleServer).Assembly.GetManifestResourceStream("WebConsole.lib.js")!;
        using var reader = new StreamReader(asset);
        var engine = new Jint.Engine();
        engine.Execute(reader.ReadToEnd());
        engine.SetValue("jobJson", JsonSerializer.Serialize(view, IpcJson.Default.JobView));
        Assert.False(engine.Evaluate("AtfLib.canRelease(JSON.parse(jobJson))").AsBoolean());
        Assert.Equal(JobStatus.NeedsReconciliation, fixture.Store.GetJob(job.JobId)!.Status);
        Assert.True(fixture.Store.IsSessionFenced(job.JobId));
    }

    [Fact]
    public async Task Sandbox_settings_round_trip_through_the_console_into_profile_json()
    {
        using var temp = new TempStateDir();
        Assert.Equal(0, InitCommand.Run(temp.File("state"), testProfile: true, queueLimit: null, maxRuntimeSeconds: null));
        var state = AgentTeamForge.Host.Hosting.StateDirectory.Open(temp.File("state"));
        var settings = new SandboxConfiguration(state, ProfileFile.Load(state).Sandbox);
        Daemon = r => Task.FromResult(settings.Handle(r));
        const string path = "/api/settings/sandbox";

        var (_, initial) = await Send(Api(HttpMethod.Get, path));
        Assert.True(initial.Sandbox!.Network);
        Assert.Equal(AgentTeamForge.Business.Features.Agents.Backends.SandboxPolicy.DefaultAllowedDomains, initial.Sandbox.AllowedDomains);
        Assert.Equal(initial.Sandbox.DefaultCachePaths, initial.Sandbox.CachePaths);

        var (status, saved) = await Send(Api(HttpMethod.Put, path, origin: Origin,
            json: """{"network":false,"allowed_domains":["example.com","*.example.org"],"cache_paths":["~/atf-test-cache-missing"]}"""));
        Assert.Equal((HttpStatusCode.OK, true), (status, saved.Ok));
        Assert.Equal(["~/atf-test-cache-missing"], saved.Sandbox!.SkippedCachePaths); // Kept, but skipped at launch until it exists.
        var current = settings.Current; // What the next launch reads.
        Assert.False(current.Network);
        Assert.Equal(["example.com", "*.example.org"], current.AllowedDomains);
        var profile = ProfileFile.Load(state);
        Assert.Equal(["~/atf-test-cache-missing"], profile.SandboxCachePaths);
        Assert.False(string.IsNullOrEmpty(profile.Principal)); // The other keys are kept.

        foreach (var invalid in new[]
        {
            """{"network":true,"allowed_domains":["*"],"cache_paths":[]}""",
            """{"network":true,"allowed_domains":["*.com"],"cache_paths":[]}""",
            """{"network":true,"allowed_domains":[],"cache_paths":["~/.ssh"]}""",
            """{"network":true,"allowed_domains":[],"cache_paths":["~/.config"]}""",
            """{"allowed_domains":[],"cache_paths":[]}""",
            """{"network":true,"allowed_domains":[null],"cache_paths":[]}""",
            """{"network":true,"allowed_domains":[],"cache_paths":[null]}""",
            """{"network":true,"allowed_domains":[],"cache_paths":["/bad\u0000path"]}""",
        })
        {
            var (_, refused) = await Send(Api(HttpMethod.Put, path, origin: Origin, json: invalid));
            Assert.False(refused.Ok, invalid);
        }
        Assert.Equal(["example.com", "*.example.org"], settings.Current.AllowedDomains); // A refused change leaves the saved one.
        Assert.Equal(["~/atf-test-cache-missing"], ProfileFile.Load(state).SandboxCachePaths);
        // The shared handler applies the list limits too, not only the web adapter.
        Assert.False(settings.Handle(new IpcRequest
        {
            Op = IpcProtocol.SandboxSettingsPut,
            SandboxNetwork = true,
            SandboxAllowedDomains = [.. Enumerable.Repeat("example.com", 201)],
            SandboxCachePaths = [],
        }).Ok);
    }

    [Fact]
    public void Sandbox_settings_fall_back_to_the_validated_startup_profile_never_to_the_defaults()
    {
        using var temp = new TempStateDir();
        Assert.Equal(0, InitCommand.Run(temp.File("state"), testProfile: true, queueLimit: null, maxRuntimeSeconds: null));
        var state = AgentTeamForge.Host.Hosting.StateDirectory.Open(temp.File("state"));
        var valid = File.ReadAllText(state.ProfileFile);
        var restrictive = System.Text.Json.Nodes.JsonNode.Parse(valid)!.AsObject();
        restrictive["sandbox_network"] = false;
        restrictive["sandbox_allowed_domains"] = new System.Text.Json.Nodes.JsonArray("example.com");
        restrictive["sandbox_cache_paths"] = new System.Text.Json.Nodes.JsonArray();
        File.WriteAllText(state.ProfileFile, restrictive.ToJsonString());
        var settings = new SandboxConfiguration(state, ProfileFile.Load(state).Sandbox); // As the daemon does at start.

        File.WriteAllText(state.ProfileFile, "{ not json"); // Corrupted before the first launch reads it.
        var fallback = settings.Current;
        Assert.False(fallback.Network);
        Assert.Equal(["example.com"], fallback.AllowedDomains);
        Assert.Empty(fallback.CachePaths);
        Assert.NotNull(settings.Handle(new IpcRequest { Op = IpcProtocol.SandboxSettingsGet }).Sandbox!.ProfileError); // The page shows it.

        restrictive["sandbox_cache_paths"] = new System.Text.Json.Nodes.JsonArray("/bad\u0000path"); // A hand edit the validator refuses.
        File.WriteAllText(state.ProfileFile, restrictive.ToJsonString());
        Assert.False(settings.Current.Network); // No exception; the last good settings stay.

        restrictive["sandbox_network"] = true;
        restrictive["sandbox_cache_paths"] = new System.Text.Json.Nodes.JsonArray();
        File.WriteAllText(state.ProfileFile, restrictive.ToJsonString());
        Assert.True(settings.Current.Network); // A valid rewrite applies again.
        Assert.Null(settings.Handle(new IpcRequest { Op = IpcProtocol.SandboxSettingsGet }).Sandbox!.ProfileError);
    }

    [Fact]
    public async Task Retention_settings_validate_persist_and_apply_to_live_sessions()
    {
        using var temp = new TempStateDir();
        var settingsPath = temp.File("launch-mode.json");
        LaunchModeSettings? Read() => JsonSerializer.Deserialize(File.ReadAllText(settingsPath), SetupCommandJson.Default.LaunchModeSettings);
        void Write(LaunchModeSettings value) => File.WriteAllText(settingsPath, JsonSerializer.Serialize(value, SetupCommandJson.Default.LaunchModeSettings));
        Write(new LaunchModeSettings("headless") { WebPort = 9876 });
        var settings = new InteractiveRetentionConfiguration(Read, Write);
        Daemon = r => Task.FromResult(settings.Handle(r));
        const string path = "/api/settings/retention";
        const string valid = """{"max_retained_sessions":2,"idle_close_minutes":"off"}""";
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Api(HttpMethod.Put, path, WebConsoleServer.NewToken(), Origin, valid))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(Api(HttpMethod.Put, path, origin: "http://attacker.example", json: valid))).Status);
        Assert.Empty(_forwarded);
        Assert.Equal(new InteractiveRetentionSettings(), settings.Current);
        var stopped = new List<InteractiveLaunch>();
        using var retained = new RetainedSessions(stopped.Add, settings: () => settings.Current);
        for (var i = 0; i < 3; i++) { retained.Remember("s" + i, new(InteractiveAgentKind.Claude, "atf" + i, temp.Path, null, null, temp.File("b" + i))); }
        var (savedStatus, savedBody) = await Send(Api(HttpMethod.Put, path, origin: Origin, json: valid));
        Assert.True(savedBody.Ok);
        Assert.Equal(HttpStatusCode.OK, savedStatus);
        Assert.Equal(new InteractiveRetentionSettings(2, -1), new InteractiveRetentionConfiguration(Read, Write).Current);
        Assert.Equal(9876, Read()!.WebPort);
        retained.Sweep();
        Assert.Equal(2, retained.Count);
        Assert.Equal("atf0", Assert.Single(stopped).AgentName);
        foreach (var invalid in new[]
        {
            """{"max_retained_sessions":65,"idle_close_minutes":5}""",
            """{"max_retained_sessions":-1,"idle_close_minutes":5}""",
            """{"max_retained_sessions":2,"idle_close_minutes":1441}""",
            """{"max_retained_sessions":2,"idle_close_minutes":-1}""",
            """{"idle_close_minutes":"off"}""",
            """{"max_retained_sessions":2}"""
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(Api(HttpMethod.Put, path, origin: Origin, json: invalid))).Status);
        }
        Assert.False(settings.Handle(new IpcRequest { Op = IpcProtocol.RetentionSettingsPut, MaxRetainedSessions = 65, IdleCloseMinutes = 5 }).Ok);
        Assert.False(settings.Handle(new IpcRequest { Op = IpcProtocol.RetentionSettingsPut, MaxRetainedSessions = 2, IdleCloseMinutes = 1441 }).Ok);
        Assert.Equal(new InteractiveRetentionSettings(2, -1), new InteractiveRetentionConfiguration(Read, Write).Current);
        Assert.Equal(HttpStatusCode.OK, (await Send(Api(HttpMethod.Get, path))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(Api(HttpMethod.Put, path, origin: Origin,
            json: """{"max_retained_sessions":0,"idle_close_minutes":0}"""))).Status);
        retained.Sweep();
        Assert.Equal(0, retained.Count);
        Assert.Equal(3, stopped.Count);
    }

    [Fact]
    public async Task Tier_settings_require_bearer_host_and_origin_before_forwarding()
    {
        const string body = """{"backend":"codex","tier":"xhigh","model":"gpt-6-sol","effort":"xhigh"}""";
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Api(HttpMethod.Get, "/api/settings/tiers", WebConsoleServer.NewToken()))).Status);
        var badHost = Api(HttpMethod.Get, "/api/settings/tiers");
        badHost.Headers.Host = "localhost:" + _server.Port;
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await Send(badHost)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(Api(HttpMethod.Put, "/api/settings/tiers", origin: "http://attacker.example", json: body))).Status);
        Assert.Empty(_forwarded);
        Assert.Equal(HttpStatusCode.OK, (await Send(Api(HttpMethod.Get, "/api/settings/tiers"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(Api(HttpMethod.Put, "/api/settings/tiers", origin: Origin, json: body))).Status);
        Assert.Equal([IpcProtocol.TierSettingsGet, IpcProtocol.TierSettingsPut], _forwarded.Select(r => r.Op));
        Assert.Equal(("codex", "xhigh", "gpt-6-sol", "xhigh"),
            (_forwarded[1].Backend, _forwarded[1].Tier, _forwarded[1].Model, _forwarded[1].Effort));
    }

    [Fact]
    public async Task New_agent_forwards_valid_options_and_directory_after_auth_checks()
    {
        var body = new WebSubmitBody("codex", "do work", "new-agent-1", Environment.CurrentDirectory,
            "high");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Submit(body, WebConsoleServer.NewToken()))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(Submit(body, origin: "http://attacker.example"))).Status);
        Assert.Empty(_forwarded);

        var (status, _) = await Send(Submit(body));
        Assert.Equal(HttpStatusCode.OK, status);
        var request = Assert.Single(_forwarded);
        Assert.Equal((IpcProtocol.JobSubmit, "codex", "high", null, Environment.CurrentDirectory),
            (request.Op, request.Backend, request.Model, request.Effort, request.Cwd));
        Assert.Equal("new-agent-1", request.IdempotencyKey);
        Assert.Matches("^codex-[0-9a-f]{8}$", request.TargetAgent);
    }

    [Theory]
    [InlineData("cursor")]
    [InlineData("droid")]
    public async Task New_agent_accepts_headless_only_backends(string backend)
    {
        var body = new WebSubmitBody(backend, "do work", backend + "-key", Environment.CurrentDirectory, "low");
        Assert.Equal(HttpStatusCode.OK, (await Send(Submit(body))).Status);
        Assert.Equal(backend, Assert.Single(_forwarded).Backend);
    }

    [Fact]
    public async Task New_agent_can_attach_to_a_lead_with_its_registered_workspace()
    {
        var lead = Guid.NewGuid().ToString("D");
        var body = new WebSubmitBody("claude", "do work", "lead-agent-1", Environment.CurrentDirectory,
            "opus", "medium", LeadSessionId: lead, Workspace: Environment.CurrentDirectory, Name: "my-agent");

        Assert.Equal(HttpStatusCode.OK, (await Send(Submit(body))).Status);
        var request = Assert.Single(_forwarded);
        Assert.Equal((lead, Environment.CurrentDirectory), (request.LeadSessionId, request.Workspace));
        Assert.Equal("my-agent", request.TargetAgent);
    }

    [Fact]
    public async Task Generated_name_is_stable_for_a_submission_retry()
    {
        var body = new WebSubmitBody("pi", "do work", "retry-key", Environment.CurrentDirectory, "medium-fast");
        await Send(Submit(body));
        await Send(Submit(body));
        Assert.Equal(2, _forwarded.Count);
        Assert.Equal(_forwarded[0].TargetAgent, _forwarded[1].TargetAgent);
        Assert.Matches("^pi-[0-9a-f]{8}$", _forwarded[0].TargetAgent);
    }

    [Theory]
    [InlineData("-bad", null)]
    [InlineData("high-fast", null)]
    [InlineData("gpt-6-sol", null)]
    [InlineData("high", "medium")]
    public async Task Unsafe_new_agent_options_have_no_effect(string? model, string? effort)
    {
        var body = new WebSubmitBody("codex", "do work", "unsafe-1", Environment.CurrentDirectory, model, effort);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(Submit(body))).Status);
        Assert.Empty(_forwarded);
    }

    [Fact]
    public async Task New_agent_requires_an_existing_absolute_directory()
    {
        var relative = new WebSubmitBody("claude", "do work", "cwd-1", "relative/path", "opus");
        var absent = relative with { Cwd = Path.Combine(Path.GetTempPath(), "atf-web-absent-" + Guid.NewGuid().ToString("N")) };
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(Submit(relative))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(Submit(absent))).Status);
        Assert.Empty(_forwarded);
    }

    [Theory]
    [InlineData("bad name")]
    [InlineData("fake-agent")]
    [InlineData("-bad")]
    public async Task Invalid_new_agent_name_is_rejected(string name)
    {
        var body = new WebSubmitBody("claude", "do work", "named-1", Environment.CurrentDirectory, "opus", Name: name);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(Submit(body))).Status);
        Assert.Empty(_forwarded);
    }

    [Fact]
    public async Task Directory_picker_requires_auth_and_lists_only_bounded_directories()
    {
        var root = Path.Combine(Path.GetTempPath(), "atf-dir-picker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            for (var i = 0; i < 105; i++)
            {
                Directory.CreateDirectory(Path.Combine(root, $"sub-{i:D3}"));
            }
            File.WriteAllText(Path.Combine(root, "private.txt"), "secret");
            var path = "/api/directories?path=" + Uri.EscapeDataString(root);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Api(HttpMethod.Get, path, WebConsoleServer.NewToken()))).Status);
            var wrongHost = Api(HttpMethod.Get, path);
            wrongHost.Headers.Host = "localhost:" + _server.Port;
            Assert.Equal(HttpStatusCode.MisdirectedRequest, (await Send(wrongHost)).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(Api(HttpMethod.Get, "/api/directories?path=relative"))).Status);
            Assert.Empty(_forwarded);

            using var response = await _http.SendAsync(Api(HttpMethod.Get, path), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var directories = json.RootElement.GetProperty("directories").EnumerateArray().ToArray();
            Assert.Equal(100, directories.Length);
            Assert.All(directories, entry => Assert.StartsWith("sub-", entry.GetProperty("name").GetString()));
            Assert.DoesNotContain(directories, entry => entry.GetProperty("name").GetString() == "private.txt");
            Assert.DoesNotContain("secret", json.RootElement.ToString(), StringComparison.Ordinal);
            Assert.Empty(_forwarded);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Config_and_join_ticket_use_existing_bearer_and_origin_checks()
    {
        var lead = Guid.NewGuid().ToString("D");
        var body = new WebJoinTicketBody("codex-desktop", Environment.CurrentDirectory);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Send(Api(HttpMethod.Get, "/api/config", WebConsoleServer.NewToken()))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Ticket(lead, body, WebConsoleServer.NewToken()))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(Ticket(lead, body, origin: "http://attacker.example"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(Ticket(lead, body with { Name = "bad name" }))).Status);
        Assert.Empty(_forwarded);

        Assert.Equal(HttpStatusCode.OK, (await Send(Api(HttpMethod.Get, "/api/config"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(Ticket(lead, body))).Status);
        Assert.Collection(_forwarded,
            r => Assert.Equal(IpcProtocol.JobCapabilities, r.Op),
            r => Assert.Equal((IpcProtocol.ExternalTicket, lead, Environment.CurrentDirectory, "codex-desktop"),
                (r.Op, r.LeadSessionId, r.Workspace, r.MemberName)));
    }

    [Fact]
    public async Task Stop_agent_uses_the_same_bearer_and_origin_checks_as_other_mutations()
    {
        var (badTokenStatus, _) = await Send(Api(HttpMethod.Post, "/api/jobs/j1/stop-agent", WebConsoleServer.NewToken(), Origin));
        var (badOriginStatus, _) = await Send(Api(HttpMethod.Post, "/api/jobs/j1/stop-agent", origin: "http://attacker.example"));
        Assert.Equal(HttpStatusCode.Unauthorized, badTokenStatus);
        Assert.Equal(HttpStatusCode.Forbidden, badOriginStatus);
        Assert.Empty(_forwarded);

        var (acceptedStatus, _) = await Send(Api(HttpMethod.Post, "/api/jobs/j1/stop-agent", origin: Origin));
        Assert.Equal(HttpStatusCode.OK, acceptedStatus);
        Assert.Equal((IpcProtocol.JobStopAgent, "j1"), (Assert.Single(_forwarded).Op, _forwarded[0].JobId));
    }

    [Theory]
    [InlineData("/api/jobs/stop-idle-agents", IpcProtocol.JobStopIdle)]
    [InlineData("/api/jobs/archive-finished", IpcProtocol.JobArchiveFinished)]
    public async Task Bulk_cleanup_uses_the_same_bearer_and_origin_checks_and_forwards_dry_run(string path, string op)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Api(HttpMethod.Post, path, WebConsoleServer.NewToken(), Origin, "{}"))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(Api(HttpMethod.Post, path, origin: "http://attacker.example", json: "{}"))).Status);
        Assert.Empty(_forwarded);

        Assert.Equal(HttpStatusCode.OK, (await Send(Api(HttpMethod.Post, path, origin: Origin, json: """{"dry_run":true}"""))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(Api(HttpMethod.Post, path, origin: Origin, json: """{"dry_run":false}"""))).Status);
        Assert.Equal([(op, true), (op, false)], _forwarded.Select(r => (r.Op, r.DryRun)));
    }

    [Fact]
    public async Task Stop_idle_progress_is_polled_with_the_bearer()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Api(HttpMethod.Get, "/api/jobs/stop-idle-agents", WebConsoleServer.NewToken()))).Status);
        Assert.Empty(_forwarded);
        Assert.Equal(HttpStatusCode.OK, (await Send(Api(HttpMethod.Get, "/api/jobs/stop-idle-agents"))).Status);
        Assert.Equal(IpcProtocol.JobStopIdleStatus, Assert.Single(_forwarded).Op);
    }

    [Fact]
    public async Task Job_list_hides_archived_jobs_unless_asked_to_show_them()
    {
        await Send(Api(HttpMethod.Get, "/api/jobs"));
        await Send(Api(HttpMethod.Get, "/api/jobs?archived=show"));
        Assert.Equal([true, false], _forwarded.Select(r => r.ExcludeArchived));
    }

    async Task<(HttpStatusCode Status, IpcResponse Body)> Send(HttpRequestMessage request)
    {
        using var response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
        var body = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), IpcJson.Default.IpcResponse)!;
        return (response.StatusCode, body);
    }

    [Fact]
    public async Task Job_detail_asks_the_daemon_for_the_instruction()
    {
        var (status, _) = await Send(Api(HttpMethod.Get, "/api/jobs/j1"));
        Assert.Equal(HttpStatusCode.OK, status);
        var request = Assert.Single(_forwarded);
        Assert.Equal(IpcProtocol.JobGet, request.Op);
        Assert.True(request.IncludeInstruction);
    }

    [Fact]
    public async Task Activity_endpoint_forwards_cursor_and_limit_under_existing_auth_checks()
    {
        Daemon = _ => Task.FromResult(new IpcResponse(true, Outcome: "activity", Activity: new JobActivityPage([new ActivityEntry("2026-01-01T00:00:00Z", "assistant_text", "hi")], 42)));
        var (status, body) = await Send(Api(HttpMethod.Get, "/api/jobs/j1/activity?after_cursor=12&limit=3"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("hi", Assert.Single(body.Activity!.Entries).Text);
        Assert.Equal(42, body.Activity.NextCursor);
        var request = Assert.Single(_forwarded);
        Assert.Equal(IpcProtocol.JobActivity, request.Op);
        Assert.Equal(12, request.AfterCursor);
        Assert.Equal(3, request.Limit);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Api(HttpMethod.Get, "/api/jobs/j1/activity", token: WebConsoleServer.NewToken()))).Status);
    }

    [Fact]
    public async Task Page_and_api_carry_the_security_headers()
    {
        using var page = await _http.GetAsync(_server.Url, TestContext.Current.CancellationToken);
        using var api = await _http.SendAsync(Api(HttpMethod.Get, "/api/jobs"), TestContext.Current.CancellationToken);
        foreach (var response in new[] { page, api })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
            Assert.False(response.Headers.Contains("Set-Cookie"));
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    [Fact]
    public async Task Markdown_library_is_served_as_javascript_with_csp()
    {
        using var response = await _http.GetAsync(new Uri(new Uri(_server.Url), "/lib.js"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("script-src 'self'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("localhost:{port}")]
    [InlineData("attacker.example:{port}")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:{other}")]
    public async Task Wrong_host_is_refused_before_any_daemon_call(string host)
    {
        var request = FollowUp();
        request.Headers.Host = host.Replace("{port}", $"{_server.Port}", StringComparison.Ordinal)
            .Replace("{other}", $"{_server.Port + 1}", StringComparison.Ordinal);

        var (status, body) = await Send(request);

        Assert.Equal((HttpStatusCode.MisdirectedRequest, WebConsoleServer.BadHost), (status, body.Error));
        Assert.Empty(_forwarded);
    }

    [Fact]
    public async Task Missing_or_wrong_bearer_has_no_effect()
    {
        var noAuth = FollowUp();
        noAuth.Headers.Authorization = null;
        var results = new[]
        {
            await Send(noAuth),
            await Send(FollowUp(token: WebConsoleServer.NewToken())),
            await Send(Api(HttpMethod.Get, "/api/jobs", token: _token + "x")),
        };

        Assert.All(results, r => Assert.Equal((HttpStatusCode.Unauthorized, WebConsoleServer.Unauthorized), (r.Status, r.Body.Error)));
        Assert.Empty(_forwarded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://localhost")]
    [InlineData("null")]
    [InlineData("https://evil.example")]
    public async Task Post_without_the_exact_origin_has_no_effect(string? origin)
    {
        var request = FollowUp(origin: "placeholder");
        request.Headers.Remove("Origin");
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        var (status, body) = await Send(request);

        Assert.Equal((HttpStatusCode.Forbidden, WebConsoleServer.ForbiddenOrigin), (status, body.Error));
        Assert.Empty(_forwarded);
    }

    [Theory]
    [InlineData("""{"instruction":"","idempotency_key":"k1"}""")]
    [InlineData("""{"instruction":"x"}""")]
    [InlineData("""not json""")]
    public async Task Invalid_follow_up_body_has_no_effect(string json)
    {
        var (status, _) = await Send(FollowUp(json));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(_forwarded);
    }

    [Fact]
    public async Task Oversized_body_has_no_effect()
    {
        // Headers only: the server refuses on the declared length and closes. A client that is still sending the body then
        // gets a broken pipe before it can read the answer.
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _server.Port, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /api/jobs/j1/follow-up HTTP/1.1\r\nHost: 127.0.0.1:{_server.Port}\r\n"
            + $"Origin: {Origin}\r\nAuthorization: Bearer {_token}\r\nContent-Type: application/json\r\n"
            + $"Content-Length: {WebConsoleServer.MaxBodyBytes + 1}\r\n\r\n"), TestContext.Current.CancellationToken);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var status = await reader.ReadLineAsync(TestContext.Current.CancellationToken);

        Assert.StartsWith("HTTP/1.1 400 ", status, StringComparison.Ordinal);
        Assert.Empty(_forwarded);
    }

    [Fact]
    public async Task Max_length_non_ascii_instruction_is_forwarded()
    {
        var text = new string('\u00e5', WebConsoleServer.MaxInstructionChars);
        var json = JsonSerializer.Serialize(new WebFollowUpBody(text, "k1"), WebConsoleJson.Default.WebFollowUpBody);
        var (status, body) = await Send(FollowUp(json));

        Assert.Equal((HttpStatusCode.OK, true), (status, body.Ok));
        Assert.Equal(text, Assert.Single(_forwarded).Instruction);
    }

    [Fact]
    public async Task Submit_and_composer_use_the_daemon_instruction_limit()
    {
        Assert.Equal(WebConsoleServer.MaxInstructionChars, new AgentTeamForge.Business.SpikeLimits().MaxInstructionChars);
        var instruction = new string('z', 20_000);
        Assert.Equal(HttpStatusCode.OK, (await Send(Submit(new WebSubmitBody("codex", instruction, "long-submit", Environment.CurrentDirectory, "high")))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(FollowUp(JsonSerializer.Serialize(new WebFollowUpBody(instruction, "long-follow"), WebConsoleJson.Default.WebFollowUpBody)))).Status);
        Assert.Equal(2, _forwarded.Count);
        Assert.All(_forwarded, request => Assert.Equal(instruction, request.Instruction));

        var tooLong = new string('z', WebConsoleServer.MaxInstructionChars + 1);
        var submit = await Send(Submit(new WebSubmitBody("codex", tooLong, "too-long", Environment.CurrentDirectory, "high")));
        var follow = await Send(FollowUp(JsonSerializer.Serialize(new WebFollowUpBody(tooLong, "too-long-follow"), WebConsoleJson.Default.WebFollowUpBody)));
        Assert.Equal((HttpStatusCode.BadRequest, "instruction_too_long"), (submit.Status, submit.Body.Error));
        Assert.Equal((HttpStatusCode.BadRequest, "instruction_too_long"), (follow.Status, follow.Body.Error));
        Assert.Equal(2, _forwarded.Count);
    }

    [Fact]
    public async Task List_get_and_follow_up_forward_exactly_one_matching_ipc_call_each()
    {
        await Send(Api(HttpMethod.Get, "/api/jobs"));
        await Send(Api(HttpMethod.Get, "/api/jobs/j1"));
        var (status, body) = await Send(FollowUp("""{"instruction":"next turn","idempotency_key":"key-7"}"""));

        Assert.Equal((HttpStatusCode.OK, true, "fake"), (status, body.Ok, body.Outcome));
        Assert.Collection(_forwarded,
            r => Assert.Equal(IpcProtocol.JobList, r.Op),
            r => Assert.Equal((IpcProtocol.JobGet, "j1"), (r.Op, r.JobId)),
            r => Assert.Equal((IpcProtocol.JobFollowUp, "j1", "next turn", "key-7"), (r.Op, r.JobId, r.Instruction, r.IdempotencyKey)));
        Assert.All(_forwarded, r => Assert.Null(r.Credential));
        Assert.True(_forwarded[0].IncludeUsage);
        Assert.All(_forwarded.Skip(1), r => Assert.False(r.IncludeUsage));
    }

    [Fact]
    public async Task Web_usage_serializes_unknown_session_totals_as_null()
    {
        Daemon = _ => Task.FromResult(new IpcResponse(true,
            Page: new JobListPage([new JobSummary("j1", "running", null, 1, "now", "now")], 50, false, null),
            LeadTokens: new Dictionary<string, AgentTeamForge.Business.Features.Usage.TokenUsage?> { ["lead"] = null }));
        using var response = await _http.SendAsync(Api(HttpMethod.Get, "/api/jobs"), TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("page").GetProperty("jobs")[0].GetProperty("session_tokens").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("lead_tokens").GetProperty("lead").ValueKind);
    }

    [Fact]
    public async Task Unknown_outcome_is_reported_as_is_without_retry()
    {
        Daemon = _ => Task.FromResult(new IpcResponse(false, IpcProtocol.OutcomeUnknown));

        var (status, body) = await Send(FollowUp());

        Assert.Equal((HttpStatusCode.OK, false, IpcProtocol.OutcomeUnknown), (status, body.Ok, body.Error));
        Assert.Single(_forwarded);
    }

    [Fact]
    public async Task Calls_beyond_the_concurrency_bound_are_refused_not_queued()
    {
        var gate = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        Daemon = _ => gate.Task;
        var inFlight = Enumerable.Range(0, WebConsoleServer.MaxConcurrentCalls).Select(_ => Send(Api(HttpMethod.Get, "/api/jobs"))).ToList();
        await Support.Bounded.Until(() => { lock (_forwarded) { return _forwarded.Count == WebConsoleServer.MaxConcurrentCalls; } }, "calls in flight");

        var (status, body) = await Send(FollowUp());

        Assert.Equal((HttpStatusCode.ServiceUnavailable, WebConsoleServer.Busy), (status, body.Error));
        Assert.DoesNotContain(_forwarded, r => r.Op == IpcProtocol.JobFollowUp);
        gate.SetResult(new IpcResponse(true));
        await Task.WhenAll(inFlight);
    }

    [Fact]
    public async Task Stop_and_output_routes_forward_to_job_ipc()
    {
        var (stopStatus, _) = await Send(Api(HttpMethod.Post, "/api/jobs/j1/stop", origin: Origin));
        var (outputStatus, _) = await Send(Api(HttpMethod.Get, "/api/jobs/j1/output?offset=5"));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (stopStatus, outputStatus));
        Assert.Collection(_forwarded,
            r => Assert.Equal((IpcProtocol.JobStop, "j1"), (r.Op, r.JobId)),
            r => Assert.Equal((IpcProtocol.JobOutput, "j1", 5L), (r.Op, r.JobId, r.Offset)));
    }

    [Fact]
    public async Task History_filter_and_cursor_are_forwarded()
    {
        var (status, _) = await Send(Api(HttpMethod.Get,
            "/api/jobs?status=needs_reconciliation&cursor=job_012345"));

        Assert.Equal(HttpStatusCode.OK, status);
        var call = Assert.Single(_forwarded);
        Assert.Equal((IpcProtocol.JobList, "needs_reconciliation", "job_012345"),
            (call.Op, call.Status, call.Cursor));
        Assert.True(call.IncludeConnector);
        Assert.Equal(ListJobs.MaxPageSize, call.Limit);
    }

    [Fact]
    public async Task Interrupt_follow_up_forwards_the_flag_once()
    {
        var (status, _) = await Send(FollowUp("""{"instruction":"redirect","idempotency_key":"interrupt-1","interrupt":true}"""));

        Assert.Equal(HttpStatusCode.OK, status);
        var call = Assert.Single(_forwarded);
        Assert.Equal((IpcProtocol.JobFollowUp, "j1", true), (call.Op, call.JobId, call.Interrupt));
    }

    [Fact]
    public async Task Output_read_is_bounded_by_the_route()
    {
        await Send(Api(HttpMethod.Get, "/api/jobs/j1/output?offset=11&max_bytes=999999"));

        var call = Assert.Single(_forwarded);
        Assert.Equal((IpcProtocol.JobOutput, 11L, 65536), (call.Op, call.Offset, call.MaxBytes));
    }
}
