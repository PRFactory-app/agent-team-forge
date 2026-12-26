using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Backends;

public sealed class ClaudeCodeBackendTests : IDisposable
{
    readonly TempStateDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("headless", false)]
    [InlineData("headless", true)]
    [InlineData("herdr", false)]
    [InlineData("herdr", true)]
    [InlineData("tab", false)]
    [InlineData("tab", true)]
    public void EveryManagedClaudeLaunchDisallowsAskUserQuestionBeforeThePrompt(string mode, bool resume)
    {
        var launch = new InteractiveLaunch(InteractiveAgentKind.Claude, "atf0123456789abcdef0123", Path.GetTempPath(),
            resume ? "native-1" : null, null, "/tmp/atf.launch.sh")
        { Model = "opus", Effort = "medium" };
        var args = (mode switch
        {
            "headless" => ClaudeCodeBackend.Arguments(new BackendRequest("j", "c", "task", "model=opus") { ResumeSessionId = resume ? "s-1" : null }, "s-1"),
            "herdr" => HerdrAgentControl.AgentArguments(launch),
            _ => WtTabControl.AgentArguments(launch, "task", windowsCommandLine: false),
        }).ToList();
        var at = args.IndexOf("--disallowed-tools");
        Assert.True(at >= 0 && args[at + 1] == "AskUserQuestion", string.Join(' ', args));
        var separator = args.IndexOf("--");
        Assert.True(separator < 0 || at < separator, string.Join(' ', args));
    }

    /// <summary>Fake claude: records argv, cwd and stdin, then prints canned JSON.</summary>
    string FakeClaude(string json)
    {
        // A previous invocation may still have this script open when its next
        // test turn starts. Linux refuses an in-place rewrite with ETXTBSY.
        var script = _dir.File("claude-" + Guid.NewGuid().ToString("N"));
        var reply = script + ".reply.json";
        File.WriteAllText(reply, json);
        File.WriteAllText(script, $"""
            #!/usr/bin/env bash
            printf '%s\n' "$@" > '{_dir.File("argv")}'
            pwd > '{_dir.File("cwd")}'
            cat > '{_dir.File("stdin")}'
            cat '{reply}'
            """.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    static async Task<List<BackendEvidence>> RunAsync(ClaudeCodeBackend backend, BackendRequest request)
    {
        await using var run = backend.Start(request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await run.DeliverAsync(timeout.Token);
        List<BackendEvidence> evidence = [];
        await foreach (var item in run.ReadEvidenceAsync(timeout.Token))
        {
            evidence.Add(item);
        }

        return evidence;
    }

    [Fact]
    public async Task Error_event_without_text_and_category_has_no_message()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var backend = new ClaudeCodeBackend(FakeClaude("""
            {"type":"assistant","is_api_error_message":true,"message":{"content":[]}}
            {"type":"result","subtype":"success","is_error":true,"result":"failed","session_id":"s-1"}
            """));

        var evidence = await RunAsync(backend, new BackendRequest("j1", "c1", "x", "") { WorkingDirectory = _dir.Path });

        var error = Assert.Single(evidence.OfType<BackendEvidence.AgentError>());
        Assert.Equal(("agent_api_error", ""), (error.Code, error.Details));
        Assert.Equal("Claude API error: api_error", error.LimitText);
    }

    [Theory]
    [InlineData("authentication_failed", "Not logged in", false, "agent_login_required")]
    [InlineData("unknown", "Not logged in · Please run /login", false, "agent_login_required")]
    [InlineData("rate_limit", "Usage limit", false, "agent_rate_limited")]
    [InlineData("server_error", "Provider overloaded", false, "agent_api_error")]
    public async Task Error_event_without_a_final_result_is_an_agent_error(string category, string text, bool resume, string code)
    {
        if (OperatingSystem.IsWindows()) { return; }
        var backend = new ClaudeCodeBackend(FakeClaude(
            $$$"""{"type":"assistant","is_api_error_message":true,"error":"{{{category}}}","message":{"content":[{"type":"text","text":"{{{text}}}"}]}}"""));

        var evidence = await RunAsync(backend, new BackendRequest("j1", "c1", "x", "") { WorkingDirectory = _dir.Path, ResumeSessionId = resume ? "s-1" : null });

        Assert.Equal(code, Assert.Single(evidence.OfType<BackendEvidence.AgentError>()).Code);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.ProtocolError or BackendEvidence.Result);
    }

    [Fact]
    public async Task Expired_session_wins_over_an_error_event_without_a_final_result()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var script = FakeClaude("""{"type":"assistant","is_api_error_message":true,"error":"server_error","message":{"content":[]}}""");
        File.AppendAllText(script, "\necho 'No conversation found with session ID: s-1' >&2\n");

        var evidence = await RunAsync(new ClaudeCodeBackend(script),
            new BackendRequest("j1", "c1", "x", "") { WorkingDirectory = _dir.Path, ResumeSessionId = "s-1" });

        Assert.Contains(new BackendEvidence.ProtocolError("session_expired"), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.AgentError);
    }

    [Fact]
    public async Task New_session_delivers_instruction_on_stdin_and_reports_session_then_result()
    {
        var backend = new ClaudeCodeBackend(FakeClaude("""{"type":"result","subtype":"success","is_error":false,"result":"hello","session_id":"s-1"}"""));

        var evidence = await RunAsync(backend, new BackendRequest("j1", "c1", "say --hi", "") { WorkingDirectory = _dir.Path });

        // The session id is chosen up front and reported before any output.
        var argv = File.ReadAllLines(_dir.File("argv"));
        Assert.Equal(["-p", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions", "--disallowed-tools", "AskUserQuestion", "--session-id"], argv[..^1]);
        var chosen = argv[^1];
        Assert.True(Guid.TryParse(chosen, out _));
        Assert.Equal<BackendEvidence>(
            [new BackendEvidence.Session("c1", chosen), new BackendEvidence.Ack("c1"), new BackendEvidence.Session("c1", "s-1"), new BackendEvidence.Result("c1", "hello"), new BackendEvidence.EndOfOutput()],
            evidence);
        Assert.Equal("say --hi", File.ReadAllText(_dir.File("stdin")));
        // `pwd` reports the physical path; on macOS /tmp is a symlink to /private/tmp.
        var cwd = File.ReadAllText(_dir.File("cwd")).Trim();
        Assert.EndsWith(Path.GetFileName(_dir.Path), cwd, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(cwd, "cwd")));
    }

    [Fact]
    public async Task Follow_up_passes_resume_session()
    {
        var backend = new ClaudeCodeBackend(FakeClaude("""{"type":"result","subtype":"success","is_error":false,"result":"again","session_id":"s-1"}"""));

        var evidence = await RunAsync(backend, new BackendRequest("j2", "c2", "more", "") { ResumeSessionId = "s-1" });

        Assert.Contains(new BackendEvidence.Result("c2", "again"), evidence);
        Assert.Equal(["-p", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions", "--disallowed-tools", "AskUserQuestion", "--resume", "s-1"], File.ReadAllLines(_dir.File("argv")));
    }

    [Fact]
    public async Task Stream_events_before_final_result_preserve_session_and_error_parsing()
    {
        var backend = new ClaudeCodeBackend(FakeClaude("""
            {"type":"system","subtype":"init","session_id":"s-1"}
            {"type":"assistant","message":{"content":[{"type":"text","text":"working"}]}}
            {"type":"result","subtype":"success","is_error":false,"result":"done","session_id":"s-1"}
            """));
        var evidence = await RunAsync(backend, new BackendRequest("j-stream", "c-stream", "work", ""));
        Assert.Contains(new BackendEvidence.Result("c-stream", "done"), evidence);
        Assert.Contains(new BackendEvidence.Session("c-stream", "s-1"), evidence);

        backend = new ClaudeCodeBackend(FakeClaude("""
            {"type":"assistant","message":{"content":[{"type":"text","text":"partial"}]}}
            {"type":"result","subtype":"error_max_turns","is_error":true,"session_id":"s-2"}
            """));
        evidence = await RunAsync(backend, new BackendRequest("j-error", "c-error", "work", ""));
        Assert.Contains(new BackendEvidence.Session("c-error", "s-2"), evidence);
        Assert.Contains(new BackendEvidence.ProtocolError("claude_error:error_max_turns"), evidence);
    }

    [Fact]
    public async Task Authentication_failure_with_success_subtype_is_a_terminal_login_error()
    {
        var backend = new ClaudeCodeBackend(FakeClaude("""
            {"type":"assistant","is_api_error_message":true,"error":"authentication_failed","message":{"content":[{"type":"text","text":"Not logged in · Please run /login"}]}}
            {"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login","session_id":"s-auth"}
            """));

        var evidence = await RunAsync(backend, new BackendRequest("j-auth", "c-auth", "work", ""));

        Assert.Contains(new BackendEvidence.AgentError("agent_login_required", "Claude is not logged in; run `claude` and /login."), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.ProtocolError or BackendEvidence.Result);
    }

    [Fact]
    public async Task Rejected_five_hour_limit_with_success_subtype_reports_reset()
    {
        var backend = new ClaudeCodeBackend(FakeClaude("""
            {"type":"rate_limit_event","rate_limit_info":{"status":"allowed_warning","resetsAt":1790533200}}
            {"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1790533200,"rateLimitType":"five_hour"}}
            {"type":"assistant","is_api_error_message":true,"error":"rate_limit","message":{"content":[{"type":"text","text":"Usage limit"}]}}
            {"type":"result","subtype":"success","is_error":true,"result":"Usage limit","session_id":"s-limit"}
            """));

        var evidence = await RunAsync(backend, new BackendRequest("j-limit", "c-limit", "work", ""));

        Assert.Contains(new BackendEvidence.AgentError("agent_rate_limited", "usage limit reached; resets at 2026-09-27T18:20:00.0000000+00:00"), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.ProtocolError or BackendEvidence.Result);
    }

    [Fact]
    public async Task Successful_result_wins_over_a_rejected_limit_event()
    {
        var backend = new ClaudeCodeBackend(FakeClaude("""
            {"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1790533200,"rateLimitType":"five_hour","isUsingOverage":true}}
            {"type":"result","subtype":"success","is_error":false,"result":"done","session_id":"s-overage"}
            """));

        var evidence = await RunAsync(backend, new BackendRequest("j-overage", "c-overage", "work", ""));

        Assert.Contains(new BackendEvidence.Result("c-overage", "done"), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.AgentError);
    }

    [Fact]
    public async Task Allowed_limit_warning_does_not_fail_a_successful_turn()
    {
        var backend = new ClaudeCodeBackend(FakeClaude("""
            {"type":"rate_limit_event","rate_limit_info":{"status":"allowed_warning","resetsAt":1790533200,"overageStatus":"rejected"}}
            {"type":"result","subtype":"success","is_error":false,"result":"done","session_id":"s-ok"}
            """));

        var evidence = await RunAsync(backend, new BackendRequest("j-ok", "c-ok", "work", ""));

        Assert.Contains(new BackendEvidence.Result("c-ok", "done"), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.AgentError);
    }

    [Fact]
    public async Task Resumed_result_mentioning_a_missing_session_is_not_session_expired()
    {
        var backend = new ClaudeCodeBackend(FakeClaude("""{"type":"result","subtype":"success","is_error":false,"result":"fixed the session not found bug","session_id":"s-1"}"""));

        var evidence = await RunAsync(backend, new BackendRequest("j3", "c3", "more", "") { ResumeSessionId = "s-1" });

        Assert.Contains(new BackendEvidence.Result("c3", "fixed the session not found bug"), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.ProtocolError);
    }

    [Fact]
    public async Task Status_line_from_command_shim_does_not_hide_claude_result()
    {
        var backend = new ClaudeCodeBackend(FakeClaude("""
            mise ~/.config/mise/config.toml tools: claude@2.1.283
            {"type":"result","subtype":"success","is_error":false,"result":"hello","session_id":"s-1"}
            """));

        var evidence = await RunAsync(backend, new BackendRequest("j1", "c1", "hello", ""));

        Assert.Contains(new BackendEvidence.Session("c1", "s-1"), evidence);
        Assert.Contains(new BackendEvidence.Result("c1", "hello"), evidence);
    }

    [Fact]
    public async Task Oversized_non_result_line_does_not_hide_final_result()
    {
        var output = new List<string>();
        var backend = new ClaudeCodeBackend(FakeClaude(
            "{\"type\":\"user\",\"message\":{\"content\":[{\"type\":\"tool_result\",\"content\":\""
            + new string('x', ClaudeCodeBackend.MaxOutputBytes) + "\"}]}}\n"
            + """{"type":"result","subtype":"success","is_error":false,"result":"done"}"""));

        var evidence = await RunAsync(backend, new BackendRequest("j-overflow", "c-overflow", "x", "")
        {
            Output = (stream, bytes) =>
            {
                if (stream == "status")
                {
                    output.Add(System.Text.Encoding.UTF8.GetString(bytes.Span));
                }
            },
        });

        Assert.Contains(new BackendEvidence.Result("c-overflow", "done"), evidence);
        Assert.Contains(output, line => line.Contains("omitted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Oversized_final_result_is_not_accepted()
    {
        var backend = new ClaudeCodeBackend(FakeClaude(
            "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\""
            + new string('x', ClaudeCodeBackend.MaxOutputBytes) + "\"}"));

        var evidence = await RunAsync(backend, new BackendRequest("j-overflow-result", "c-overflow-result", "x", ""));

        Assert.Contains(new BackendEvidence.ProtocolError("backend_malformed_output"), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.Result);
    }

    [Theory]
    [InlineData("""{"type":"result","subtype":"error_max_turns","is_error":true,"session_id":"s-9"}""")]
    [InlineData("not json")]
    public async Task Error_or_malformed_output_is_a_protocol_error(string json)
    {
        var backend = new ClaudeCodeBackend(FakeClaude(json));

        var evidence = await RunAsync(backend, new BackendRequest("j3", "c3", "x", ""));

        Assert.Single(evidence.OfType<BackendEvidence.ProtocolError>());
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.Result);
    }

    [Fact]
    public void Missing_executable_is_not_started()
    {
        var backend = new ClaudeCodeBackend(_dir.File("no-such-claude"));

        Assert.Throws<BackendNotStartedException>(() => backend.Start(new BackendRequest("j4", "c4", "x", "")));
    }

    /// <summary>Opt-in: ATF_REAL_CLAUDE=1 runs one tiny prompt through the real claude CLI.</summary>
    [Fact]
    public async Task Real_claude_answers_and_resumes()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ATF_REAL_CLAUDE") == "1", "set ATF_REAL_CLAUDE=1 to run");
        var backend = new ClaudeCodeBackend();

        var first = await RunAsync(backend, new BackendRequest("r1", "c1", "Reply with exactly the word PONG.", "") { WorkingDirectory = _dir.Path });
        var sessions = first.OfType<BackendEvidence.Session>().ToArray();
        Assert.True(sessions.Length == 1, $"Evidence: {string.Join(", ", first)}");
        var session = sessions[0].SessionId;
        Assert.Contains("PONG", Assert.Single(first.OfType<BackendEvidence.Result>()).Output, StringComparison.OrdinalIgnoreCase);

        var second = await RunAsync(backend, new BackendRequest("r2", "c2", "What word did you just reply with? Answer with only that word.", "") { ResumeSessionId = session, WorkingDirectory = _dir.Path });
        Assert.Contains("PONG", Assert.Single(second.OfType<BackendEvidence.Result>()).Output, StringComparison.OrdinalIgnoreCase);
    }
}
