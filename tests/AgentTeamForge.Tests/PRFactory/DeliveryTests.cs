using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Usage;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class DeliveryTests
{
    [Fact]
    public async Task Connector_kill_agent_closes_session_with_running_native_child()
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var parent = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        f.Finish(parent, "ready", "native-kill-session");
        f.Commands.Add(new(Guid.NewGuid(), "SendMessage", "lead", "native work"));
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var child = Assert.Single(f.Jobs.ListJobs("prfactory", "connector", 10), j => j.ParentJobId == parent);
        Assert.Equal(child.JobId, f.Jobs.BeginNativeCodexAttempt(_ => true, f.Dir.Path)!.Job.JobId);
        var backend = new AgentTeamForge.Tests.Features.Jobs.NativeCloseBackend { AllowClose = true };
        var close = new StopAgent(f.Jobs, new("prfactory", "connector", "connector-lead"),
            new BackendCatalog().Register("codex", () => backend),
            executionStopped: id => f.Jobs.GetJob(id)?.Status is not (JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation));
        f.CloseOverride = close.CancelAndClose;
        var kill = new PRFactoryCommand(Guid.NewGuid(), "KillAgent", "lead", null);
        f.Commands.Add(kill);
        await f.Adapter().TickAsync(null, CancellationToken.None);
        Assert.True(f.Acks[kill.CommandId].Accepted);
        Assert.True(backend.CloseCalls > 0);
        Assert.Equal("native-kill-session", backend.Session);
        Assert.Equal(JobStatus.Cancelled, f.Jobs.GetJob(child.JobId)!.Status);
        Assert.Equal("released", f.Jobs.NativeAttempt(child.JobId)!.State);
        Assert.DoesNotContain(f.Jobs.GetEvents(child.JobId), e => e.Kind == "native_interrupt_requested");
    }

    [Fact]
    public async Task Registration_poll_and_claim_advertise_single_repository_contract_version()
    {
        using var f = new Fixture();
        await f.Client.RegisterMachineAsync(CancellationToken.None);
        await f.Adapter().TickAsync(null, CancellationToken.None);
        Assert.Equal(["1.0.0", "1.0.0", "1.0.0"], f.Versions);
    }

    [Fact]
    public async Task Managed_output_replays_exact_lost_batch_then_drains_before_completion()
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        var sink = f.Logs.BeginRun(id, "run", "codex");
        sink("stdout", Encoding.UTF8.GetBytes(new string('x', 18000) + "\n"));
        sink("stdout", "https://user:urlsecret1@example.org/a\n"u8.ToArray());
        sink("transcript", "see Bearer transcriptsecret1\n"u8.ToArray());
        sink("stderr", "Bearer stderrsecret1\n"u8.ToArray());
        sink("stdout", "{\"password\":\"jsonsecret1\n"u8.ToArray());
        f.LoseStreamReply = true;
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var lost = f.Bodies[^1];
        f.Finish(id, new string('r', 20000));
        await f.Adapter().TickAsync(null, CancellationToken.None);
        Assert.Equal(lost, f.Bodies[^1]);
        Assert.Null(f.Completion);
        for (var i = 0; i < 10 && f.Completion is null; i++) { await f.Adapter().TickAsync(null, CancellationToken.None); }
        Assert.NotNull(f.Completion);
        var output = string.Concat(f.Lines.Where(l => l.RecordKind == "job-output").OrderBy(l => l.Seq).Select(l => l.Text));
        Assert.Contains(new string('x', 18000), output);
        foreach (var clean in new[] { "[stdout]\nhttps://[redacted]@example.org/a\n", "[transcript]\nsee Bearer [redacted]\n",
            "[stderr]\nBearer [redacted]\n", "[stdout]\n{\"password\":[redacted]\n" })
        {
            Assert.Equal(2, output.Split(clean).Length);
        }
        Assert.DoesNotContain("secret1", output, StringComparison.Ordinal);
        Assert.Equal(new string('r', 20000), string.Concat(f.Lines.Where(l => l.RecordKind == "job-result").Select(l => l.Text)));
        Assert.Equal(f.Lines.Count, f.Lines.Select(l => l.Seq).Distinct().Count());
    }

    [Fact]
    public async Task Managed_send_is_deferred_deduplicated_and_kill_stops_all_turns()
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var parent = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        var send = new PRFactoryCommand(Guid.NewGuid(), "SendMessage", "lead", "follow up");
        f.Commands.Add(send);
        f.LoseAckReply = true;
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var follow = Assert.Single(f.Jobs.ListJobs("prfactory", "connector", 10), j => j.ParentJobId == parent);
        Assert.Equal(JobStatus.Queued, follow.Status);
        await f.Adapter().TickAsync(null, CancellationToken.None);
        Assert.Equal(2, f.Jobs.ListJobs("prfactory", "connector", 10).Count);
        Assert.True(f.Acks[send.CommandId].Accepted);
        var pendingSend = new PRFactoryCommand(Guid.NewGuid(), "SendMessage", "lead", "must not restart after kill");
        f.Commands.Add(pendingSend);
        f.Commands.Add(new(Guid.NewGuid(), "KillAgent", "lead", null));
        await f.Adapter().TickAsync(null, CancellationToken.None);
        Assert.Equal(2, f.Jobs.ListJobs("prfactory", "connector", 10).Count);
        Assert.False(f.Acks[pendingSend.CommandId].Accepted);
        Assert.All(f.Jobs.ListJobs("prfactory", "connector", 10), j => Assert.Equal(JobStatus.Cancelled, j.Status));
        Assert.Equal("failed", f.Teams.Get(Fixture.Url, f.Item.Id)!.State);
    }

    [Fact]
    public async Task Message_after_kill_of_idle_member_does_not_resume_its_session()
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        f.Finish(id, "done");
        var send = new PRFactoryCommand(Guid.NewGuid(), "SendMessage", "lead", "must not restart after kill");
        f.Commands.Add(new(Guid.NewGuid(), "KillAgent", "lead", null));
        f.Commands.Add(send);
        await f.Adapter().TickAsync(null, CancellationToken.None);
        Assert.Single(f.Jobs.ListJobs("prfactory", "connector", 10));
        Assert.Equal("member_closed", f.Acks[send.CommandId].Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_uses_actual_worktree_branch_and_head_only_when_writable(bool readOnly)
    {
        using var f = new Fixture();
        Git(f.Dir.Path, "init");
        Git(f.Dir.Path, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-m", "initial");
        f.Item.ReadOnly = readOnly;
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        var job = f.Jobs.GetJob(id)!;
        Assert.Equal(!readOnly, job.WorktreePath is not null);
        Assert.Null(JobWorktree.Prepare(job, TestContext.Current.CancellationToken));
        var cwd = JobWorktree.WorkingDirectory(job)!;
        Git(cwd, "checkout", "-b", "implementation-result");
        Git(cwd, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-m", "result");
        f.Finish(id, "done");
        await f.Adapter().TickAsync(null, CancellationToken.None);
        Assert.NotNull(f.Completion);
        Assert.Equal(readOnly ? null : "implementation-result", f.Completion.ResultBranch);
        Assert.Equal(readOnly ? null : JobWorktree.Head(cwd), f.Completion.ResultCommitSha);
    }

    [Theory]
    [InlineData(PRFactoryAgentType.ClaudeCode)]
    [InlineData(PRFactoryAgentType.Codex)]
    public async Task Completion_carries_usage_read_from_the_session_it_ran(PRFactoryAgentType agent)
    {
        using var f = new Fixture();
        f.Item.AgentType = agent;
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        var home = f.Dir.File("agent-home");
        if (agent == PRFactoryAgentType.Codex)
        {
            var dir = Directory.CreateDirectory(Path.Combine(home, "sessions", "test")).FullName;
            File.WriteAllText(Path.Combine(dir, "rollout-test-thread.jsonl"), "{\"type\":\"session_meta\",\"payload\":{\"id\":\"thread\",\"source\":\"cli\"}}\n"
                + "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"input_tokens\":200,\"cached_input_tokens\":80,\"output_tokens\":30}}}}\n");
        }
        else
        {
            var dir = Directory.CreateDirectory(Path.Combine(home, "projects", "test")).FullName;
            File.WriteAllText(Path.Combine(dir, "thread.jsonl"),
                "{\"type\":\"assistant\",\"sessionId\":\"thread\",\"isSidechain\":false,\"message\":{\"id\":\"m1\",\"usage\":{\"input_tokens\":10,\"output_tokens\":2,\"cache_read_input_tokens\":3,\"cache_creation_input_tokens\":4}}}\n"
                + "{\"type\":\"assistant\",\"sessionId\":\"thread\",\"isSidechain\":false,\"message\":{\"id\":\"m2\",\"usage\":{\"input_tokens\":10,\"output_tokens\":2,\"cache_read_input_tokens\":3,\"cache_creation_input_tokens\":4}}}\n");
        }
        f.Finish(id, "done", session: "thread");
        await f.Adapter(j => SessionTokenUsage.ReadFinal(j.Backend, j.SessionId!, home, j.Cwd)).TickAsync(null, CancellationToken.None);
        Assert.Equal(agent == PRFactoryAgentType.Codex
            ? new PRFactoryUsageReport(PRFactoryAgentType.Codex, null, 120, 30, 80, null)
            : new PRFactoryUsageReport(PRFactoryAgentType.ClaudeCode, null, 20, 4, 6, 8), f.Completion!.Usage! with { Model = null });
        Assert.Equal(JobOptions.Read(f.Jobs.GetJob(id)!.Options, "model"), f.Completion.Usage.Model);
    }

    [Fact]
    public async Task Completion_with_a_joined_external_member_reports_unknown_figures_but_keeps_lead_metadata()
    {
        using var f = new Fixture();
        f.Item.AgentType = PRFactoryAgentType.ClaudeCode;
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        // The managed lead is fully readable; only the joined external member's spend is invisible to the worker.
        f.Teams.RecordExternal(Fixture.Url, f.Item.Id, "reviewer", "reviewer", "team-1", "ticket", DateTimeOffset.UtcNow.AddHours(1));
        f.Finish(id, "done", session: "thread");
        await f.Adapter(_ => new TokenUsage(10, 2, 3, 4)).TickAsync(null, CancellationToken.None);
        Assert.Equal(new PRFactoryUsageReport(PRFactoryAgentType.ClaudeCode, JobOptions.Read(f.Jobs.GetJob(id)!.Options, "model"),
            null, null, null, null), f.Completion!.Usage);
    }

    static void Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) { start.ArgumentList.Add(arg); }
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Theory]
    [InlineData("turn.failed", "Incorrect key {sk} used", "sk-", null)]
    [InlineData("error", "Rejected Bearer abc123xyz", "abc123xyz", null)]
    [InlineData("turn.failed", "Rejected Bearer \"token\"", "\"token\"", "Rejected Bearer [redacted]")]
    [InlineData("turn.failed", "Invalid API key 'abc123xyz' for this account", "abc123xyz", "Invalid API key [redacted] for this account")]
    public async Task Codex_failure_credential_is_not_in_the_agent_stream(string type, string template, string secret, string? expected)
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        var message = template.Replace("{sk}", "sk-" + "test1234567890abcdef", StringComparison.Ordinal);
        var quoted = "\"" + JsonEncodedText.Encode(message, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";
        var line = type == "error" ? "{\"type\":\"error\",\"message\":" + quoted + "}"
            : "{\"type\":\"turn.failed\",\"error\":{\"message\":" + quoted + "}}";
        var sink = f.Logs.BeginRun(id, "run", "codex");
        // The raw credential crosses byte 8192 of the log, where one page of the stream ends.
        var tag = "[stdout]\n".Length;
        var at = line.IndexOf(secret.Replace("\"", "\\\"", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(at > 0);
        var filler = new string('f', 8192 - (int)f.Logs.Read(id).EndOffset - tag - 1 - tag - at - 4);
        sink("stdout", Encoding.UTF8.GetBytes(filler + "\n" + line + "\n"));
        using var dispatcher = new DispatchJob(f.Jobs, new BackendCatalog().Register("codex", () => new ScriptedBackend(r =>
            [new BackendEvidence.Ack(r.Correlation), new BackendEvidence.AgentError("codex_turn_failed", message), new BackendEvidence.EndOfOutput()])),
            new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(f.Jobs.BeginNextAttempt()!, TestContext.Current.CancellationToken);

        for (var i = 0; i < 10; i++) { await f.Adapter().TickAsync(null, CancellationToken.None); }

        string Joined(string kind) => string.Concat(f.Lines.Where(l => l.RecordKind == kind).OrderBy(l => l.Seq).Select(l => l.Text));
        var output = Joined("job-output");
        var result = Joined("job-result");
        Assert.Contains(filler + "\n", output, StringComparison.Ordinal);
        Assert.All(new[] { output, result }, text =>
        {
            Assert.DoesNotContain("abc123", text, StringComparison.Ordinal);
            Assert.DoesNotContain("test1234", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\"token\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\\\"token", text, StringComparison.Ordinal);
        });
        if (expected is not null)
        {
            Assert.Equal(expected, result);
            Assert.Contains("\"message\":\"" + expected + "\"", output, StringComparison.Ordinal);
        }
        Assert.Equal(f.Lines.Count, f.Lines.Select(l => l.Seq).Distinct().Count());
        Assert.Single(f.Lines, l => l.RecordKind == "job-status" && l.Text.StartsWith(JobStatus.Failed, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Claude_error_event_has_no_credentials_in_the_log_or_the_stream()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var f = new Fixture();
        f.Item.AgentType = PRFactoryAgentType.ClaudeCode;
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        const string message = "before-url https://svc:urlsecret7@example.org/v1 after-url before-header Bearer bearersecret1234567890 after-header body {\"api_key\":\"apikeysecret7\"}";
        var claude = f.Script(
            """{"type":"assistant","is_api_error_message":true,"error":"server_error","message":{"content":[{"type":"text","text":""" + JsonSerializer.Serialize(message, PRFactoryWorkItemJson.Default.String) + "}]}}",
            """{"type":"result","subtype":"success","is_error":true,"result":"failed","session_id":"s-1"}""");

        await f.Run("claude", new ClaudeCodeBackend(claude));
        await f.Drain();

        var log = f.Logs.Read(id).Text;
        var output = f.Joined("job-output");
        string[] secrets = ["urlsecret7", "bearersecret", "apikeysecret7"];
        string[] kept = ["before-url", "https://[redacted]@example.org/v1", "after-url", "before-header", "Bearer [redacted] after-header"];
        Assert.All(new[] { log, output }, text =>
        {
            Assert.All(secrets, secret => Assert.DoesNotContain(secret, text, StringComparison.Ordinal));
            Assert.All(kept, words => Assert.Contains(words, text, StringComparison.Ordinal));
        });
        var logged = Assert.Single(log.Split('\n'), l => l.StartsWith("{\"type\":\"assistant\"", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(logged);
        Assert.True(document.RootElement.GetProperty("is_api_error_message").GetBoolean());
        foreach (var body in f.Bodies)
        {
            Assert.DoesNotContain("secret", body, StringComparison.Ordinal);
            using var batch = JsonDocument.Parse(body);
            Assert.All(batch.RootElement.GetProperty("lines").EnumerateArray(), line =>
            {
                Assert.True(line.TryGetProperty("text", out _));
                Assert.True(line.TryGetProperty("recordKind", out _));
            });
        }
    }

    [Theory]
    [InlineData(false, JobStatus.Completed, null, "Bearer resultsecret1 done")]
    // The stored message of a failed run is without credentials since PRFACTORY-32.
    [InlineData(true, JobStatus.Failed, "agent_api_error", "Bearer [redacted] done")]
    public async Task Credentials_in_output_do_not_change_the_job_outcome(bool failed, string status, string? reason, string stored)
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var f = new Fixture();
        f.Item.AgentType = PRFactoryAgentType.ClaudeCode;
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        var claude = f.Script(
            """{"type":"system","subtype":"init","session_id":"s-9"}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"Bearer outputsecret1"}]}}""",
            failed
                ? """{"type":"assistant","is_api_error_message":true,"error":"server_error","message":{"content":[{"type":"text","text":"Bearer resultsecret1 done"}]}}"""
                : """{"type":"assistant","message":{"content":[]}}""",
            """{"type":"result","subtype":"success","is_error":""" + (failed ? "true" : "false")
                + ""","result":"Bearer resultsecret1 done","session_id":"s-9"}""");

        await f.Run("claude", new ClaudeCodeBackend(claude));

        var job = f.Jobs.GetJob(id)!;
        Assert.Equal((status, reason, stored, "s-9"), (job.Status, job.ReasonCode, job.ResultText, job.SessionId));
        var log = f.Logs.Read(id).Text;
        Assert.Contains("Bearer [redacted]", log, StringComparison.Ordinal);
        Assert.DoesNotContain("secret1", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Line_that_cannot_be_cleaned_is_replaced_and_the_job_continues()
    {
        var diagnostics = new List<string>();
        using var f = new Fixture(diagnostics.Add);
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        var sink = f.Logs.BeginRun(id, "run", "codex");

        sink("stdout", Encoding.UTF8.GetBytes("""{"password":"omitsecret1","text":"\ud83d"}""" + "\nordinary line\n"));
        f.Finish(id, "done");
        await f.Drain();

        var log = f.Logs.Read(id).Text;
        Assert.All(new[] { log, f.Joined("job-output") }, text =>
        {
            Assert.Equal(2, text.Split(OutputText.OmittedLine).Length);
            Assert.DoesNotContain("omitsecret1", text, StringComparison.Ordinal);
            Assert.True(text.IndexOf("ordinary line", StringComparison.Ordinal) > text.IndexOf(OutputText.OmittedLine, StringComparison.Ordinal));
        });
        var entry = Assert.Single(f.Logs.ReadActivity(id, "codex").Entries);
        Assert.Equal(("status", OutputText.OmittedLine), (entry.Kind, entry.Text));
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains(id, diagnostic, StringComparison.Ordinal);
        Assert.Contains("stdout", diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain("omitsecret1", diagnostic, StringComparison.Ordinal);
        Assert.NotNull(f.Completion);
        Assert.Equal(JobStatus.Completed, f.Jobs.GetJob(id)!.Status);
    }

    [Theory]
    [InlineData("log")]
    [InlineData("result")]
    public async Task Credential_at_a_division_point_is_not_in_the_joined_parts(string row)
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        string[] secrets;
        string expected;
        string kind;
        if (row == "log")
        {
            var sink = f.Logs.BeginRun(id, "run", "codex");
            secrets = ["pagedivisionsecret123456"];
            // The raw secret starts 6 bytes before byte 8192 of the log, where one page of the stream ends.
            var filler = new string('f', 8192 - (int)f.Logs.Read(id).EndOffset - "[stdout]\n".Length - " Bearer ".Length - 6);
            sink("stdout", Encoding.UTF8.GetBytes(filler + " Bearer " + secrets[0] + " end\n"));
            expected = f.Logs.Read(id).Text.Split("[stdout]\n")[0] + "[stdout]\n" + filler + " Bearer [redacted] end\n";
            kind = "job-output";
            f.Finish(id, "done");
        }
        else
        {
            secrets = ["firstdivisionsecret1234", "seconddivisionsecret5678"];
            // The first raw secret crosses character 2048 of the result, the second one character 8192.
            var first = new string('a', 2034) + " ";
            var between = " " + new string('b', 8180 - 2042 - secrets[0].Length - 2) + " ";
            f.Finish(id, first + "Bearer " + secrets[0] + between + "Bearer " + secrets[1] + " end");
            expected = first + "Bearer [redacted]" + between + "Bearer [redacted] end";
            kind = "job-result";
        }

        await f.Drain();

        var joined = f.Joined(kind);
        Assert.Equal(expected, joined);
        Assert.All(secrets, secret => Assert.All(Enumerable.Range(0, secret.Length - 5),
            at => Assert.DoesNotContain(secret.Substring(at, 6), joined, StringComparison.Ordinal)));
    }

    static string Escaped(string name) => "{\"" + name + "\":\"two words\",\"detail\":\"retry\"}";

    public static TheoryData<bool, string, string> Results()
    {
        var data = new TheoryData<bool, string, string>();
        foreach (var failed in new[] { false, true })
        {
            data.Add(failed, "rejected Bearer resultsecret1", "rejected Bearer [redacted]");
            data.Add(failed, "https://user:urlpassword1@example.org/path", "https://[redacted]@example.org/path");
            data.Add(failed, Escaped("password"), """{"password":"[redacted]","detail":"retry"}""");
            data.Add(failed, Escaped("pass\\u0077ord"), """{"pass\u0077ord":"[redacted]","detail":"retry"}""");
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Results))]
    public async Task Result_is_clean_and_complete_in_the_stream(bool failed, string result, string expected)
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;

        f.End(id, failed, result);
        await f.Drain();

        Assert.Equal(expected, f.Joined("job-result"));
        Assert.Equal(result, f.Jobs.GetJob(id)!.ResultText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Short_result_after_an_account_limit_is_complete(bool restarted)
    {
        using var f = new Fixture();
        var (id, run) = await f.Limited(restarted);

        Assert.True(f.Jobs.Complete(run, "Bearer x done"));
        await f.Drain();

        Assert.Equal("Bearer [redacted] done", f.Joined("job-result"));
        Assert.NotNull(f.Completion);
        Assert.Equal(JobStatus.Completed, f.Jobs.GetJob(id)!.Status);
    }

    [Fact]
    public async Task Division_of_a_result_keeps_every_character()
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        // In the clean text the emojis start at index 2047 and index 8191, the last character of a part and of a page.
        var tail = new string('a', 2029) + "\U0001F600" + new string('b', 6142) + "\U0001F600 end";

        f.Finish(id, "Bearer x " + tail);
        await f.Drain();

        var joined = f.Joined("job-result");
        Assert.DoesNotContain('\uFFFD', joined);
        Assert.Equal("Bearer [redacted] " + tail, joined);
    }

    const string Uncleanable = """{"password":"omitsecret2","text":"\ud83d"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Result_that_cannot_be_cleaned_is_replaced_and_the_item_continues(bool failed)
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;

        f.End(id, failed, Uncleanable);
        await f.Drain();

        Assert.Equal(OutputText.OmittedText, f.Joined("job-result"));
        Assert.All(f.Bodies, body => Assert.DoesNotContain("omitsecret2", body, StringComparison.Ordinal));
        Assert.Equal(failed, f.Completion is null);
        Assert.Equal(failed ? 1 : 0, f.Failures.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Omission_marker_after_an_account_limit_is_complete(bool restarted)
    {
        using var f = new Fixture();
        var (_, run) = await f.Limited(restarted);

        Assert.True(f.Jobs.Complete(run, Uncleanable));
        await f.Drain();

        Assert.Equal(OutputText.OmittedText, f.Joined("job-result"));
        Assert.All(f.Bodies, body => Assert.DoesNotContain("omitsecret2", body, StringComparison.Ordinal));
        Assert.NotNull(f.Completion);
    }

    [Fact]
    public async Task Result_sent_before_the_upgrade_is_not_sent_again()
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        const string result = "Bearer x done";
        f.Finish(id, result);
        // The older version sent the raw result and saved its length; the clean text is longer.
        f.Teams.SaveStreamPosition(Fixture.Url, f.Item.Id, id, new(0, 2, JobStatus.Completed, null, result.Length));

        for (var i = 0; i < 5; i++) { await f.Adapter().TickAsync(null, CancellationToken.None); }

        Assert.DoesNotContain(f.Lines, l => l.RecordKind == "job-result");
    }

    [Theory]
    [InlineData(true, "Bearer x done", "Bearer [redacted] done")]
    [InlineData(false, "Bearer x done", "Bearer [redacted] done")]
    [InlineData(false, Uncleanable, null)]
    public async Task Old_progress_of_a_running_job_does_not_shorten_its_result(bool tickFirst, string result, string? expected)
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var claim = f.Jobs.BeginNextAttempt()!;
        var id = claim.Job.JobId;
        f.Teams.SaveStreamPosition(Fixture.Url, f.Item.Id, id, new(0, 1, JobStatus.Running, null, 100));

        if (tickFirst)
        {
            await f.Adapter().TickAsync(null, CancellationToken.None);
            Assert.Equal(0, f.Teams.StreamPosition(Fixture.Url, f.Item.Id, id).ResultOffset);
        }

        Assert.True(f.Jobs.Complete(new(id, claim.RunId, claim.Generation, claim.Correlation), result));
        await f.Drain();
        Assert.Equal(expected ?? OutputText.OmittedText, f.Joined("job-result"));
        Assert.All(f.Bodies, body => Assert.DoesNotContain("omitsecret2", body, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Old_progress_between_result_pages_is_kept()
    {
        using var f = new Fixture();
        await f.Adapter().TickAsync(null, CancellationToken.None);
        var id = f.Teams.MemberJob(Fixture.Url, f.Item.Id, "lead", 0)!;
        f.Finish(id, new string('a', 8192) + "the second page");
        // The older version sent the first page and saved the status that it published before the result.
        f.Teams.SaveStreamPosition(Fixture.Url, f.Item.Id, id, new(0, 5, JobStatus.Running, null, 8192));

        await f.Drain();

        Assert.Equal("the second page", f.Joined("job-result"));
    }

    sealed class Fixture : IDisposable
    {
        public const string Url = "https://example.test";
        public TempStateDir Dir { get; } = new();
        public JobStore Jobs { get; }
        public PRFactoryTeamStore Teams { get; }
        public JobLogs Logs { get; }
        public PRFactoryClient Client { get; }
        readonly AcceptJob accept;
        readonly FollowUpJob follow;
        readonly StopJob stop;
        public PRFactoryWorkItem Item { get; } = new() { Id = Guid.NewGuid(), RepositoryId = Guid.NewGuid(), LeaseToken = Guid.NewGuid(), AgentType = PRFactoryAgentType.Codex, ReadOnly = true, Prompt = "work" };
        public List<string> Versions { get; } = [];
        public List<string> Bodies { get; } = [];
        public List<PRFactoryStreamLine> Lines { get; } = [];
        public List<PRFactoryCommand> Commands { get; } = [];
        public Dictionary<Guid, PRFactoryCommandAck> Acks { get; } = [];
        public PRFactoryCompletionRequest? Completion { get; private set; }
        public bool LoseStreamReply { get; set; }
        public bool LoseAckReply { get; set; }
        readonly HttpClient http;
        public List<string> Failures { get; } = [];
        public string Joined(string kind) => string.Concat(Lines.Where(l => l.RecordKind == kind).OrderBy(l => l.Seq).Select(l => l.Text));
        /// <summary>A CLI that reads the prompt and prints these lines.</summary>
        public string Script(params string[] lines)
        {
            var output = Dir.File("out-" + Guid.NewGuid().ToString("N"));
            File.WriteAllLines(output, lines);
            var script = Dir.File("cli-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(script, $"#!/bin/sh\ncat > /dev/null\ncat '{output}'\n");
            if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            return script;
        }
        public void End(string id, bool failed, string result)
        {
            if (!failed) { Finish(id, result); return; }
            var run = Jobs.BeginNextAttempt()!;
            Assert.Equal(id, run.Job.JobId);
            Assert.True(Jobs.EndUnsuccessfully(new(id, run.RunId, run.Generation, run.Correlation), JobStatus.Failed, "agent_error", result, turnEnded: true));
        }
        /// <summary>A live turn whose provisional account limit text of 100 characters went through one tick.</summary>
        public async Task<(string Id, RunRef Run)> Limited(bool restarted)
        {
            await Adapter().TickAsync(null, CancellationToken.None);
            var claim = Jobs.BeginNextAttempt()!;
            var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
            Assert.True(Jobs.RecordAccountLimit(run, new string('L', 100)));
            if (restarted) { Jobs.QuarantineUncertainAttempts(); }
            Assert.Equal(restarted ? JobStatus.NeedsReconciliation : JobStatus.Running, Jobs.GetJob(run.JobId)!.Status);
            await Adapter().TickAsync(null, CancellationToken.None);
            if (restarted) { Assert.True(Jobs.ReattachQuarantined(run)); }
            return (run.JobId, run);
        }
        public async Task Run(string name, IJobBackend backend)
        {
            using var dispatcher = new DispatchJob(Jobs, new BackendCatalog().Register(name, () => backend),
                new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), _ => { }, Logs);
            await dispatcher.RunAttemptAsync(Jobs.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        }
        /// <summary>Ticks until PRFactory has the end of the item and no new line arrives.</summary>
        public async Task Drain()
        {
            var sent = -1;
            for (var i = 0; i < 20 && (Lines.Count != sent || Completion is null && Failures.Count == 0); i++)
            {
                sent = Lines.Count;
                await Adapter().TickAsync(null, CancellationToken.None);
            }
        }
        public Fixture(Action<string>? diagnostic = null)
        {
            var db = JobDatabase.Create(Dir.File("jobs.db"), TimeSpan.FromSeconds(2));
            Jobs = new(db, DurabilityCheckpoints.None);
            Teams = new(db);
            Logs = new(Dir.Path, diagnostic);
            var principal = new BoundPrincipal("prfactory", "connector", "connector-lead");
            accept = new(Jobs, principal, new SpikeLimits(), false, new AdmissionGate(), ["codex", "claude"]);
            follow = new(Jobs, principal, accept);
            stop = new(Jobs, principal, _ => { });
            http = PRFactoryClient.CreateHttpClient(Url, "token", new Handler(Reply));
            Client = new(http);
        }
        public Func<string, JobResult>? CloseOverride { get; set; }
        public PRFactoryWorkItems Adapter(Func<JobRecord, TokenUsage?>? sessionUsage = null) => new(Url, [new(Item.RepositoryId!.Value, Dir.Path)], Teams, Client,
            accept.Execute, Jobs.GetJob, () => { }, stopJob: stop.Execute, followUp: follow.Execute, jobLogs: Logs, sessionUsage: sessionUsage,
            cancelAndClose: id => CloseOverride?.Invoke(id) ?? new StopAgent(Jobs, new("prfactory", "connector", "connector-lead"), new BackendCatalog(),
                executionStopped: key => Jobs.GetJob(key)?.Status is not (JobStatus.Running or JobStatus.Queued)).CancelAndClose(id));
        public void Finish(string id, string result, string? session = null)
        {
            var run = Jobs.BeginNextAttempt()!;
            Assert.Equal(id, run.Job.JobId);
            if (session is not null) { Assert.True(Jobs.RecordSession(new(id, run.RunId, run.Generation, run.Correlation), session)); }
            Assert.True(Jobs.Complete(new(id, run.RunId, run.Generation, run.Correlation), result));
        }
        HttpResponseMessage Reply(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/work-item-blobs/capabilities") { return new(HttpStatusCode.NotFound); }
            if (path == "/api/worker/capabilities") { return new(HttpStatusCode.NotFound); }
            var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            if (path.EndsWith("/register", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body!);
                Versions.Add(doc.RootElement.GetProperty("workerVersion").GetString()!);
                return Json("{\"machineId\":\"" + Guid.NewGuid() + "\",\"heartbeatIntervalSeconds\":1}");
            }
            if (path.EndsWith("/poll", StringComparison.Ordinal))
            {
                Versions.Add(request.RequestUri.Query.Split("workerVersion=")[1].Split('&')[0]);
                return Json("{\"workItems\":[" + JsonSerializer.Serialize(Item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem) + "]}");
            }
            if (path.Contains("/claim/", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body!);
                Versions.Add(doc.RootElement.GetProperty("workerVersion").GetString()!);
                return Json("{\"workItem\":" + JsonSerializer.Serialize(Item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem) + "}");
            }
            if (path.EndsWith("/agent-commands", StringComparison.Ordinal))
            {
                return Json(JsonSerializer.Serialize(new PRFactoryCommandDrainResponse([.. Commands.Where(c => !Acks.ContainsKey(c.CommandId))]), PRFactoryWorkItemJson.Default.PRFactoryCommandDrainResponse));
            }
            if (path.EndsWith("/agent-commands/ack", StringComparison.Ordinal))
            {
                var acks = JsonSerializer.Deserialize(body!, PRFactoryWorkItemJson.Default.PRFactoryCommandAckRequest)!;
                foreach (var ack in acks.Acks) { Acks[ack.CommandId] = ack; }
                if (LoseAckReply) { LoseAckReply = false; throw new IOException("lost ack"); }
                return Json("{\"applied\":1}");
            }
            if (path.EndsWith("/agent-stream", StringComparison.Ordinal))
            {
                Bodies.Add(body!);
                var batch = JsonSerializer.Deserialize(body!, PRFactoryWorkItemJson.Default.PRFactoryStreamBatch)!;
                foreach (var line in batch.Lines)
                {
                    if (!Lines.Any(l => l.AgentName == line.AgentName && l.Seq == line.Seq)) { Lines.Add(line); }
                }
                if (LoseStreamReply) { LoseStreamReply = false; throw new IOException("lost stream response"); }
                return ManagedWire.Reply(request)!;
            }
            if (path.Contains("/complete/", StringComparison.Ordinal))
            {
                Completion = JsonSerializer.Deserialize(body!, PRFactoryWorkItemJson.Default.PRFactoryCompletionRequest);
                return Json("{\"accepted\":true}");
            }
            if (path.Contains("/artefacts/", StringComparison.Ordinal)) { return Json("{\"accepted\":true}"); }
            if (path.Contains("/fail/", StringComparison.Ordinal)) { Failures.Add(body!); return Json("{\"acknowledged\":true}"); }
            throw new InvalidOperationException(path);
        }
        static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        public void Dispose() { http.Dispose(); Dir.Dispose(); }
    }
    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(reply(request));
    }
}
