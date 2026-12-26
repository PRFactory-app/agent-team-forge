using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Backends;

public sealed class PiBackendTests : IDisposable
{
    // Mimics `pi -p --mode json`: records argv in its cwd, echoes stdin as the
    // assistant answer, and switches behaviour on --model.
    const string FakePi = """
        #!/usr/bin/env bash
        printf '%s\n' "$@" > argv.txt
        sid=""; model=""
        while [ $# -gt 0 ]; do
          case "$1" in
            --session-id|--session) sid="$2"; shift ;;
            --model) model="$2"; shift ;;
          esac
          shift
        done
        input="$(cat)"
        echo '{"type":"session","version":3,"id":"'"$sid"'"}'
        echo 'not json noise'
        echo '{"type":"agent_start"}'
        if [ "$model" = openai-codex/hang ]; then sleep 300 & echo $! > child.pid; wait; fi
        echo '{"type":"message_end","message":{"role":"user","content":[{"type":"text","text":"ignored"}]}}'
        if [ "$model" = openai-codex/error ]; then
          echo '{"type":"message_end","message":{"role":"assistant","content":[],"stopReason":"error","errorMessage":"boom"}}'
        else
          echo '{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"echo:'"$input"'"},{"type":"thinking","thinking":"x"},{"type":"text","text":"@'"$(basename "$PWD")"'"}],"stopReason":"stop"}}'
        fi
        echo '{"type":"agent_end","messages":[],"willRetry":false}'
        echo '{"type":"agent_settled"}'
        """;

    readonly TempStateDir _dir = new();
    readonly PiBackend _backend;

    public PiBackendTests()
    {
        var script = _dir.File("pi");
        File.WriteAllText(script, FakePi.ReplaceLineEndings("\n") + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _backend = new PiBackend(script);
    }

    [Fact]
    public async Task New_session_reports_session_ack_result_in_working_directory()
    {
        var evidence = await RunAsync(Request("hello"));

        var session = Assert.IsType<BackendEvidence.Session>(evidence[0]);
        Assert.True(Guid.TryParse(session.SessionId, out _));
        Assert.Equal(
            [
                session,
                new BackendEvidence.Ack("c1"),
                new BackendEvidence.Result("c1", "echo:hello@" + Path.GetFileName(_dir.Path)),
                new BackendEvidence.EndOfOutput(),
            ],
            evidence);
        var argv = File.ReadAllLines(_dir.File("argv.txt"));
        Assert.Equal(["-p", "--mode", "json"], argv[..3]);
        Assert.Contains("--session-id", argv);
        Assert.DoesNotContain("--session", argv);
        Assert.DoesNotContain("hello", argv);
    }

    [Fact]
    public async Task Resume_passes_existing_session_and_model_options()
    {
        var evidence = await RunAsync(Request("again", "model=openai-codex/gpt-6-luna;thinking=low") with { ResumeSessionId = "sess-42" });

        Assert.Equal(new BackendEvidence.Session("c1", "sess-42"), evidence[0]);
        Assert.IsType<BackendEvidence.Result>(evidence[2]);
        var argv = File.ReadAllLines(_dir.File("argv.txt"));
        Assert.Equal(["--session", "sess-42"], argv.SkipWhile(a => a != "--session").Take(2));
        Assert.Equal(["--model", "openai-codex/gpt-6-luna"], argv.SkipWhile(a => a != "--model").Take(2));
        Assert.Equal(["--thinking", "low"], argv.SkipWhile(a => a != "--thinking").Take(2));
        Assert.DoesNotContain("--session-id", argv);
    }

    [Theory]
    [InlineData("effort=ultra")]
    [InlineData("thinking=invalid")]
    public void UnknownThinkingLevelIsOmitted(string options)
    {
        var args = PiBackend.BuildArguments(Request("task", options));
        Assert.DoesNotContain("--thinking", args);
    }

    // T21
    [Theory]
    [InlineData("\"errorMessage\":\"boom\",", "Pi: boom")]
    [InlineData("", "Pi: turn failed")]
    public void Assistant_error_is_an_agent_error_with_pi_text(string errorMessage, string text)
    {
        var turn = new PiBackend.TurnState();
        var message = System.Text.Encoding.UTF8.GetBytes(
            "{\"type\":\"message_end\",\"message\":{\"role\":\"assistant\",\"content\":[]," + errorMessage + "\"stopReason\":\"error\"}}");

        Assert.Empty(turn.Observe(message, "c1"));
        Assert.Equal(new BackendEvidence.AgentError("agent_api_error", text, TurnEnded: true),
            Assert.Single(turn.Observe("""{"type":"agent_settled"}"""u8.ToArray(), "c1")));
    }

    // T23
    [Fact]
    public void Aborted_and_recovered_turns_keep_their_result()
    {
        var settled = """{"type":"agent_settled"}"""u8.ToArray();
        static byte[] Message(string stop, string text) => System.Text.Encoding.UTF8.GetBytes(
            "{\"type\":\"message_end\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}],\"stopReason\":\"" + stop + "\"}}");

        var aborted = new PiBackend.TurnState();
        Assert.Empty(aborted.Observe(Message("aborted", ""), "c1"));
        Assert.Equal(new BackendEvidence.ProtocolError("pi_aborted"), Assert.Single(aborted.Observe(settled, "c1")));

        var recovered = new PiBackend.TurnState();
        Assert.Empty(recovered.Observe(Message("error", ""), "c1"));
        Assert.Empty(recovered.Observe(Message("stop", "done"), "c1"));
        Assert.Equal(new BackendEvidence.Result("c1", "done"), Assert.Single(recovered.Observe(settled, "c1")));
    }

    // T22
    [Fact]
    public async Task Unknown_model_before_a_turn_is_a_proven_launch_failure()
    {
        var script = _dir.File("pi-unknown-model");
        File.WriteAllText(script, UnknownProvider);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var evidence = await RunAsync(Request("x"), new PiBackend(script));

        var failure = Assert.IsType<BackendEvidence.NotStarted>(Assert.Single(evidence));
        Assert.Contains("Error: Model \"nosuchprovider/foo\" not found.", failure.Details, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', failure.Details);
    }

    const string UnknownProvider = """
        #!/bin/sh
        cat > /dev/null
        printf '\033[31mError: Model "nosuchprovider/foo" not found. Use --list-models.\033[0m\n' >&2
        exit 1

        """;

    // T14
    [Fact]
    public async Task Wrong_model_ends_the_job_failed_with_pi_error_in_get_job()
    {
        var script = _dir.File("pi-wrong-model");
        File.WriteAllText(script, """
            #!/bin/sh
            case "$*" in
              *nosuchprovider/foo*) cat > /dev/null; echo 'Error: Model "nosuchprovider/foo" not found.' >&2; exit 1 ;;
            esac
            cat > /dev/null
            echo '{"type":"agent_start"}'
            echo '{"type":"message_end","message":{"role":"assistant","content":[],"stopReason":"error","errorMessage":"404 model not found"}}'
            echo '{"type":"agent_settled"}'

            """.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var fixture = new JobFixture();
        var accept = new AcceptJob(fixture.Store, JobFixture.Operator, fixture.Limits, fixture.TestProfile, fixture.Admission,
            ["pi"], _ => []);
        JobView Submit(string key, string model) =>
            accept.Execute(new SubmitJobRequest(key, "task", null, false) { Backend = "pi", Model = model }).Job!;
        using var dispatcher = new DispatchJob(fixture.Store, new BackendCatalog().Register("pi", () => new PiBackend(script)),
            fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        var provider = Submit("provider", "nosuchprovider/foo");
        var model = Submit("model", "openai-codex/no-such-model");
        var waiting = Submit("waiting", "openai-codex/other");

        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);

        foreach (var (job, reason, text) in new[]
        {
            (provider, "backend_not_started", "Model \"nosuchprovider/foo\" not found."),
            (model, "agent_api_error", "Pi: 404 model not found"),
        })
        {
            var read = fixture.Get().Execute(job.JobId).Job!;
            Assert.Equal(("failed", reason), (read.Status, read.ReasonCode));
            Assert.Contains(text, read.Result, StringComparison.Ordinal);
            Assert.Equal(JobErrors.NotFound, fixture.Get(new("someone-else", "spike-team", "fake-agent")).Execute(job.JobId).Error);
        }
        Assert.Equal("queued", fixture.Get().Execute(waiting.JobId).Job!.Status);
    }

    [Fact]
    public void Assistant_usage_limit_is_terminal_rate_limit_error()
    {
        var turn = new PiBackend.TurnState();
        var message = System.Text.Encoding.UTF8.GetBytes("""
            {"type":"message_end","message":{"role":"assistant","content":[],"stopReason":"error","errorMessage":"usage limit reached; resets at 2026-09-27T18:20:00Z"}}
            """);

        Assert.Empty(turn.Observe(message, "c1"));
        Assert.Equal(new BackendEvidence.AgentError("agent_rate_limited", "usage limit reached; resets at 2026-09-27T18:20:00Z"),
            Assert.Single(turn.Observe("""{"type":"agent_settled"}"""u8.ToArray(), "c1")));
    }

    [Fact]
    public void Assistant_message_without_agent_settled_is_not_a_result()
    {
        var turn = new PiBackend.TurnState();
        var message = System.Text.Encoding.UTF8.GetBytes("""
            {"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"partial"}],"stopReason":"stop"}}
            """);

        Assert.Empty(turn.Observe(message, "c1"));
        Assert.Equal(new BackendEvidence.ProtocolError("pi_not_settled"), turn.FinishAtEndOfOutput());
    }

    [Fact]
    public async Task Unknown_option_before_a_turn_is_a_proven_launch_failure()
    {
        var script = _dir.File("pi-unknown-option");
        File.WriteAllText(script, "#!/usr/bin/env bash\necho 'Error: Unknown option: --mcp-config' >&2\nexit 1\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var evidence = await RunAsync(Request("x"), new PiBackend(script));

        var failure = Assert.Single(evidence);
        Assert.Contains("Unknown option: --mcp-config", Assert.IsType<BackendEvidence.NotStarted>(failure).Details);
    }

    [Fact]
    public async Task Missing_api_key_is_login_required_and_names_the_reason_last()
    {
        // Captured from `pi -p --mode json` with no credentials (HOME without ~/.pi/agent/auth.json).
        var script = _dir.File("pi-signed-out");
        File.WriteAllText(script, """
            #!/usr/bin/env bash
            cat > /dev/null
            echo "Warning: No project session found with id 'b881f901'; creating a new session with that id." >&2
            echo '{"type":"session","version":3,"id":"b881f901-e15b-47ba-b8e4-7d64703e7a4a"}'
            printf '%s\n' 'No API key found for the selected model.' '' 'Use /login to log into a provider via OAuth or API key. See:' '  /opt/pi/docs/providers.md' '  /opt/pi/docs/models.md' >&2
            exit 1

            """.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        List<string> log = [];
        var request = Request("x") with
        {
            Output = (stream, bytes) => { lock (log) { log.Add(stream + ":" + System.Text.Encoding.UTF8.GetString(bytes.Span)); } },
        };

        var evidence = await RunAsync(request, new PiBackend(script));

        var login = Assert.IsType<BackendEvidence.AgentError>(evidence[^1]);
        Assert.Equal("agent_login_required", login.Code);
        Assert.Contains("No API key found for the selected model.", login.Details, StringComparison.Ordinal);
        Assert.DoesNotContain("docs", login.Details, StringComparison.Ordinal);
        // The reason is logged after the CLI's last stderr line (a docs path), so it is the latest activity.
        var reason = log.FindIndex(line => line.StartsWith("status:Pi has no login", StringComparison.Ordinal));
        Assert.True(reason > log.FindLastIndex(line => line.StartsWith("stderr:", StringComparison.Ordinal) && line.Length > "stderr:".Length));
    }

    [Fact]
    public async Task Settled_turn_completes_even_when_stderr_or_reply_mentions_a_missing_key()
    {
        var script = _dir.File("pi-mentions-login");
        File.WriteAllText(script, """
            #!/usr/bin/env bash
            cat > /dev/null
            echo 'No API key found for the selected model.' >&2
            echo '{"type":"agent_start"}'
            echo '{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"No API key found; use /login"}],"stopReason":"stop"}}'
            echo '{"type":"agent_settled"}'

            """.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var evidence = await RunAsync(Request("x"), new PiBackend(script));

        Assert.Contains(new BackendEvidence.Result("c1", "No API key found; use /login"), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.AgentError);
    }

    [Theory]
    [InlineData("\"npm:pi-mcp-adapter\"")]
    [InlineData("{\"source\":\"npm:pi-mcp-adapter\"}")]
    [InlineData("\"npm:pi-mcp-adapter@7.0.1\"")]
    [InlineData("{\"source\":\"npm:pi-mcp-adapter@7.0.1\"}")]
    public void Adapter_detection_accepts_pi_package_sources(string package)
    {
        var home = _dir.File("home");
        var settings = Path.Combine(home, ".pi", "agent", "settings.json");
        Assert.False(PiMcpAdapter.IsInstalled(home));
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, "{\"packages\":[" + package + "]}");

        Assert.True(PiMcpAdapter.IsInstalled(home));
    }

    [Theory]
    [InlineData("\"npm:pi-mcp-adapter-fork\"")]
    [InlineData("\"npm:other-pi-mcp-adapter@1.0.0\"")]
    public void Adapter_detection_rejects_other_packages(string package)
    {
        var home = _dir.File("home");
        var settings = Path.Combine(home, ".pi", "agent", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, "{\"packages\":[" + package + "]}");

        Assert.False(PiMcpAdapter.IsInstalled(home));
    }

    [Fact]
    public void Settled_turn_without_assistant_message_has_empty_result_unless_a_line_was_skipped()
    {
        var settled = System.Text.Encoding.UTF8.GetBytes("""{"type":"agent_settled"}""");
        var empty = new PiBackend.TurnState();
        Assert.Equal([new BackendEvidence.Result("c1", "")], empty.Observe(settled, "c1"));

        var skipped = new PiBackend.TurnState();
        skipped.MarkSkippedLine();
        Assert.Equal([new BackendEvidence.ProtocolError("backend_malformed_output")], skipped.Observe(settled, "c1"));
    }

    [Fact]
    public async Task Oversized_tool_event_does_not_hide_final_answer()
    {
        var output = _dir.File("large.jsonl");
        File.WriteAllLines(output,
        [
            """{"type":"session","id":"s1"}""",
            """{"type":"agent_start"}""",
            "{\"type\":\"tool_execution_end\",\"result\":\"" + new string('x', PiBackend.MaxLineBytes) + "\"}",
            """{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"done"}]}}""",
            """{"type":"agent_settled"}""",
        ]);
        var script = _dir.File("pi-large");
        File.WriteAllText(script, "#!/usr/bin/env bash\ncat >/dev/null\ncat '" + output + "'\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var evidence = await RunAsync(Request("x"), new PiBackend(script));

        Assert.Contains(new BackendEvidence.Result("c1", "done"), evidence);
    }

    [Fact]
    public async Task Terminate_kills_the_owned_process_tree()
    {
        await using var run = _backend.Start(Request("x", "model=hang"));
        await run.DeliverAsync(CancellationToken.None);
        await Bounded.Until(() => File.Exists(_dir.File("child.pid")) && File.ReadAllText(_dir.File("child.pid")).Trim().Length > 0, "grandchild pid");
        var grandchild = int.Parse(File.ReadAllText(_dir.File("child.pid")).Trim());

        run.TerminateOwnedChild();

        await Bounded.Until(() => !IsAlive(grandchild), "grandchild exit");
    }

    [Fact]
    public void Missing_executable_is_not_started()
    {
        var backend = new PiBackend(_dir.File("no-such-pi"));

        Assert.Throws<BackendNotStartedException>(() => backend.Start(Request("x")));
    }

    [Fact]
    public async Task Real_pi_new_and_resumed_session()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ATF_REAL_PI") == "1", "set ATF_REAL_PI=1 to run against the installed pi");
        var backend = new PiBackend();
        var options = "model=openai-codex/gpt-6-luna;thinking=low";

        var first = await RunAsync(new BackendRequest("j1", "c1", "Remember the word KUMQUAT. Reply with exactly: OK", options) { WorkingDirectory = _dir.Path }, backend);
        var session = Assert.Single(first.OfType<BackendEvidence.Session>());
        Assert.Contains(first, e => e is BackendEvidence.Result);

        var second = await RunAsync(new BackendRequest("j2", "c2", "Which word did I ask you to remember? Reply with the word only.", options) { WorkingDirectory = _dir.Path, ResumeSessionId = session.SessionId }, backend);
        var result = Assert.Single(second.OfType<BackendEvidence.Result>());
        Assert.Contains("KUMQUAT", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    BackendRequest Request(string instruction, string options = "") =>
        new("j1", "c1", instruction, options) { WorkingDirectory = _dir.Path };

    async Task<List<BackendEvidence>> RunAsync(BackendRequest request, PiBackend? backend = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var run = (backend ?? _backend).Start(request);
        await run.DeliverAsync(timeout.Token);
        List<BackendEvidence> evidence = [];
        await foreach (var item in run.ReadEvidenceAsync(timeout.Token))
        {
            evidence.Add(item);
        }

        return evidence;
    }

    static bool IsAlive(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public void Dispose() => _dir.Dispose();
}
