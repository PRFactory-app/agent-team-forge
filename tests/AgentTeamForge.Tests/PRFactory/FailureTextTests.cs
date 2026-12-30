using System.Text.Json;
using System.Text.RegularExpressions;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>The text of a failed step: the code, the clean message of the run that failed, and nothing else.</summary>
public sealed class FailureTextTests : IDisposable
{
    const string Folder = "docs/tickets/PRF-1";
    const string ThreadId = "0199a213-81c0-7800-8aa1-bbab2a035a53";
    static readonly BoundPrincipal Connector = new("prfactory", "connector", "connector-lead");
    static readonly string[] PasswordParts = ["pa55", "aaaa", "bbbb", "cccc"];
    readonly TempStateDir _state = new();
    readonly List<string> _observed = [];

    public void Dispose() => _state.Dispose();

    static PRFactoryWorkItem Item(PRFactoryAgentType agent = PRFactoryAgentType.Codex) => new()
    {
        Id = Guid.NewGuid(),
        Type = "CodeReview",
        TicketKey = "PRF-1",
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        ReadOnly = true,
        TicketArtefactFolder = Folder,
        AgentType = agent,
        Model = agent switch
        {
            PRFactoryAgentType.Antigravity => "hydrogen",
            PRFactoryAgentType.ClaudeCode => "opus",
            PRFactoryAgentType.PiAgent => "openai-codex/gpt",
            _ => null,
        },
        Effort = agent == PRFactoryAgentType.Antigravity ? PRFactoryEffort.XHigh : PRFactoryEffort.High,
        Prompt = "Review it",
    };

    static string Backend(PRFactoryAgentType agent) => agent switch
    {
        PRFactoryAgentType.ClaudeCode => "claude",
        PRFactoryAgentType.Codex => "codex",
        PRFactoryAgentType.PiAgent => "pi",
        PRFactoryAgentType.CursorCli => "cursor",
        PRFactoryAgentType.Droid => "droid",
        _ => BackendCatalog.Antigravity,
    };

    string Script(string body)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake agent is a POSIX shell script.");
        var path = _state.File("cli-" + Guid.NewGuid().ToString("N"));
        FakeExecutable.Write(path, "#!/bin/sh\n" + body.ReplaceLineEndings("\n") + "\n");
        return path;
    }

    /// <summary>A script that reads the prompt and prints these lines.</summary>
    string Prints(IEnumerable<string> lines, string before = "", int exit = 0)
    {
        var file = _state.File("out-" + Guid.NewGuid().ToString("N"));
        File.WriteAllLines(file, lines);
        return Script($"cat > /dev/null\n{before}\ncat '{file}'\nexit {exit}");
    }

    string Codex(params string[] events) => Prints([$$"""{"type":"thread.started","thread_id":"{{ThreadId}}"}""", .. events]);

    static string Json(string text) => "\"" + System.Text.Json.JsonEncodedText.Encode(text) + "\"";

    static string CodexFailed(string message) => """{"type":"turn.failed","error":{"message":""" + Json(message) + "}}";

    static string CodexError(string message) => $$"""{"type":"error","message":{{Json(message)}}}""";

    static string ClaudeError(string? category, string? text) => """{"type":"assistant","is_api_error_message":true,"""
        + (category is null ? "" : "\"error\":" + Json(category) + ",")
        + "\"message\":{\"content\":[" + (text is null ? "" : "{\"type\":\"text\",\"text\":" + Json(text) + "}") + "]}}";

    static string ClaudeResultError(string result = "failed") =>
        $$"""{"type":"result","subtype":"success","is_error":true,"result":{{Json(result)}},"session_id":"s-1"}""";

    static ScriptedBackend Fails(string code, string text) => new(r =>
        [new BackendEvidence.Ack(r.Correlation), new BackendEvidence.AgentError(code, text, TurnEnded: true), new BackendEvidence.EndOfOutput()]);

    static async Task<PRFactoryWorkItems> Accept(ChainHarness h, string backend)
    {
        var accept = new AcceptJob(h.Store, Connector, new SpikeLimits(), true, new AdmissionGate(), [backend],
            _ => backend == BackendCatalog.Antigravity ? ["gemini-4-hydrogen-high", "gemini-4-hydrogen-xhigh"] : []);
        var adapter = h.Adapter(submit: accept.Execute);
        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);
        return adapter;
    }

    async Task Dispatch(ChainHarness h, string backend, IJobBackend agent, AccountAdmission? accounts = null)
    {
        using var dispatcher = new DispatchJob(h.Store, new BackendCatalog().Register(backend, () => agent),
            new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), h.Logs.Add);
        dispatcher.AgentErrorObserved = (job, code, details) =>
        {
            _observed.Add(details ?? "");
            if (accounts is not null)
            {
                Assert.False(accounts.ParkIfLimited(job.JobId, job.Backend, PRFactoryWorkItems.DefaultAccount, job.SessionId,
                    AccountAdmission.EvidenceCode(job.Backend, code), details, DateTimeOffset.UtcNow));
            }
        };
        while (h.Store.BeginNextAttempt() is { } claim)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await dispatcher.RunAttemptAsync(claim, deadline.Token);
        }
    }

    /// <summary>Accepts the item, runs its one job on the backend and reports the end.</summary>
    async Task<ChainHarness> Run(IJobBackend agent, PRFactoryAgentType type = PRFactoryAgentType.Codex)
    {
        var h = new ChainHarness(Item(type));
        var adapter = await Accept(h, Backend(type));
        await Dispatch(h, Backend(type), agent);
        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);
        return h;
    }

    static JsonElement Failure(ChainHarness h) => JsonElement.Parse(Assert.Single(h.Server.Failures));

    static string ErrorMessage(ChainHarness h) => Failure(h).GetProperty("errorMessage").GetString()!;

    static JobRecord Job(ChainHarness h) => Assert.Single(h.Store.ListJobs("prfactory", "connector", 10));

    /// <summary>The text before the part that names the job.</summary>
    static string Text(string error)
    {
        var at = error.IndexOf(". Lead job: ", StringComparison.Ordinal);
        Assert.True(at >= 0, error);
        return error[..at];
    }

    static void AssertNotRetried(ChainHarness h)
    {
        Assert.False(Failure(h).GetProperty("shouldRetry").GetBoolean());
        Assert.Equal("", Failure(h).GetProperty("errorDetails").GetString());
        Assert.Equal(h.Server.Item.LeaseToken, Failure(h).GetProperty("leaseToken").GetGuid());
    }

    static void AssertCodeOnly(ChainHarness h, string code)
    {
        var job = Job(h);
        Assert.Matches("^" + Regex.Escape($"{code}. Lead job: {job.JobId}; worktree: ") + @".+; inspect local job results and logs$", ErrorMessage(h));
        AssertNotRetried(h);
    }

    // T01
    [Fact]
    public async Task Signed_out_codex_review_shows_the_code_and_the_login_step()
    {
        using var h = await Run(new CodexExecBackend(Codex(CodexFailed("unexpected status 401 Unauthorized: token expired"))));

        Assert.StartsWith("agent_login_required: ", ErrorMessage(h), StringComparison.Ordinal);
        Assert.Contains("codex login", ErrorMessage(h), StringComparison.Ordinal);
        AssertNotRetried(h);
        Assert.Empty(h.Server.Completions);
    }

    // T02
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Claude exits directly after the error event.
    public async Task Claude_provider_error_shows_its_message_on_the_step(bool finalResult)
    {
        var error = ClaudeError("server_error", "Provider overloaded, request req_1");
        var claude = Prints(finalResult ? [error, ClaudeResultError()] : [error]);

        using var h = await Run(new ClaudeCodeBackend(claude), PRFactoryAgentType.ClaudeCode);

        Assert.StartsWith("agent_api_error: Provider overloaded, request req_1", ErrorMessage(h), StringComparison.Ordinal);
        Assert.DoesNotContain("Claude API error:", ErrorMessage(h), StringComparison.Ordinal);
        Assert.Equal((JobStatus.Failed, "agent_api_error"), (Job(h).Status, Job(h).ReasonCode));
        AssertNotRetried(h);
    }

    // T03
    [Theory]
    [InlineData("claude", "agent_api_error")]
    [InlineData("codex", "codex_turn_failed")]
    [InlineData("pi", "agent_api_error")]
    [InlineData("cursor-result", "agent_error")]
    [InlineData("droid-result", "agent_error")]
    [InlineData("cursor-exit", "cursor-agent_error")]
    [InlineData("droid-exit", "droid_error")]
    [InlineData("antigravity", "antigravity_error")]
    [InlineData("claude-interactive", "agent_api_error")]
    [InlineData("codex-interactive", "agent_api_error")]
    [InlineData("pi-interactive", "agent_login_required")]
    [InlineData("codex-policy-interactive", "provider_policy_block")]
    public async Task Failed_run_reports_code_and_message_for_each_backend(string row, string code)
    {
        var message = "model unavailable " + row;
        var result = $$"""{"type":"result","subtype":"success","is_error":true,"result":"{{message}}","session_id":"s"}""";
        var (agent, type) = row switch
        {
            "claude" => ((IJobBackend)new ClaudeCodeBackend(Prints([ClaudeError("server_error", message), ClaudeResultError()])), PRFactoryAgentType.ClaudeCode),
            "codex" => (new CodexExecBackend(Codex(CodexFailed(message))), PRFactoryAgentType.Codex),
            "pi" => (new PiBackend(Script($$$"""
                sid=""
                while [ $# -gt 0 ]; do case "$1" in --session-id|--session) sid="$2"; shift ;; esac; shift; done
                cat > /dev/null
                echo '{"type":"session","version":3,"id":"'"$sid"'"}'
                echo '{"type":"agent_start"}'
                echo '{"type":"message_end","message":{"role":"assistant","content":[],"stopReason":"error","errorMessage":"{{{message}}}"}}'
                echo '{"type":"agent_settled"}'
                """)), PRFactoryAgentType.PiAgent),
            "cursor-result" => (new CursorCliBackend(Prints([result])), PRFactoryAgentType.CursorCli),
            "droid-result" => (new DroidBackend(Prints([result])), PRFactoryAgentType.Droid),
            "cursor-exit" => (new CursorCliBackend(Prints([result], exit: 1)), PRFactoryAgentType.CursorCli),
            "droid-exit" => (new DroidBackend(Prints([result], exit: 1)), PRFactoryAgentType.Droid),
            "antigravity" => (new AntigravityBackend(Prints([$$$"""{"event":"result","result":{"status":"ERROR","error":"{{{message}}}"}}"""])), PRFactoryAgentType.Antigravity),
            "claude-interactive" => (FromTranscript(InteractiveAgentKind.Claude, message), PRFactoryAgentType.ClaudeCode),
            "codex-interactive" => (FromTranscript(InteractiveAgentKind.Codex, message), PRFactoryAgentType.Codex),
            "codex-policy-interactive" => (FromTranscript(InteractiveAgentKind.Codex, message, "cyber_policy"), PRFactoryAgentType.Codex),
            _ => (new HerdrInteractiveBackend(new SignedOutPi(message), new NoTranscript(), InteractiveAgentKind.Pi, Path.GetTempPath()),
                PRFactoryAgentType.PiAgent),
        };

        using var h = await Run(agent, type);

        Assert.StartsWith(code + ": ", ErrorMessage(h), StringComparison.Ordinal);
        Assert.Contains(message, ErrorMessage(h), StringComparison.Ordinal);
        if (row == "codex-policy-interactive") { AssertNotRetried(h); }
    }

    [Theory]
    [InlineData("background_wait_expired")]
    [InlineData("backend_timeout")]
    public async Task Unfinished_background_wait_shows_its_reason_on_the_step(string code)
    {
        using var h = await Run(Fails(code, "The background task did not report back."), PRFactoryAgentType.ClaudeCode);

        Assert.StartsWith(code + ": The background task did not report back.", ErrorMessage(h), StringComparison.Ordinal);
    }

    /// <summary>The code and message that the interactive reader takes from a native transcript.</summary>
    ScriptedBackend FromTranscript(InteractiveAgentKind kind, string? message, string? codexErrorInfo = null)
    {
        var root = _state.File("native-" + Guid.NewGuid().ToString("N"));
        var cwd = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var encoded = new string([.. cwd.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        var directory = Directory.CreateDirectory(kind == InteractiveAgentKind.Claude
            ? Path.Combine(root, "claude", "projects", encoded) : Path.Combine(root, "codex", "sessions", "2026", "09", "26"));
        var reader = new InteractiveTranscriptReader(name => name switch
        {
            "HOME" => Path.Combine(root, "home"),
            "CLAUDE_CONFIG_DIR" => Path.Combine(root, "claude"),
            "CODEX_HOME" => Path.Combine(root, "codex"),
            _ => null,
        });
        File.WriteAllLines(Path.Combine(directory.FullName, kind == InteractiveAgentKind.Claude ? "session.jsonl" : "rollout-test.jsonl"),
            kind == InteractiveAgentKind.Claude
            ? [
                """{"type":"user","isSidechain":false,"sessionId":"claude-native","message":{"role":"user","content":""" + Json(AtfPrompt.Task("atf-corr:x")) + "}}",
                """{"type":"assistant","isSidechain":false,"sessionId":"claude-native","isApiErrorMessage":true,"error":"server_error","message":{"role":"assistant","model":"<synthetic>","content":[{"type":"text","text":"""
                    + Json(message!) + "}]}}",
            ]
            : [
                """{"type":"session_meta","payload":{"id":"codex-native","source":"cli"}}""",
                """{"type":"event_msg","payload":{"type":"task_started"}}""",
                """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"atf-corr:x"}]}}""",
                """{"type":"event_msg","payload":{"type":"task_complete","error":{""" + (message is null ? "" : "\"message\":" + Json(message))
                    + (codexErrorInfo is null ? "" : ",\"codex_error_info\":" + Json(codexErrorInfo)) + "}}}",
            ]);
        var launch = new InteractiveLaunch(kind, "atftest", cwd, null, null, Path.Combine(root, "bootstrap"));
        var error = reader.Read(launch, "atf-corr:x", DateTimeOffset.UtcNow)!.ApiError!;
        return Fails(error.Code, error.Message);
    }

    sealed class NoTranscript : IInteractiveTranscriptReader
    {
        public InteractiveTranscript? Read(InteractiveLaunch launch, string correlationMarker, DateTimeOffset started) => null;
        public string? FindPiSessionDirectory(string root, string sessionId) => null;
    }

    /// <summary>Pi refuses the prompt with its sign-in line and records nothing.</summary>
    sealed class SignedOutPi(string line) : IHerdrAgentControl
    {
        public Task StartAsync(InteractiveLaunch launch, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PromptAsync(InteractiveLaunch launch, string prompt, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task InterruptAsync(InteractiveLaunch launch, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<InteractiveAgentStatus> StatusAsync(InteractiveLaunch launch, CancellationToken cancellationToken) =>
            Task.FromResult(InteractiveAgentStatus.Idle);
        public void StopOwned(InteractiveLaunch launch) { }
        public Task<AgentStartupBlockedException?> DeliveryBlockerAsync(InteractiveLaunch launch, CancellationToken cancellationToken) =>
            Task.FromResult<AgentStartupBlockedException?>(new("agent_login_required", line));
    }

    // T04
    [Fact]
    public async Task Codex_failed_turn_ends_failed_and_shows_its_message()
    {
        using var h = await Run(new CodexExecBackend(Codex(CodexError("first problem"), CodexFailed("stream disconnected"))));

        Assert.Equal((JobStatus.Failed, "codex_turn_failed"), (Job(h).Status, Job(h).ReasonCode));
        Assert.Equal("codex_turn_failed: stream disconnected", Text(ErrorMessage(h)));
    }

    // T05
    [Fact]
    public async Task Codex_error_without_a_completed_turn_ends_failed_and_shows_the_last_message()
    {
        using var h = await Run(new CodexExecBackend(Codex(CodexError("first problem"), CodexError("second problem"))));

        Assert.Equal((JobStatus.Failed, "codex_error"), (Job(h).Status, Job(h).ReasonCode));
        Assert.Equal("codex_error: second problem", Text(ErrorMessage(h)));
    }

    // T06
    [Theory]
    [InlineData("""{"type":"turn.failed"}""", false)]
    [InlineData("""{"type":"turn.failed","error":null}""", false)]
    [InlineData("""{"type":"turn.failed","error":"text"}""", false)]
    [InlineData("""{"type":"turn.failed","error":{"message":""}}""", false)]
    [InlineData("""{"type":"turn.failed","error":{}}""", true)]
    public async Task Codex_failed_turn_without_a_message_shows_only_the_code(string failed, bool earlierError)
    {
        using var h = await Run(new CodexExecBackend(Codex(earlierError ? [CodexError("earlier retry"), failed] : [failed])));

        Assert.Equal(JobStatus.Failed, Job(h).Status);
        Assert.Null(Job(h).ResultText);
        AssertCodeOnly(h, "codex_turn_failed");
        Assert.DoesNotContain("earlier retry", ErrorMessage(h), StringComparison.Ordinal);
    }

    // T07
    [Fact]
    public async Task Codex_error_before_a_completed_turn_is_not_a_failure()
    {
        var lines = new[]
        {
            $$"""{"type":"thread.started","thread_id":"{{ThreadId}}"}""",
            CodexError("retry that worked"),
            """{"type":"item.completed","item":{"type":"agent_message","text":"reviewed"}}""",
            """{"type":"turn.completed"}""",
        };
        var codex = Prints(lines, $"mkdir -p {Folder}\necho 'Verdict: approved' > {Folder}/code-review-1.md");

        using var h = await Run(new CodexExecBackend(codex));

        Assert.Equal(JobStatus.Completed, Job(h).Status);
        Assert.Single(h.Server.Completions);
        Assert.Empty(h.Server.Failures);
    }

    // T08
    [Theory]
    [InlineData("API key: abc123xyz was rejected", "API key: [redacted] was rejected")]
    [InlineData("Invalid API key 'abc123xyz' for this account", "Invalid API key [redacted] for this account")]
    [InlineData("Invalid API key provided \"abc123xyz\" for this account", "Invalid API key provided [redacted] for this account")]
    [InlineData("Incorrect key {sk} used", "Incorrect key [redacted] used")]
    [InlineData("Rejected Bearer abc123xyz", "Rejected Bearer [redacted]")]
    [InlineData("Rejected Bearer \"token\"", "Rejected Bearer [redacted]")]
    [InlineData("Rejected Bearer \"or\"", "Rejected Bearer [redacted]")]
    [InlineData("Invalid bearer token abc123xyz", "Invalid bearer [redacted]")]
    [InlineData("Rejected Bearer abcdefghij0123456789abcdefghij0123456789", "Rejected Bearer [redacted]")]
    [InlineData("Cannot open https://user:pa55word@example.test/v1", "Cannot open https://example.test/v1")]
    [InlineData("Key \u001b[31m{sk} failed", "Key [redacted] failed")]
    [InlineData("task-1234567890abcdefgh stopped", "task-1234567890abcdefgh stopped")]
    [InlineData("Missing bearer or basic authentication", "Missing bearer or basic authentication")]
    public async Task Credentials_are_removed_and_the_other_text_stays(string message, string expected)
    {
        var key = "sk-" + "test1234567890abcdef";

        using var h = await Run(Fails("agent_api_error", message.Replace("{sk}", key, StringComparison.Ordinal)));

        Assert.Equal("agent_api_error: " + expected, Text(ErrorMessage(h)));
        Assert.Equal(expected, Job(h).ResultText);
    }

    // T10
    [Theory]
    [InlineData("codex")]
    [InlineData("cursor")]
    [InlineData("antigravity")]
    [InlineData("long-path")]
    public async Task Long_message_is_cut_to_2000_characters_after_credentials_are_removed(string row)
    {
        var type = row switch
        {
            "cursor" => PRFactoryAgentType.CursorCli,
            "antigravity" => PRFactoryAgentType.Antigravity,
            _ => PRFactoryAgentType.Codex,
        };
        string Stderr()
        {
            // The password starts before character 4096 of stderr and ends after it.
            var file = _state.File("stderr");
            File.WriteAllText(file, "boom" + new string(' ', 4076) + "https://u:aaaaaaaaaabbbbbbbbbbcccccccccc@example.test/x");
            return $"cat '{file}' >&2";
        }
        IJobBackend agent = row switch
        {
            "cursor" => new CursorCliBackend(Prints([], Stderr(), exit: 1)),
            "antigravity" => new AntigravityBackend(Prints([], Stderr(), exit: 1)),
            _ => new CodexExecBackend(Codex(CodexFailed(string.Concat(Enumerable.Repeat("see https://u:pa55word@example.test/v1 ", 200))))),
        };
        using var h = new ChainHarness(Item(type));
        if (row == "long-path")
        {
            h.WorkspaceRootOverride = Path.Combine([_state.Path, .. Enumerable.Range(0, 6).Select(i => new string((char)('k' + i), 180))]);
        }
        var adapter = await Accept(h, Backend(type));
        await Dispatch(h, Backend(type), agent);
        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);

        var error = ErrorMessage(h);
        Assert.True(error.Length <= 2000, $"{error.Length} characters");
        Assert.StartsWith(row switch { "cursor" => "cursor-agent_error: ", "antigravity" => "antigravity_error: ", _ => "codex_turn_failed: " },
            error, StringComparison.Ordinal);
        Assert.Contains(Job(h).JobId, error, StringComparison.Ordinal);
        Assert.All(PasswordParts, part => Assert.DoesNotContain(part, error, StringComparison.Ordinal));
        if (row is "cursor" or "antigravity") { Assert.Contains("[… text removed …]", error, StringComparison.Ordinal); }
        else { Assert.Matches(@"\[… \d+ characters removed …\]", error); }
        if (row == "long-path") { Assert.DoesNotContain("kkkkkkkkkk", error, StringComparison.Ordinal); }
    }

    // T11
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_output_is_not_in_the_failure_text(bool cancelled)
    {
        using var h = new ChainHarness(Item(cancelled ? PRFactoryAgentType.Codex : PRFactoryAgentType.ClaudeCode));
        var backend = cancelled ? "codex" : "claude";
        var adapter = await Accept(h, backend);
        if (cancelled)
        {
            var (job, run) = h.StartOne();
            Assert.True(h.Store.Complete(run, "ORDINARY_OUTPUT"));
            SetStatus(h, job.JobId, "cancelled");
        }
        else
        {
            var claude = Prints([
                """{"type":"assistant","message":{"content":[{"type":"text","text":"ORDINARY_OUTPUT"}]}}""",
                ClaudeError("server_error", "overloaded"),
                ClaudeResultError("ORDINARY_OUTPUT"),
            ]);
            await Dispatch(h, backend, new ClaudeCodeBackend(claude));
        }

        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);

        Assert.DoesNotContain("ORDINARY_OUTPUT", Assert.Single(h.Server.Failures), StringComparison.Ordinal);
        if (cancelled) { Assert.Equal("job failed", Text(ErrorMessage(h))); }
    }

    static void SetStatus(ChainHarness h, string jobId, string status)
    {
        using var connection = h.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE jobs SET status=$status WHERE job_id=$id";
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$id", jobId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    // T12
    [Theory]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("stopped")]
    [InlineData("codex-interactive")]
    [InlineData("claude")]
    [InlineData("cursor")]
    [InlineData("droid")]
    public async Task Failure_without_a_message_sends_the_same_data_as_before(string row)
    {
        var type = row switch
        {
            "claude" => PRFactoryAgentType.ClaudeCode,
            "cursor" => PRFactoryAgentType.CursorCli,
            "droid" => PRFactoryAgentType.Droid,
            _ => PRFactoryAgentType.Codex,
        };
        using var h = new ChainHarness(Item(type));
        var adapter = await Accept(h, Backend(type));
        if (row == "stopped")
        {
            var (job, _) = h.StartOne();
            h.Stop.Execute(job.JobId);
            Assert.Equal(JobStatus.Cancelled, h.Store.GetJob(job.JobId)!.Status);
        }
        else
        {
            await Dispatch(h, Backend(type), row switch
            {
                "empty" => Fails("agent_api_error", ""),
                "blank" => Fails("agent_api_error", "  \u001b[31m  "),
                "codex-interactive" => FromTranscript(InteractiveAgentKind.Codex, null),
                "claude" => new ClaudeCodeBackend(Prints([ClaudeError(null, null), ClaudeResultError()])),
                "cursor" => new CursorCliBackend(Prints([], exit: 1)),
                _ => new DroidBackend(Prints([], exit: 1)),
            });
        }

        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);

        AssertCodeOnly(h, row switch
        {
            "stopped" => Job(h).ReasonCode ?? "job failed",
            "cursor" => "cursor-agent_error",
            "droid" => "droid_error",
            _ => "agent_api_error",
        });
    }

    // T13
    [Fact]
    public async Task Failed_member_does_not_replace_the_result_of_the_lead()
    {
        var item = Item();
        item.TeamPlan = new PRFactoryTeamPlan
        {
            RecipeName = "review",
            RecipeVersion = 1,
            MaxConcurrentChildren = 2,
            Members =
            [
                new PRFactoryTeamMember { Name = "lead", IsLead = true },
                new PRFactoryTeamMember { Name = "first", Role = "Review", Order = 1 },
                new PRFactoryTeamMember { Name = "second", Role = "Review", Order = 2 },
            ],
        };
        using var h = new ChainHarness(item);
        var adapter = await Accept(h, "codex");
        var agent = new ScriptedBackend(r => r.Instruction.Contains("team member second", StringComparison.Ordinal)
            ? [new BackendEvidence.Ack(r.Correlation), new BackendEvidence.AgentError("agent_api_error", "second member broke", TurnEnded: true), new BackendEvidence.EndOfOutput()]
            : [new BackendEvidence.Ack(r.Correlation), new BackendEvidence.Result(r.Correlation,
                r.Instruction.Contains("team member first", StringComparison.Ordinal) ? "FIRST_RESULT" : "LEAD_RESULT"), new BackendEvidence.EndOfOutput()]);
        var review = Path.Combine(h.Workspaces.Get($"{ChainServer.Url}|{item.Id:D}")!.LeadPath, Folder, "code-review.md");
        Directory.CreateDirectory(Path.GetDirectoryName(review)!);
        File.WriteAllText(review, "# Review\n\nLooks good.\n");
        await Dispatch(h, "codex", agent);

        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);

        Assert.Empty(h.Server.Failures);
        var uploaded = Assert.Single(h.Server.Artefacts);
        Assert.Contains("second member broke", uploaded, StringComparison.Ordinal);
        Assert.Single(h.Server.Completions);
    }

    // T14
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Usage_limit_report_is_unchanged(bool transcript)
    {
        const string stored = "usage limit reached; resets at 2099-09-27T18:20:00.0000000+00:00";
        var agent = Fails("agent_rate_limited", stored);
        var (text, retryAt) = (stored, "2099-09-27T18:20:00Z");
        if (transcript)
        {
            using var native = new ClaudeApiErrorTranscript();
            native.Write("limit", "server_error", "Authorization: Bearer abc123xyz — session limit reached · resets 3pm (Europe/Berlin)",
                timestamp: "2026-09-27T12:00:00Z");
            var launch = new InteractiveLaunch(InteractiveAgentKind.Claude, "atftest", Environment.CurrentDirectory, null, null, _state.File("bootstrap"));
            var error = native.Reader.Read(launch, "atf-corr:limit", DateTimeOffset.UtcNow)!.ApiError!;
            agent = Fails(error.Code, error.Message);
            (text, retryAt) = ("usage limit reached; resets at 2026-09-27T13:00:00.0000000+00:00", "2026-09-27T13:00:00Z");
        }

        using var h = await Run(agent, transcript ? PRFactoryAgentType.ClaudeCode : PRFactoryAgentType.Codex);

        Assert.Equal("agent_rate_limited: " + text, Text(ErrorMessage(h)));
        Assert.EndsWith("; inspect local job results and logs", ErrorMessage(h), StringComparison.Ordinal);
        Assert.True(Failure(h).GetProperty("shouldRetry").GetBoolean());
        var details = JsonElement.Parse(Failure(h).GetProperty("errorDetails").GetString()!);
        Assert.Equal(retryAt, details.GetProperty("retryNotBeforeUtc").GetString());
    }

    [Fact]
    public async Task Usage_limit_with_an_unknown_zone_reports_an_unknown_reset_time()
    {
        using var native = new ClaudeApiErrorTranscript();
        native.Write("limit", "rate_limit", "session limit reached · resets 3pm (Mars/Olympus)",
            timestamp: "2026-09-27T12:00:00Z");
        var launch = new InteractiveLaunch(InteractiveAgentKind.Claude, "atftest", Environment.CurrentDirectory, null, null, _state.File("bootstrap"));
        var error = native.Reader.Read(launch, "atf-corr:limit", DateTimeOffset.UtcNow)!.ApiError!;

        using var h = await Run(Fails(error.Code, error.Message), PRFactoryAgentType.ClaudeCode);

        Assert.Equal("agent_rate_limited: usage limit reached; reset time unknown", Text(ErrorMessage(h)));
        Assert.DoesNotContain("retryNotBeforeUtc", Failure(h).GetRawText(), StringComparison.Ordinal);
    }

    // T15
    [Fact]
    public async Task Failure_with_a_message_is_not_retried()
    {
        using var h = await Run(Fails("agent_api_error", "provider said no"));

        await h.TickAsync();
        await h.TickAsync();

        Assert.Equal("agent_api_error: provider said no", Text(ErrorMessage(h)));
        AssertNotRetried(h);
        Assert.Single(h.Store.ListJobs("prfactory", "connector", 10));
        Assert.Null(h.Store.BeginNextAttempt());
    }

    // T16
    [Theory]
    [InlineData("turn", "codex_turn_failed", "stream disconnected")]
    [InlineData("error", "codex_error", "second problem")]
    [InlineData("silent", "codex_turn_failed", null)]
    public async Task Failed_codex_job_shows_status_code_and_message_in_get_job(string row, string code, string? message)
    {
        var codex = row switch
        {
            "turn" => Codex(CodexError("first problem"), CodexFailed("stream disconnected")),
            "error" => Codex(CodexError("first problem"), CodexError("second problem")),
            _ => Codex("""{"type":"turn.failed"}"""),
        };
        using var h = await Run(new CodexExecBackend(codex));

        var read = new GetJob(h.Store, Connector).Execute(Job(h).JobId).Job!;

        Assert.Equal((JobStatus.Failed, code, message), (read.Status, read.ReasonCode, read.Result));
        Assert.False(h.Store.IsSessionFenced(read.JobId));
    }

    // T23
    [Fact]
    public async Task Claude_message_that_mentions_a_limit_does_not_park_the_job()
    {
        var claude = Prints([ClaudeError("server_error", "usage limit reached"), ClaudeResultError()]);
        using var h = new ChainHarness(Item(PRFactoryAgentType.ClaudeCode));
        h.Accounts = new AccountAdmission(new AgentTeamForge.DAL.Features.Jobs.AccountWindowStore(h.Database));
        var adapter = await Accept(h, "claude");
        await Dispatch(h, "claude", new ClaudeCodeBackend(claude), h.Accounts);

        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);
        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);
        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);

        Assert.Equal(["Claude API error: server_error"], _observed);
        Assert.Single(h.Store.ListJobs("prfactory", "connector", 10));
        Assert.Equal("agent_api_error: usage limit reached", Text(ErrorMessage(h)));
        AssertNotRetried(h);
    }
}
