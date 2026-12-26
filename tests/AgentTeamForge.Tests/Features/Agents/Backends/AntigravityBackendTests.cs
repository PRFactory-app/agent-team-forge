using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Backends;

public sealed class AntigravityBackendTests : IDisposable
{
    const string Success = """{"event":"result","result":{"status":"SUCCESS","response":"done"}}""";

    static readonly string[] PasswordParts = ["aaaa", "bbbb", "cccc"];
    readonly TempStateDir _state = new();

    // As large as a job may be, with one-, two- and three-byte characters and a surrogate pair.
    static readonly string MaxInstruction = string.Concat(Enumerable.Repeat("aå✓\"\n😀\\", 15_360));

    public void Dispose() => _state.Dispose();

    [Fact]
    public async Task Maximum_instruction_reaches_stdin_unchanged_and_not_the_command_line()
    {
        if (OperatingSystem.IsWindows()) { return; }
        Assert.Equal(new SpikeLimits().MaxInstructionChars, MaxInstruction.Length);
        var agent = FakeAgy($$"""
            printf '%s\n' "$@" > '{{_state.File("args")}}'
            echo '{"event":"init","model":"gemini-4-hydrogen-high"}'
            cat > '{{_state.File("stdin")}}'
            echo '{{Success}}'
            """);

        var evidence = await Run(agent, MaxInstruction);

        Assert.Equal([new BackendEvidence.Ack("corr"), new BackendEvidence.Result("corr", "done")], evidence);
        var line = Assert.Single(File.ReadAllLines(_state.File("stdin")));
        using var message = JsonDocument.Parse(line);
        Assert.Equal("user", message.RootElement.GetProperty("event").GetString());
        Assert.Equal(MaxInstruction, message.RootElement.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(["--input-format", "stream-json", "--output-format", "stream-json", "--dangerously-skip-permissions",
            "--model", "gemini-4-hydrogen-high"], File.ReadAllLines(_state.File("args")));
    }

    [Theory]
    [InlineData(Success, "", 1, "exit code 1")]
    [InlineData("""{"event":"result","result":{"status":"ERROR","error":"quota exhausted"}}""", "noise", 0, "quota exhausted")]
    [InlineData("""{"event":"init","model":"m"}""", "", 0, "exit code 0")]
    [InlineData("not json", "stream broke", 0, "stream broke")]
    public async Task Every_end_except_success_with_exit_0_fails_the_turn(string stdout, string stderr, int exit, string text)
    {
        if (OperatingSystem.IsWindows()) { return; }
        var agent = FakeAgy($"cat > /dev/null\necho '{stdout}'\nprintf '%s' '{stderr}' >&2\nexit {exit}");

        var error = Assert.IsType<BackendEvidence.AgentError>(Assert.Single(await Run(agent, "task")));

        Assert.Equal("antigravity_error", error.Code);
        Assert.Contains(text, error.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signed_out_cli_that_exits_before_it_reads_is_login_required()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var agent = FakeAgy("echo 'Error: authentication required for this account' >&2\nexit 1");

        var error = Assert.IsType<BackendEvidence.AgentError>(Assert.Single(await Run(agent, MaxInstruction)));

        Assert.Equal("agent_login_required", error.Code);
        Assert.Contains("agy login", error.Details, StringComparison.Ordinal);
        Assert.Contains("Error: authentication required for this account", error.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sign_in_text_in_an_overlong_line_does_not_keep_a_part_of_the_line()
    {
        if (OperatingSystem.IsWindows()) { return; }
        // One line: the password crosses character 4096, and the sign-in text comes after the second window starts.
        var file = _state.File("stderr");
        File.WriteAllText(file, new string('x', 4079) + " https://u:aaaaaaaaaabbbbbbbbbbcccccccccc@example.test "
            + new string('y', 5000) + " authentication required");
        var agent = FakeAgy($"cat > /dev/null\ncat '{file}' >&2\nexit 1");

        var error = Assert.IsType<BackendEvidence.AgentError>(Assert.Single(await Run(agent, "task")));

        Assert.Equal("agent_login_required", error.Code);
        Assert.All(PasswordParts, part => Assert.DoesNotContain(part, error.Details, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Success_after_a_failed_stdin_write_is_not_a_result()
    {
        if (OperatingSystem.IsWindows()) { return; }
        // The instruction is larger than the pipe, so the write is still open when the CLI closes stdin.
        var agent = FakeAgy($"exec 0<&-\necho '{Success}'\nexit 0");

        var error = Assert.IsType<BackendEvidence.AgentError>(Assert.Single(await Run(agent, MaxInstruction)));

        Assert.Equal("antigravity_error", error.Code);
    }

    [Theory]
    [InlineData("head -c 20000 /dev/zero | tr '\\0' w >&2; printf '\\nError: authentication required here\\n' >&2; exit 1")]
    [InlineData("""echo '{"event":"result","result":{"status":"ERROR","error":"Error: authentication required here"}}'""")]
    public async Task Sign_in_text_is_found_late_in_stderr_and_in_the_result_error(string body)
    {
        if (OperatingSystem.IsWindows()) { return; }

        var error = Assert.IsType<BackendEvidence.AgentError>(Assert.Single(await Run(FakeAgy("cat > /dev/null\n" + body), "task")));

        Assert.Equal("agent_login_required", error.Code);
        Assert.Contains("Error: authentication required here", error.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_turn_past_the_time_limit_fails_the_job()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var f = new JobFixture(new SpikeLimits { MaxFakeRuntime = TimeSpan.FromMilliseconds(500) });
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, [BackendCatalog.Antigravity],
            _ => ["gemini-4-hydrogen-high"]);
        var job = accept.Execute(new SubmitJobRequest("k", "task", null, false) { Backend = BackendCatalog.Antigravity, Model = "hydrogen" }).Job!;
        using var dispatcher = new DispatchJob(f.Store, new BackendCatalog().Register(BackendCatalog.Antigravity, () => FakeAgy("exec sleep 30")),
            f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });

        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);

        var ended = f.Store.GetJob(job.JobId)!;
        Assert.Equal((JobStatus.Failed, "backend_timeout"), (ended.Status, ended.ReasonCode));
    }

    async Task<List<BackendEvidence>> Run(AntigravityBackend backend, string instruction)
    {
        await using var run = backend.Start(new BackendRequest("job", "corr", instruction, "model=gemini-4-hydrogen-high;effort=high")
        {
            WorkingDirectory = _state.Path,
        });
        await run.DeliverAsync(CancellationToken.None);
        var evidence = new List<BackendEvidence>();
        await foreach (var item in run.ReadEvidenceAsync(CancellationToken.None)) { evidence.Add(item); }
        return evidence;
    }

    AntigravityBackend FakeAgy(string body)
    {
        var script = _state.File("agy-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(script, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new AntigravityBackend(script);
    }
}
