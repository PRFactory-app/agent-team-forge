using System.Collections.Concurrent;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Recovery;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Terminals;

public sealed class HerdrInteractiveBackendTests
{
    [Theory]
    [InlineData(InteractiveAgentKind.Codex)]
    [InlineData(InteractiveAgentKind.Claude)]
    [InlineData(InteractiveAgentKind.Pi)]
    public async Task Native_turn_end_after_tool_report_without_text_releases_next_turn(InteractiveAgentKind kind)
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var lastActivity = DateTimeOffset.UtcNow.AddMinutes(-2);
        var file = Path.Combine(state.Path, "native.jsonl");
        var reader = new FixtureTranscriptReader(file);
        var backend = new HerdrInteractiveBackend(new FakeControl { Status = InteractiveAgentStatus.Working }, reader,
            kind, state.Path);
        var parent = f.Submit("tool-report");
        var next = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept())
            .Execute(new FollowUpRequest(parent.JobId, "next", "after-report") { Defer = true }).Job!;
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        var firstClaim = f.Store.BeginNextAttempt()!;
        WriteInput(firstClaim.Correlation);
        var run = dispatcher.RunAttemptAsync(firstClaim, TestContext.Current.CancellationToken);
        await Bounded.Until(() => f.Get().Execute(parent.JobId).Job!.Waiting == "awaiting_turn_end", "turn-end diagnostic");
        Assert.Equal(lastActivity.ToUniversalTime().ToString("O"), f.Get().Execute(parent.JobId).Job!.LastActivityAt);
        Assert.Null(f.Store.BeginNextAttempt());
        WriteEnding();
        await run.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(parent.JobId)!.Status);
        Assert.Null(f.Store.GetJob(parent.JobId)!.ReasonCode);
        var claim = f.Store.BeginNextAttempt()!;
        Assert.Equal(next.JobId, claim.Job.JobId);
        WriteInput(claim.Correlation);
        WriteEnding();
        await dispatcher.RunAttemptAsync(claim, TestContext.Current.CancellationToken);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(next.JobId)!.Status);

        void WriteInput(string correlation)
        {
            var timestamp = lastActivity.ToString("O");
            var marker = "atf-corr:" + correlation;
            string[] lines = kind switch
            {
                InteractiveAgentKind.Codex =>
                [
                    """{"type":"session_meta","payload":{"id":"native-1","source":"cli"}}""",
                    $$$"""{"timestamp":"{{{timestamp}}}","type":"event_msg","payload":{"type":"user_message","message":"{{{marker}}}"}}"""
                ],
                InteractiveAgentKind.Claude => [$$$"""{"timestamp":"{{{timestamp}}}","type":"user","sessionId":"native-1","message":{"role":"user","content":"{{{AtfPrompt.Json(marker)}}}"}}"""],
                _ =>
                [
                    """{"type":"session","id":"native-1"}""",
                    $$$"""{"timestamp":"{{{timestamp}}}","type":"message","message":{"role":"user","content":[{"type":"text","text":"{{{marker}}}"}]}}"""
                ]
            };
            File.WriteAllLines(file, lines);
        }

        void WriteEnding() => File.AppendAllLines(file, kind switch
        {
            InteractiveAgentKind.Codex => ["""{"type":"response_item","payload":{"type":"function_call_output","call_id":"report","output":"sent"}}""", """{"type":"event_msg","payload":{"type":"task_complete","last_agent_message":null}}"""],
            InteractiveAgentKind.Claude => ["""{"type":"user","sessionId":"native-1","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"report","content":"sent"}]}}""", """{"type":"assistant","sessionId":"native-1","message":{"role":"assistant","stop_reason":"end_turn","content":[]}}"""],
            _ => ["""{"type":"message","message":{"role":"toolResult","toolCallId":"report","content":[{"type":"text","text":"sent"}]}}""", """{"type":"message","message":{"role":"assistant","stopReason":"stop","content":[]}}"""]
        });
    }

    [Fact]
    public async Task Aborted_rollout_releases_an_interactive_turn_even_while_the_native_process_lives()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var file = Path.Combine(state.Path, "native.jsonl");
        var backend = new HerdrInteractiveBackend(new FakeControl { Status = InteractiveAgentStatus.Working },
            new FixtureTranscriptReader(file), InteractiveAgentKind.Codex, state.Path);
        var parent = f.Submit("abort");
        var next = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept())
            .Execute(new FollowUpRequest(parent.JobId, "next", "next") { Defer = true }).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        File.WriteAllLines(file,
        [
            """{"type":"session_meta","payload":{"id":"native-1","source":"cli"}}""",
            $$$"""{"type":"event_msg","payload":{"type":"user_message","message":"atf-corr:{{{claim.Correlation}}}"}}""",
            """{"type":"event_msg","payload":{"type":"turn_aborted","reason":"interrupted"}}"""
        ]);
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(claim, TestContext.Current.CancellationToken);
        Assert.Equal((JobStatus.Failed, "interactive_turn_interrupted"),
            (f.Store.GetJob(parent.JobId)!.Status, f.Store.GetJob(parent.JobId)!.ReasonCode));
        Assert.False(f.Store.IsSessionFenced(parent.JobId));
        Assert.Contains(f.Store.GetEvents(parent.JobId), e => e.Kind == "failed");
        Assert.Equal(next.JobId, f.Store.BeginNextAttempt(hasMarkedProcess: (_, _) => true)!.Job.JobId);
    }

    [Fact]
    public async Task Transcript_credentials_are_not_in_the_job_log()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var logs = new JobLogs(state.Path);
        var file = Path.Combine(state.Path, "native.jsonl");
        var backend = new HerdrInteractiveBackend(new FakeControl { Status = InteractiveAgentStatus.Working },
            new FixtureTranscriptReader(file), InteractiveAgentKind.Codex, state.Path);
        var job = f.Submit("secrets");
        var claim = f.Store.BeginNextAttempt()!;
        File.WriteAllLines(file,
        [
            """{"type":"session_meta","payload":{"id":"native-1","source":"cli"}}""",
            $$$"""{"type":"event_msg","payload":{"type":"user_message","message":"atf-corr:{{{claim.Correlation}}}"}}""",
            """{"timestamp":"2026-01-01T00:00:00Z","type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"timed Bearer timedsecret1"}]}}""",
            """{"type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"untimed Bearer untimedsecret1"}]}}""",
            """{"type":"event_msg","payload":{"type":"task_complete","last_agent_message":"done"}}"""
        ]);
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { }, logs);

        await dispatcher.RunAttemptAsync(claim, TestContext.Current.CancellationToken);

        var text = logs.Read(job.JobId).Text;
        Assert.Contains("\"text\":\"timed Bearer [redacted]\"", text, StringComparison.Ordinal);
        Assert.Contains("untimed Bearer [redacted]\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret1", text, StringComparison.Ordinal);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(job.JobId)!.Status);
    }

    sealed class FixtureTranscriptReader(string file) : IInteractiveTranscriptReader
    {
        readonly InteractiveTranscriptReader _reader = new(_ => null);
        public InteractiveTranscript? Read(InteractiveLaunch launch, string correlationMarker, DateTimeOffset started)
        {
            launch.NativeTranscript = new NativeTranscriptBinding("native-1", file);
            return _reader.Read(launch, correlationMarker, started);
        }
        public string? FindPiSessionDirectory(string root, string sessionId) => null;
    }

    [Theory]
    [InlineData(InteractiveAgentKind.Codex, "review", "job_01234567", "codex: review")]
    [InlineData(InteractiveAgentKind.Claude, null, "job_01234567", "claude: job_0123")]
    [InlineData(InteractiveAgentKind.Pi, "worker", "job_01234567", "pi: worker")]
    public void Tab_label_uses_backend_and_job_name(InteractiveAgentKind kind, string? name, string jobId, string expected) =>
        Assert.Equal(expected, HerdrInteractiveBackend.TabLabel(kind, name, jobId));

    [Fact]
    public async Task Idle_interrupted_turn_settles_and_follow_up_reuses_native_session()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(),
            "Herdr does not run on Windows. Open fault: a failed job cannot get a follow-up on Windows, because ATF has no proof that its processes are gone.");
        using var f = new JobFixture();
        var reader = new BoundMutableReader(new InteractiveTranscript("native-1", "partial", ["partial"]));
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromMilliseconds(20));
        var parent = f.Submit("interrupted");
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        Assert.Equal((JobStatus.NeedsReconciliation, "interactive_completion_unobserved"),
            (f.Store.GetJob(parent.JobId)!.Status, f.Store.GetJob(parent.JobId)!.ReasonCode));
        Assert.True(f.Store.IsSessionFenced(parent.JobId));

        var follow = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept(),
            reconcileIdleInteractive: dispatcher.ReconcileIdleInteractive);
        var child = follow.Execute(new FollowUpRequest(parent.JobId, "continue", "next"));
        Assert.Equal("accepted", child.Outcome);
        Assert.Equal((JobStatus.Failed, "interactive_turn_interrupted"),
            (f.Store.GetJob(parent.JobId)!.Status, f.Store.GetJob(parent.JobId)!.ReasonCode));
        Assert.False(f.Store.IsSessionFenced(parent.JobId));

        reader.Output = new InteractiveTranscript("native-1", "finished", ["finished"], Completed: true);
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(child.Job!.JobId)!.Status);
        Assert.Equal(2, control.Prompts);
    }

    [Fact]
    public async Task Unobserved_turn_that_reads_idle_only_momentarily_is_not_settled_as_interrupted()
    {
        using var f = new JobFixture();
        var reader = new BoundMutableReader(new InteractiveTranscript("native-1", "partial", ["partial"]));
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromMilliseconds(20));
        var parent = f.Submit("momentary");
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        Assert.Equal(JobStatus.NeedsReconciliation, f.Store.GetJob(parent.JobId)!.Status);

        control.Statuses = new([InteractiveAgentStatus.Idle, InteractiveAgentStatus.Working]);
        Assert.False(dispatcher.ReconcileIdleInteractive(f.Store.GetJob(parent.JobId)!));
        Assert.Equal((JobStatus.NeedsReconciliation, "interactive_completion_unobserved"),
            (f.Store.GetJob(parent.JobId)!.Status, f.Store.GetJob(parent.JobId)!.ReasonCode));

        control.Statuses = null;
        Assert.True(dispatcher.ReconcileIdleInteractive(f.Store.GetJob(parent.JobId)!));
        Assert.Equal(JobStatus.Failed, f.Store.GetJob(parent.JobId)!.Status);
    }

    [Fact]
    public async Task Follow_up_replaces_a_running_turn_when_Codex_TUI_was_interrupted_to_idle()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var reader = new BoundMutableReader(new InteractiveTranscript("native-1", "partial", ["partial"]));
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, state.Path,
            settleTimeout: TimeSpan.FromMinutes(1));
        var catalog = new BackendCatalog().Register(BackendCatalog.Codex, () => backend);
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, catalog.Names);
        var parent = accept.Execute(new SubmitJobRequest("parent", "first", null, false)
        { Backend = BackendCatalog.Codex, Cwd = state.Path }).Job!;
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        var attempt = dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        await Bounded.Until(() => f.Store.GetJob(parent.JobId) is { SessionId: "native-1" } job
            && dispatcher.HasIdleInteractive(job), "interrupted Codex editor");

        var follow = new FollowUpJob(f.Store, JobFixture.Operator, accept, dispatcher.InterruptRunning,
            hasIdleInteractive: dispatcher.HasIdleInteractive,
            settleCompletedInteractive: dispatcher.SettleCompletedInteractive);
        var child = follow.Execute(new FollowUpRequest(parent.JobId, "continue", "next"));
        Assert.Equal("accepted", child.Outcome);
        Assert.Equal("existing", follow.Execute(new FollowUpRequest(parent.JobId, "continue", "next")).Outcome);
        await attempt.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
        Assert.Equal((JobStatus.Cancelled, "interrupted"),
            (f.Store.GetJob(parent.JobId)!.Status, f.Store.GetJob(parent.JobId)!.ReasonCode));

        reader.Output = new InteractiveTranscript("native-1", "finished", ["finished"], Completed: true);
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(child.Job!.JobId)!.Status);
        Assert.Equal(1, control.Starts);
        Assert.Equal(2, control.Prompts);
        Assert.Equal(1, control.Interrupts);
    }

    [Fact]
    public async Task Follow_up_replaces_an_acknowledged_native_Codex_turn_interrupted_to_idle()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var reader = new BoundMutableReader(new InteractiveTranscript("native-1", "first done", Completed: true));
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, state.Path);
        var catalog = new BackendCatalog().Register(BackendCatalog.Codex, () => backend);
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, catalog.Names);
        var first = accept.Execute(new SubmitJobRequest("first", "first", null, false)
        { Backend = BackendCatalog.Codex, Cwd = state.Path }).Job!;
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);

        var follow = new FollowUpJob(f.Store, JobFixture.Operator, accept, dispatcher.InterruptRunning,
            hasIdleInteractive: dispatcher.HasIdleInteractive,
            settleCompletedInteractive: dispatcher.SettleCompletedInteractive);
        var native = follow.Execute(new FollowUpRequest(first.JobId, "queued turn", "native")).Job!;
        var claim = f.Store.BeginNativeCodexAttempt(_ => true, state.Path)!;
        f.Store.RecordNativeReceipt(native.JobId, claim.Correlation);
        Assert.True(dispatcher.HasIdleInteractive(f.Store.GetJob(native.JobId)!));

        var next = follow.Execute(new FollowUpRequest(native.JobId, "after Ctrl+C", "next"));
        Assert.Equal("accepted", next.Outcome);
        Assert.Equal((JobStatus.Cancelled, "interrupted"),
            (f.Store.GetJob(native.JobId)!.Status, f.Store.GetJob(native.JobId)!.ReasonCode));
        Assert.Equal("existing", follow.Execute(new FollowUpRequest(native.JobId, "after Ctrl+C", "next")).Outcome);

        reader.Output = new InteractiveTranscript("native-1", "resumed", Completed: true);
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(next.Job!.JobId)!.Status);
        Assert.Equal(1, control.Starts);
        Assert.Equal(2, control.Prompts);
    }

    [Fact]
    public async Task Follow_up_keeps_a_finished_native_Codex_turn_the_sweep_has_not_recorded()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var reader = new BoundMutableReader(new InteractiveTranscript("native-1", "first done", Completed: true));
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, state.Path);
        var catalog = new BackendCatalog().Register(BackendCatalog.Codex, () => backend);
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, catalog.Names);
        var first = accept.Execute(new SubmitJobRequest("first", "first", null, false)
        { Backend = BackendCatalog.Codex, Cwd = state.Path }).Job!;
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);

        var follow = new FollowUpJob(f.Store, JobFixture.Operator, accept, dispatcher.InterruptRunning,
            hasIdleInteractive: dispatcher.HasIdleInteractive,
            settleCompletedInteractive: dispatcher.SettleCompletedInteractive);
        var native = follow.Execute(new FollowUpRequest(first.JobId, "queued turn", "native")).Job!;
        var claim = f.Store.BeginNativeCodexAttempt(_ => true, state.Path)!;
        f.Store.RecordNativeReceipt(native.JobId, claim.Correlation);
        var thread = f.Store.NativeAttempt(native.JobId)!.ThreadId;
        Directory.CreateDirectory(Path.Combine(state.Path, "sessions"));
        File.WriteAllLines(Path.Combine(state.Path, "sessions", $"rollout-test-{thread}.jsonl"),
        [
            $$$"""{"type":"session_meta","payload":{"id":"{{{thread}}}","source":"cli"}}""",
            $$$"""{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"queued turn atf-corr:{{{claim.Correlation}}}"}]}}""",
            """{"type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"second done"}]}}""",
            """{"type":"event_msg","payload":{"type":"task_complete"}}""",
        ]);
        Assert.True(InteractiveTranscriptReader.ReadCodexThread(state.Path, thread, claim.Correlation)?.Completed);

        var next = follow.Execute(new FollowUpRequest(native.JobId, "after", "next"));
        Assert.Equal("accepted", next.Outcome);
        var parent = f.Store.GetJob(native.JobId)!;
        Assert.Equal((JobStatus.Completed, (string?)null, "second done"), (parent.Status, parent.ReasonCode, parent.ResultText));
        Assert.Equal(0, control.Interrupts);
        Assert.Equal("settled", f.Store.NativeAttempt(native.JobId)!.State);
    }

    [Fact]
    public async Task HasCompletedTurn_requires_this_turns_completion_record()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var reader = new BoundMutableReader(new InteractiveTranscript("native-1", "x", Completed: true));
        var backend = new HerdrInteractiveBackend(new FakeControl { Status = InteractiveAgentStatus.Idle }, reader,
            InteractiveAgentKind.Codex, state.Path);
        var catalog = new BackendCatalog().Register(BackendCatalog.Codex, () => backend);
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, catalog.Names);
        var job = accept.Execute(new SubmitJobRequest("first", "first", null, false)
        { Backend = BackendCatalog.Codex, Cwd = state.Path }).Job!;
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        var done = f.Store.GetJob(job.JobId)!;
        var correlation = f.Store.GetRuns(job.JobId)[^1].Correlation;

        Assert.True(backend.HasCompletedTurn(done, correlation));
        reader.Output = new InteractiveTranscript("native-1", "x", Completed: false);
        Assert.False(backend.HasCompletedTurn(done, correlation));
        reader.Output = new InteractiveTranscript("native-1", "x", Completed: true);
        Assert.False(backend.HasCompletedTurn(done with { JobId = "job_other" }, correlation));
    }

    [Fact]
    public async Task Follow_up_keeps_an_acknowledged_native_Codex_turn_that_reads_idle_only_momentarily()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var reader = new BoundMutableReader(new InteractiveTranscript("native-1", "first done", Completed: true));
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, state.Path);
        var catalog = new BackendCatalog().Register(BackendCatalog.Codex, () => backend);
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, catalog.Names);
        var first = accept.Execute(new SubmitJobRequest("first", "first", null, false)
        { Backend = BackendCatalog.Codex, Cwd = state.Path }).Job!;
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);

        var follow = new FollowUpJob(f.Store, JobFixture.Operator, accept, dispatcher.InterruptRunning,
            hasIdleInteractive: dispatcher.HasIdleInteractive,
            settleCompletedInteractive: dispatcher.SettleCompletedInteractive);
        var native = follow.Execute(new FollowUpRequest(first.JobId, "queued turn", "native")).Job!;
        var claim = f.Store.BeginNativeCodexAttempt(_ => true, state.Path)!;
        f.Store.RecordNativeReceipt(native.JobId, claim.Correlation);
        control.Statuses = new([InteractiveAgentStatus.Idle, InteractiveAgentStatus.Working]);

        var next = follow.Execute(new FollowUpRequest(native.JobId, "while working", "next"));
        Assert.NotEqual("accepted", next.Outcome);
        Assert.Equal(JobStatus.Running, f.Store.GetJob(native.JobId)!.Status);
    }
    [Fact]
    public async Task Claude_synthetic_api_error_fails_bound_herdr_job()
    {
        using var f = new JobFixture();
        using var transcript = new ClaudeApiErrorTranscript();
        var job = f.Submit("herdr-api-error");
        var claim = f.Store.BeginNextAttempt()!;
        transcript.Write(claim.Correlation, "overloaded_error", "Claude is overloaded", turnEnded: true);
        var backend = new HerdrInteractiveBackend(new FakeControl(), transcript.Reader, InteractiveAgentKind.Claude, Path.GetTempPath());
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await dispatcher.RunAttemptAsync(claim, deadline.Token);

        var record = f.Store.GetJob(job.JobId)!;
        Assert.Equal(JobStatus.Failed, record.Status);
        Assert.Equal("agent_api_error", record.ReasonCode);
        Assert.Contains("Claude is overloaded", record.ResultText);
        Assert.Equal("claude-native", record.SessionId);
    }

    [Fact]
    public async Task Limit_text_goes_to_the_account_observer()
    {
        using var f = new JobFixture();
        using var transcript = new ClaudeApiErrorTranscript();
        var job = f.Submit("herdr-limit-text");
        var claim = f.Store.BeginNextAttempt()!;
        var text = "https://u:pa55word@example.test/x " + new string('y', 32 * 1024) + " Authorization: Bearer abc123xyz — usage limit reached";
        transcript.Write(claim.Correlation, "server_error", text, turnEnded: true);
        var backend = new HerdrInteractiveBackend(new FakeControl(), transcript.Reader, InteractiveAgentKind.Claude, Path.GetTempPath());
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        var observed = new List<string?>();
        dispatcher.AgentErrorObserved = (_, _, details) => observed.Add(details);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await dispatcher.RunAttemptAsync(claim, deadline.Token);

        Assert.Equal(text[^(32 * 1024)..], Assert.Single(observed));
        var stored = f.Store.GetJob(job.JobId)!.ResultText!;
        Assert.NotEqual(text[^(32 * 1024)..], stored);
        Assert.DoesNotContain("abc123xyz", stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Live_claude_limit_keeps_job_running_until_tui_resumes_and_completes()
    {
        using var f = new JobFixture();
        var job = f.Submit("herdr-limit");
        var claim = f.Store.BeginNextAttempt()!;
        var details = "usage limit reached; resets at 2099-09-27T18:20:00Z";
        var reader = new MutableReader(new InteractiveTranscript("claude-native", details,
            [details], ApiError: new InteractiveApiError("agent_rate_limited", details, TurnEnded: true)));
        var control = new FakeControl { Status = InteractiveAgentStatus.Blocked };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromMilliseconds(20));
        var accounts = new AccountAdmission(new AccountWindowStore(f.Database));
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        dispatcher.AgentErrorObserved = (_, code, message) =>
            accounts.BlockIfLimited("claude", "default", code, message, DateTimeOffset.UtcNow);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var attempt = dispatcher.RunAttemptAsync(claim, deadline.Token);
        while (f.Store.GetJob(job.JobId)?.ReasonCode != "agent_rate_limited")
        {
            await Task.Delay(10, deadline.Token);
        }
        // The job state is visible before AgentErrorObserved blocks the account, so wait for the block.
        while (accounts.CanStart("claude", "default", DateTimeOffset.UtcNow))
        {
            await Task.Delay(10, deadline.Token);
        }
        await Task.Delay(100, deadline.Token); // Longer than the ordinary idle settle timeout.
        Assert.Equal(JobStatus.Running, f.Store.GetJob(job.JobId)!.Status);
        Assert.False(control.Stopped);
        Assert.False(accounts.CanStart("claude", "default", DateTimeOffset.UtcNow));

        reader.Output = new InteractiveTranscript("claude-native", "DONE", [details, "DONE"], Completed: true);
        await attempt.WaitAsync(deadline.Token);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(job.JobId)!.Status);
        Assert.Equal("DONE", f.Store.GetJob(job.JobId)!.ResultText);
        Assert.False(control.Stopped);
    }

    [Fact]
    public async Task Blocked_turn_stays_running_and_completes_after_prompt_is_answered()
    {
        using var f = new JobFixture();
        var job = f.Submit("herdr-blocked");
        var claim = f.Store.BeginNextAttempt()!;
        var reader = new MutableReader(new InteractiveTranscript("claude-native", "working", ["working"]));
        var polls = 0;
        (JobRecord Job, IReadOnlyList<RunRecord> Runs, bool Stopped)? whileBlocked = null;
        JobRecord? whileWorking = null;
        FakeControl control = null!;
        // The dispatcher stores the evidence of one poll before the next poll, so each poll sees the previous state.
        control = new FakeControl
        {
            OnStatus = () =>
            {
                switch (++polls)
                {
                    case 1 or 2: return InteractiveAgentStatus.Blocked; // 250 ms apart: longer than the settle timeout.
                    case 3:
                        whileBlocked = (f.Store.GetJob(job.JobId)!, f.Store.GetRuns(job.JobId), control.Stopped);
                        return InteractiveAgentStatus.Working;
                    case 4:
                        whileWorking = f.Store.GetJob(job.JobId);
                        reader.Output = new InteractiveTranscript("claude-native", "DONE", ["working", "DONE"], Completed: true);
                        return InteractiveAgentStatus.Idle;
                    default: return InteractiveAgentStatus.Idle;
                }
            },
        };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromMilliseconds(20));
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await dispatcher.RunAttemptAsync(claim, deadline.Token).WaitAsync(deadline.Token);

        Assert.NotNull(whileBlocked);
        Assert.Equal((JobStatus.Running, "interactive_agent_blocked"), (whileBlocked.Value.Job.Status, whileBlocked.Value.Job.ReasonCode));
        Assert.Equal("started", Assert.Single(whileBlocked.Value.Runs).State);
        Assert.False(whileBlocked.Value.Stopped);
        Assert.NotNull(whileWorking);
        Assert.Equal(JobStatus.Running, whileWorking.Status);
        Assert.Null(whileWorking.ReasonCode);

        var record = f.Store.GetJob(job.JobId)!;
        Assert.Equal(JobStatus.Completed, record.Status);
        Assert.Equal("DONE", record.ResultText);
        Assert.False(f.Store.IsSessionFenced(job.JobId));
    }

    [Fact]
    public async Task Turn_ended_on_a_background_task_is_marked_waiting_and_cleared_when_it_completes()
    {
        using var f = new JobFixture();
        var job = f.Submit("herdr-background");
        var claim = f.Store.BeginNextAttempt()!;
        var reader = new MutableReader(new InteractiveTranscript("claude-native", "working", ["working"]));
        var control = new FakeControl { Status = InteractiveAgentStatus.Working };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromMilliseconds(20));
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var attempt = dispatcher.RunAttemptAsync(claim, deadline.Token);
        reader.Output = new InteractiveTranscript("claude-native", "waiting", ["working", "waiting"], PendingBackgroundTasks: true)
        { WaitingOnBackground = true };
        control.Status = InteractiveAgentStatus.Idle;
        while (f.Store.GetJob(job.JobId)?.ReasonCode != JobWaiting.BackgroundTaskReason)
        {
            await Task.Delay(10, deadline.Token);
        }
        await Task.Delay(100, deadline.Token); // Longer than the ordinary idle settle timeout.
        Assert.Equal(JobStatus.Running, f.Store.GetJob(job.JobId)!.Status);

        // The task notification resumes the agent: the marker clears while the turn keeps running.
        reader.Output = new InteractiveTranscript("claude-native", "checking", ["working", "waiting", "checking"]);
        control.Status = InteractiveAgentStatus.Working;
        while (f.Store.GetJob(job.JobId)?.ReasonCode is not null)
        {
            await Task.Delay(10, deadline.Token);
        }
        Assert.Equal(JobStatus.Running, f.Store.GetJob(job.JobId)!.Status);

        reader.Output = new InteractiveTranscript("claude-native", "DONE", ["working", "waiting", "checking", "DONE"], Completed: true);
        control.Status = InteractiveAgentStatus.Idle;
        await attempt.WaitAsync(deadline.Token);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(job.JobId)!.Status);
    }

    [Fact]
    public async Task Background_wait_past_its_limit_fails_the_turn_and_releases_a_queued_follow_up()
    {
        using var f = new JobFixture();
        var parent = f.Submit("herdr-background-expired");
        var next = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept())
            .Execute(new FollowUpRequest(parent.JobId, "next", "after-expiry") { Defer = true }).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        var reader = new MutableReader(new InteractiveTranscript("claude-native", "waiting", ["waiting"], PendingBackgroundTasks: true)
        { WaitingOnBackground = true });
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromMilliseconds(20), backgroundWaitLimit: TimeSpan.FromMilliseconds(200));
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });

        Assert.Null(f.Store.BeginNextAttempt()); // The follow-up waits while the turn waits on its task.
        await dispatcher.RunAttemptAsync(claim, TestContext.Current.CancellationToken).WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
        var record = f.Store.GetJob(parent.JobId)!;
        Assert.Equal(JobStatus.Failed, record.Status);
        Assert.Equal("background_wait_expired", record.ReasonCode);
        Assert.Equal(next.JobId, f.Store.BeginNextAttempt()!.Job.JobId);
    }

    [Fact]
    public async Task Monitor_that_never_closes_fails_with_background_wait_expired()
    {
        using var f = new JobFixture();
        using var log = new ClaudeSessionLog();
        var job = f.Submit("herdr-monitor-expired");
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var backend = new HerdrInteractiveBackend(control, log.Reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromMilliseconds(20), backgroundWaitLimit: TimeSpan.FromMilliseconds(500));
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        var run = dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        await Bounded.Until(() => control.Prompted, "prompt submitted");
        log.Append(ClaudeSessionLog.User(control.Prompt), ClaudeMonitorLog.Start(), ClaudeSessionLog.Assistant("waiting"));
        await run.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);

        var record = f.Store.GetJob(job.JobId)!;
        Assert.Equal((JobStatus.Failed, "background_wait_expired"), (record.Status, record.ReasonCode));
    }

    [Fact]
    public async Task Background_wait_past_its_limit_does_not_expire_while_the_pane_works()
    {
        using var f = new JobFixture();
        var job = f.Submit("herdr-background-working");
        var claim = f.Store.BeginNextAttempt()!;
        var reader = new MutableReader(new InteractiveTranscript("claude-native", "waiting", ["waiting"], PendingBackgroundTasks: true)
        { WaitingOnBackground = true });
        var control = new FakeControl { Status = InteractiveAgentStatus.Working };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromMilliseconds(20), backgroundWaitLimit: TimeSpan.FromMilliseconds(100));
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });

        using var deadline = new CancellationTokenSource(Bounded.ScenarioDeadline);
        var attempt = dispatcher.RunAttemptAsync(claim, deadline.Token);
        while (f.Store.GetJob(job.JobId)?.ReasonCode != JobWaiting.BackgroundTaskReason)
        {
            await Task.Delay(10, deadline.Token);
        }
        await Task.Delay(400, deadline.Token); // Four times the limit, with a working pane.
        Assert.Equal(JobStatus.Running, f.Store.GetJob(job.JobId)!.Status);

        reader.Output = new InteractiveTranscript("claude-native", "DONE", ["waiting", "DONE"], Completed: true);
        control.Status = InteractiveAgentStatus.Idle;
        await attempt.WaitAsync(deadline.Token);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(job.JobId)!.Status);
    }

    [Fact]
    public async Task Expired_background_wait_keeps_the_pane_out_of_idle_close()
    {
        // The task may still run after the wait expired: an idle sweep must not close its pane.
        var reader = new MutableReader(new InteractiveTranscript("claude-native", "waiting", ["waiting"], PendingBackgroundTasks: true)
        { WaitingOnBackground = true });
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        using var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromSeconds(10), idleTimeout: TimeSpan.Zero, backgroundWaitLimit: TimeSpan.FromMilliseconds(100));
        var run = backend.Start(new BackendRequest("job", "corr", "work", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);

        var evidence = await Collect(run, TestContext.Current.CancellationToken);
        Assert.Equal("background_wait_expired", Assert.IsType<BackendEvidence.AgentError>(evidence[^1]).Code);
        await run.DisposeAsync();
        await backend.SweepRetainedAsync();

        Assert.False(control.Stopped);
        Assert.NotNull(backend.LaunchIdentity("claude-native")); // Still retained for a follow-up in the same pane.
    }

    [Fact]
    public async Task Blocked_turn_that_completes_while_still_blocked_completes()
    {
        using var f = new JobFixture();
        var job = f.Submit("herdr-blocked-done");
        var claim = f.Store.BeginNextAttempt()!;
        var reader = new MutableReader(new InteractiveTranscript("claude-native", "working", ["working"]));
        var control = new FakeControl { Status = InteractiveAgentStatus.Blocked };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromMilliseconds(20));
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var attempt = dispatcher.RunAttemptAsync(claim, deadline.Token);
        while (f.Store.GetJob(job.JobId)?.ReasonCode != "interactive_agent_blocked")
        {
            await Task.Delay(10, deadline.Token);
        }

        reader.Output = new InteractiveTranscript("claude-native", "DONE", ["working", "DONE"], Completed: true);
        await attempt.WaitAsync(deadline.Token);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(job.JobId)!.Status);
        Assert.Equal("DONE", f.Store.GetJob(job.JobId)!.ResultText);
    }

    [Fact]
    public async Task Verified_exited_session_releases_fence_after_cleanup()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var control = new FakeControl { Status = InteractiveAgentStatus.Gone };
        var backend = new HerdrInteractiveBackend(control, new FakeReader(null), InteractiveAgentKind.Codex, state.Path);
        var job = f.Submit("exited");
        var claim = f.Store.BeginNextAttempt()!;
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(claim, TestContext.Current.CancellationToken);
        Assert.True(control.Stopped);
        Assert.Equal(JobStatus.NeedsReconciliation, f.Store.GetJob(job.JobId)!.Status);
        Assert.False(f.Store.IsSessionFenced(job.JobId));
    }

    [Fact]
    public async Task StartsRealTuiSurfaceAndEmitsNativeSessionAndResult()
    {
        var control = new FakeControl();
        var reader = new FakeReader(new InteractiveTranscript("native-1", "finished", Completed: true));
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, Path.GetTempPath());
        await using var run = backend.Start(new BackendRequest("job-1", "corr-1", "do work", "") { WorkingDirectory = Path.GetTempPath() });

        Assert.Equal(InteractiveAgentKind.Codex, control.Launch?.Kind);
        Assert.Null(run.ProcessId);
        await run.DeliverAsync(CancellationToken.None);
        var evidence = await Collect(run, TestContext.Current.CancellationToken);

        Assert.Contains("atf-corr:corr-1", control.Prompt);
        Assert.Collection(evidence,
            e => Assert.Equal(new BackendEvidence.Ack("corr-1"), e),
            e => Assert.Equal(new BackendEvidence.Session("corr-1", "native-1"), e),
            e => Assert.Equal(new BackendEvidence.Result("corr-1", "finished"), e),
            e => Assert.IsType<BackendEvidence.EndOfOutput>(e));
    }

    [Fact]
    public async Task StreamsNewTranscriptMessagesToJobLogWhileWorking()
    {
        var root = Path.Combine(Path.GetTempPath(), "atf-herdr-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var logs = new JobLogs(root);
            var control = new FakeControl { Statuses = new Queue<InteractiveAgentStatus>([InteractiveAgentStatus.Working, InteractiveAgentStatus.Done]) };
            var reader = new SequenceReader(
                new InteractiveTranscript("native-1", "planning", ["planning"]),
                new InteractiveTranscript("native-1", "finished", ["planning", "finished"], Completed: true));
            var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, root);
            await using var run = backend.Start(new BackendRequest("job-1", "corr-1", "do work", "")
            {
                WorkingDirectory = root,
                Output = logs.BeginRun("job-1", "run-1", "codex"),
            });
            await run.DeliverAsync(CancellationToken.None);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await using var evidence = run.ReadEvidenceAsync(deadline.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
            Assert.True(await evidence.MoveNextAsync()); // Ack
            Assert.True(await evidence.MoveNextAsync()); // Session from the working poll
            Assert.Contains("planning\n", logs.Read("job-1").Text);
            Assert.DoesNotContain("finished\n", logs.Read("job-1").Text);

            while (await evidence.MoveNextAsync()) { }
            var text = logs.Read("job-1").Text;
            Assert.Equal(1, text.Split("planning\n", StringSplitOptions.None).Length - 1);
            Assert.Equal(1, text.Split("finished\n", StringSplitOptions.None).Length - 1);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task FollowUpUsesNativeResumeArgumentsAndSameSession()
    {
        var control = new FakeControl();
        var reader = new FakeReader(new InteractiveTranscript("native-1", "follow-up finished", Completed: true));
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath());
        await using var run = backend.Start(new BackendRequest("job-2", "corr-2", "continue", "")
        {
            WorkingDirectory = Path.GetTempPath(),
            ResumeSessionId = "native-1",
        });
        await run.DeliverAsync(CancellationToken.None);
        var evidence = await Collect(run, TestContext.Current.CancellationToken);

        Assert.Equal("native-1", control.Launch?.ResumeSessionId);
        Assert.Equal(["--permission-mode", "bypassPermissions", "--settings", "{\"skipDangerousModePermissionPrompt\":true}",
            "--disallowed-tools", "AskUserQuestion", "--resume", "native-1"],
            HerdrAgentControl.AgentArguments(control.Launch!));
        Assert.Contains(evidence, e => e == new BackendEvidence.Session("corr-2", "native-1"));
        Assert.Contains(evidence, e => e == new BackendEvidence.Result("corr-2", "follow-up finished"));
    }

    [Fact]
    public async Task Interrupt_keeps_the_live_tab_and_prompts_it_again()
    {
        var control = new FakeControl { Status = InteractiveAgentStatus.Working };
        var backend = new HerdrInteractiveBackend(control,
            new FakeReader(new InteractiveTranscript("native-1", null)), InteractiveAgentKind.Codex, Path.GetTempPath());
        var parentPhases = new List<string>();
        var childPhases = new List<string>();
        var first = backend.Start(new BackendRequest("parent", "corr-parent", "first", "")
        { WorkingDirectory = Path.GetTempPath(), StartupProgress = parentPhases.Add });
        await first.DeliverAsync(CancellationToken.None);
        await using (var evidence = first.ReadEvidenceAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await evidence.MoveNextAsync()); // ack
            Assert.True(await evidence.MoveNextAsync()); // native session
            Assert.Equal(new BackendEvidence.Session("corr-parent", "native-1"), evidence.Current);
        }

        first.InterruptTurn();
        await first.DisposeAsync();
        Assert.Equal(1, control.Interrupts);
        Assert.False(control.Stopped);

        var original = control.Launch;
        await using var second = backend.Start(new BackendRequest("child", "corr-child", "second", "")
        { WorkingDirectory = Path.GetTempPath(), ResumeSessionId = "native-1", StartupProgress = childPhases.Add });
        await second.DeliverAsync(CancellationToken.None);
        Assert.Equal(1, control.Starts);
        Assert.Same(original, control.Launch);
        Assert.Contains("second", control.Prompt);
        Assert.Equal(["ready", "submitted"], parentPhases);
        Assert.Equal(["ready", "submitted"], childPhases);
    }

    [Fact]
    public async Task ChangedFollowUpSelectionResumesInANewTab()
    {
        var control = new FakeControl { Status = InteractiveAgentStatus.Working };
        var backend = new HerdrInteractiveBackend(control,
            new FakeReader(new InteractiveTranscript("native-1", null)), InteractiveAgentKind.Codex, Path.GetTempPath());
        var first = backend.Start(new BackendRequest("parent", "corr-parent", "first", "model=gpt-6-luna;effort=high")
        { WorkingDirectory = Path.GetTempPath() });
        await first.DeliverAsync(CancellationToken.None);
        await using (var evidence = first.ReadEvidenceAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await evidence.MoveNextAsync());
            Assert.True(await evidence.MoveNextAsync());
        }
        first.InterruptTurn();
        await first.DisposeAsync();
        // The interrupted agent is idle again; a working one is never closed for a new selection.
        control.Status = InteractiveAgentStatus.Idle;

        await using var second = backend.Start(new BackendRequest("child", "corr-child", "second", "model=gpt-6-sol;effort=medium")
        { WorkingDirectory = Path.GetTempPath(), ResumeSessionId = "native-1" });
        Assert.True(control.Stopped);
        Assert.Equal(2, control.Starts);
        Assert.Equal("gpt-6-sol", control.Launch?.Model);
        Assert.Equal("medium", control.Launch?.Effort);
        Assert.Equal("native-1", control.Launch?.ResumeSessionId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Unclaimed_interrupted_follow_up_closes_its_tab_on_stop_or_ttl(bool expire, bool stopBeforeInterrupt)
    {
        using var f = new JobFixture();
        var control = new FakeControl { Status = InteractiveAgentStatus.Working };
        var backend = new HerdrInteractiveBackend(control,
            new FakeReader(new InteractiveTranscript("native-1", null)), InteractiveAgentKind.Codex, Path.GetTempPath());
        var catalog = new BackendCatalog().Register(BackendCatalog.Codex, () => backend);
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, true, f.Admission, catalog.Names);
        var parent = accept.Execute(new SubmitJobRequest("parent", "first", null, false)
        { Backend = BackendCatalog.Codex, Cwd = Path.GetTempPath() }).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        var first = backend.Start(new BackendRequest(parent.JobId, claim.Correlation, "first", "") { WorkingDirectory = Path.GetTempPath() });
        await first.DeliverAsync(CancellationToken.None);
        await using (var evidence = first.ReadEvidenceAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await evidence.MoveNextAsync());
            Assert.True(await evidence.MoveNextAsync());
        }
        Assert.True(f.Store.RecordSession(new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation), "native-1"));
        var child = new FollowUpJob(f.Store, JobFixture.Operator, accept, _ => { }).Execute(
            new FollowUpRequest(parent.JobId, "second", "child") { Interrupt = true, QueueTtlSeconds = expire ? 1 : null }).Job!;
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        if (stopBeforeInterrupt)
        {
            new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning, dispatcher.CloseUnclaimedFollowUp).Execute(child.JobId);
        }
        first.InterruptTurn();
        f.Store.ReconcileStoppedJob(parent.JobId); // This test drives the verified interrupt without DispatchJob.
        await first.DisposeAsync();
        if (stopBeforeInterrupt)
        {
            dispatcher.CloseInterruptedIfUnclaimed(parent.JobId);
        }
        if (expire)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1100), TestContext.Current.CancellationToken);
            dispatcher.SweepExpiredQueued();
        }
        else if (!stopBeforeInterrupt)
        {
            new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning, dispatcher.CloseUnclaimedFollowUp).Execute(child.JobId);
        }

        Assert.Equal(JobStatus.Cancelled, f.Store.GetJob(child.JobId)!.Status);
        Assert.True(control.Stopped);
        await using var resumed = backend.Start(new BackendRequest("later", "corr-later", "later", "")
        { WorkingDirectory = Path.GetTempPath(), ResumeSessionId = "native-1" });
        Assert.Equal(2, control.Starts); // The cancelled child cannot hand off the old pane.
    }

    [Fact]
    public async Task Stopping_one_queued_follow_up_keeps_the_tab_for_a_queued_sibling()
    {
        using var f = new JobFixture();
        var control = new FakeControl { Status = InteractiveAgentStatus.Working };
        var backend = new HerdrInteractiveBackend(control,
            new FakeReader(new InteractiveTranscript("native-1", null)), InteractiveAgentKind.Codex, Path.GetTempPath());
        var catalog = new BackendCatalog().Register(BackendCatalog.Codex, () => backend);
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, true, f.Admission, catalog.Names);
        var parent = accept.Execute(new SubmitJobRequest("parent", "first", null, false)
        { Backend = BackendCatalog.Codex, Cwd = Path.GetTempPath() }).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        var first = backend.Start(new BackendRequest(parent.JobId, claim.Correlation, "first", "") { WorkingDirectory = Path.GetTempPath() });
        await first.DeliverAsync(CancellationToken.None);
        await using (var evidence = first.ReadEvidenceAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await evidence.MoveNextAsync());
            Assert.True(await evidence.MoveNextAsync());
        }
        Assert.True(f.Store.RecordSession(new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation), "native-1"));
        var followUp = new FollowUpJob(f.Store, JobFixture.Operator, accept, _ => { });
        var child = followUp.Execute(new FollowUpRequest(parent.JobId, "second", "child") { Interrupt = true }).Job!;
        first.InterruptTurn();
        f.Store.ReconcileStoppedJob(parent.JobId); // This test drives the verified interrupt without DispatchJob.
        await first.DisposeAsync();
        var sibling = followUp.Execute(new FollowUpRequest(parent.JobId, "third", "sibling")).Job!;
        Assert.Equal(JobStatus.Queued, f.Store.GetJob(sibling.JobId)!.Status);
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });

        new StopJob(f.Store, JobFixture.Operator, dispatcher.CancelRunning, dispatcher.CloseUnclaimedFollowUp).Execute(child.JobId);

        Assert.False(control.Stopped);
        await using var resumed = backend.Start(new BackendRequest(sibling.JobId, "corr-sibling", "third", "")
        { WorkingDirectory = Path.GetTempPath(), ResumeSessionId = "native-1" });
        Assert.Equal(1, control.Starts);
    }

    [Fact]
    public void Restart_logs_and_keeps_unprovable_Herdr_record_without_blocking_startup()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(),
            "Herdr does not run on Windows; its ownership record uses Unix file modes.");
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var launch = new InteractiveLaunch(InteractiveAgentKind.Codex, "atftest", state.Path, null, null,
            Path.Combine(state.Path, "herdr", "atftest.bootstrap"));
        Directory.CreateDirectory(Path.GetDirectoryName(launch.BootstrapPath)!);
        HerdrOwnedSessions.Save(launch, new OwnedHerdrSession("atf-test", "/tmp/atf-test.sock", 123, 456, "owner", "workspace"));
        var logs = new List<string>();

        var recovered = new RecoverOnStartup(f.Store, () => HerdrOwnedSessions.Recover(state.Path,
            _ => throw new InvalidOperationException("recovery must not invoke stop"), logs.Add)).Execute();

        Assert.Empty(recovered);
        Assert.Contains(logs, l => l.Contains("preserved owned Herdr"));
        Assert.True(File.Exists(HerdrOwnedSessions.PathFor(launch))); // Retried on the next start.
    }

    [Fact]
    public void Restart_preserves_recorded_Herdr_session_and_fences_interrupted_follow_up()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(),
            "Herdr does not run on Windows; its ownership record uses Unix file modes.");
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var parent = f.Submit("parent");
        var claim = f.Store.BeginNextAttempt()!;
        Assert.True(f.Store.RecordSession(new RunRef(parent.JobId, claim.RunId, claim.Generation, claim.Correlation), "native-1"));
        var child = f.Store.AcceptOrGet(new NewJob(JobFixture.Operator.Principal, JobFixture.Operator.Team,
            JobFixture.Operator.Agent, FollowUpJob.Operation, "child", "fingerprint", "second", "")
        { ParentJobId = parent.JobId, InterruptParent = true }, f.Limits.QueueLimit);
        if (child is not Accepted acceptedChild)
        {
            throw new InvalidOperationException("expected acceptance");
        }
        var childJob = acceptedChild.Job;
        var launch = new InteractiveLaunch(InteractiveAgentKind.Codex, "atftest", state.Path, null, null,
            Path.Combine(state.Path, "herdr", "atftest.bootstrap"));
        Directory.CreateDirectory(Path.GetDirectoryName(launch.BootstrapPath)!);
        launch = launch with { JobId = parent.JobId };
        var owned = new OwnedHerdrSession("atf-test", "/tmp/atf-test.sock", 123, 456, "owner", "workspace");
        HerdrOwnedSessions.Save(launch, owned);

        var recovered = new RecoverOnStartup(f.Store, () =>
            HerdrOwnedSessions.Recover(state.Path, f.Store.FenceSession, _ => { })).Execute();

        Assert.Empty(recovered);
        Assert.True(File.Exists(HerdrOwnedSessions.PathFor(launch)));
        Assert.True(f.Store.IsSessionFenced(childJob.JobId));
        Assert.Null(f.Store.BeginNextAttempt());
        var unrelated = f.Submit("unrelated");
        Assert.Equal(unrelated.JobId, f.Store.BeginNextAttempt()!.Job.JobId);
        f.Store.ReconcileStoppedSession(parent.JobId);
        Assert.Equal(childJob.JobId, f.Store.BeginNextAttempt()!.Job.JobId);
    }

    [Fact]
    public async Task Settled_turn_retains_owned_tab_until_follow_up_or_stop_agent()
    {
        var control = new FakeControl { Status = InteractiveAgentStatus.Done };
        var backend = new HerdrInteractiveBackend(control,
            new FakeReader(new InteractiveTranscript("native-1", "finished", Completed: true)), InteractiveAgentKind.Claude, Path.GetTempPath());
        var first = backend.Start(new BackendRequest("parent", "corr-parent", "first", "") { WorkingDirectory = Path.GetTempPath() });
        await first.DeliverAsync(CancellationToken.None);
        await Collect(first, TestContext.Current.CancellationToken);
        var binding = new NativeTranscriptBinding("native-1", "/private/native.jsonl");
        control.Launch!.NativeTranscript = binding;
        await first.DisposeAsync();
        Assert.False(control.Stopped);

        first.InterruptTurn();
        Assert.Equal(0, control.Interrupts);

        await using var second = backend.Start(new BackendRequest("child", "corr-child", "second", "")
        { WorkingDirectory = Path.GetTempPath(), ResumeSessionId = "native-1" });
        Assert.Equal(1, control.Starts);
        Assert.Null(control.Launch!.ResumeSessionId);
        Assert.Same(binding, control.Launch.NativeTranscript);
        await second.DeliverAsync(CancellationToken.None);
        Assert.Contains(new BackendEvidence.Result("corr-child", "finished"), await Collect(second, TestContext.Current.CancellationToken));
        await second.DisposeAsync();
        Assert.True(backend.StopIdleSession("native-1"));
        Assert.True(control.Stopped);
        Assert.False(backend.StopIdleSession("native-1"));
    }

    [Fact]
    public async Task Dead_retained_tab_is_reopened_with_its_native_session()
    {
        using var state = new TempStateDir();
        var control = new FakeControl();
        var backend = new HerdrInteractiveBackend(control,
            new FakeReader(new InteractiveTranscript("native-1", "finished", Completed: true)), InteractiveAgentKind.Claude, state.Path);
        await using var first = backend.Start(new BackendRequest("parent", "first", "work", "") { WorkingDirectory = state.Path });
        await first.DeliverAsync(CancellationToken.None);
        await Collect(first, TestContext.Current.CancellationToken);
        await first.DisposeAsync();
        Assert.True(backend.HasIdleSession("native-1"));
        control.Status = InteractiveAgentStatus.Gone;
        await using var revived = backend.Start(new BackendRequest("child", "second", "continue", "")
        { WorkingDirectory = state.Path, ResumeSessionId = "native-1" });
        Assert.Equal(2, control.Starts);
        Assert.Equal("native-1", control.Launch!.ResumeSessionId);
        Assert.False(control.Stopped);
    }

    [Fact]
    public async Task Failed_liveness_probe_keeps_retained_tab_reuse()
    {
        using var state = new TempStateDir();
        var control = new FakeControl();
        var backend = new HerdrInteractiveBackend(control,
            new FakeReader(new InteractiveTranscript("native-1", "finished", Completed: true)), InteractiveAgentKind.Claude, state.Path);
        await using var first = backend.Start(new BackendRequest("parent", "first", "work", "") { WorkingDirectory = state.Path });
        await first.DeliverAsync(CancellationToken.None);
        await Collect(first, TestContext.Current.CancellationToken);
        await first.DisposeAsync();
        control.FailStatus = true;
        await using var second = backend.Start(new BackendRequest("child", "second", "continue", "")
        { WorkingDirectory = state.Path, ResumeSessionId = "native-1" });
        Assert.Equal(1, control.Starts);
        Assert.False(control.Stopped);
    }

    [Fact]
    public async Task Interrupt_cancels_a_deferred_prompt_before_escape_so_it_is_never_submitted()
    {
        var control = new FakeControl { HangPrompt = true, InterruptGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var backend = new HerdrInteractiveBackend(control, new FakeReader(null), InteractiveAgentKind.Codex, Path.GetTempPath());
        await using var run = backend.Start(new BackendRequest("job", "corr", "cancelled instruction", "") { WorkingDirectory = Path.GetTempPath() });
        var delivery = run.DeliverAsync(CancellationToken.None);

        var interrupt = Task.Run(run.InterruptTurn, TestContext.Current.CancellationToken);
        await Bounded.Until(() => control.Interrupts == 1, "interrupt started");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery);
        control.InterruptGate.SetResult(); // Interrupt completion is delayed past the cancellation.
        await interrupt;

        Assert.True(control.PromptCancelledAtInterrupt);
        Assert.Equal(0, control.Prompts);
        Assert.False(control.Prompted);
    }

    [Fact]
    public async Task Binding_error_is_uncertain_without_acknowledgement_or_result()
    {
        var control = new FakeControl();
        var backend = new HerdrInteractiveBackend(control,
            new FakeReader(new InteractiveTranscript("", null, BindingError: "interactive_binding_ambiguous")),
            InteractiveAgentKind.Codex, Path.GetTempPath());
        await using var run = backend.Start(new BackendRequest("job", "corr", "first", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);
        var evidence = await Collect(run, TestContext.Current.CancellationToken);
        Assert.Contains(new BackendEvidence.ProtocolError("interactive_binding_ambiguous"), evidence);
        Assert.DoesNotContain(evidence, item => item is BackendEvidence.Ack or BackendEvidence.Session or BackendEvidence.Result);
        Assert.Equal(1, control.Prompts);
    }

    [Fact]
    public void PiResumeUsesContinueInTheLocatedSessionDirectory()
    {
        var launch = new InteractiveLaunch(InteractiveAgentKind.Pi, "atftest", "/tmp", "native-pi", "/tmp/pi-one", "/tmp/bootstrap");
        var args = HerdrAgentControl.AgentArguments(launch);
        Assert.Contains("--continue", args);
        Assert.DoesNotContain("--session-id", args);
        Assert.Contains("/tmp/pi-one", args);
        Assert.Contains("--approve", args);
    }

    [Fact]
    public void CodexTrustsOnlyTheLaunchDirectoryViaConfigOverride()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(),
            "Windows does not permit \" in a folder name; see WtInteractiveBackendTests.FreshWindowsCodexDirectoryIsTrustedOnlyInTheLaunchArguments.");
        using var state = new TempStateDir();
        var cwd = Path.Combine(state.Path, "atf-new-'\"project.v1");
        Directory.CreateDirectory(cwd);
        var launch = new InteractiveLaunch(InteractiveAgentKind.Codex, "atftest", cwd, null, null, "/tmp/bootstrap");

        var args = HerdrAgentControl.AgentArguments(launch);

        // Codex keys trust by the physical directory (macOS /tmp is /private/tmp).
        var key = PhysicalPath.Resolve(cwd)!;
        Assert.Equal(["-c", "projects={\"" + key.Replace("\"", "\\\"") + "\"={trust_level='trusted'}}"],
            args.SkipWhile(arg => arg != "-c").Take(2));
    }

    [Theory]
    [InlineData(InteractiveAgentKind.Codex, "│ model: loading\n› Ask Codex\n? for shortcuts", false)]
    [InlineData(InteractiveAgentKind.Codex, "Do you trust this directory?", false)]
    [InlineData(InteractiveAgentKind.Codex, "model: GPT-6-Luna\n› Ask Codex\n? for shortcuts", true)]
    [InlineData(InteractiveAgentKind.Codex, "Finished loading files\n› Ask Codex\n? for shortcuts", true)]
    [InlineData(InteractiveAgentKind.Claude, "Select login method:\n❯ 1. Claude account", false)]
    [InlineData(InteractiveAgentKind.Claude, "❯ Try a task\nbypass permissions on", true)]
    [InlineData(InteractiveAgentKind.Claude, "❯\u00a0Try a task\nbypass permissions on", true)]
    [InlineData(InteractiveAgentKind.Pi, "pi v0.87.1\nLoading extensions", false)]
    [InlineData(InteractiveAgentKind.Pi, "──────\n\n──────\n/tmp/work\ngpt-6-luna", true)]
    // Codex 0.180.0 in a 45-column pane: the warning count removes "? for shortcuts".
    [InlineData(InteractiveAgentKind.Codex, "› Ask Codex to do anything\n\n  ← for agents     ⚠ 2 warnings · f2 to view", true)]
    [InlineData(InteractiveAgentKind.Codex, "› Ask Codex to do anythi", true)]
    [InlineData(InteractiveAgentKind.Codex, "│ model: loading\n› Ask Codex to do anything\n  ← for agents     ⚠ 2 warnings · f2 to view", false)]
    [InlineData(InteractiveAgentKind.Codex, "Do you trust the contents of this directory?\n› 1. Yes, continue\n  2. No, quit", false)]
    public void Readiness_requires_the_rendered_input_editor(InteractiveAgentKind kind, string screen, bool ready) =>
        Assert.Equal(ready, HerdrAgentControl.HasInputEditor(kind, screen));

    [Theory]
    [InlineData(InteractiveAgentKind.Claude, "model=opus;effort=high", "--model", "opus", "--effort", "high")]
    [InlineData(InteractiveAgentKind.Codex, "model=gpt-6-sol;effort=xhigh", "-m", "gpt-6-sol", "-c", "model_reasoning_effort=\"xhigh\"")]
    [InlineData(InteractiveAgentKind.Pi, "model=gpt-6-luna;effort=max", "--model", "openai-codex/gpt-6-luna", "--thinking", "max")]
    public void LaunchAndResumeCarryResolvedSelection(InteractiveAgentKind kind, string options,
        string modelFlag, string model, string effortFlag, string effort)
    {
        var launch = new InteractiveLaunch(kind, "atftest", "/tmp", "native-1", "/tmp/pi-one", "/tmp/bootstrap")
            .WithSelection(options);
        var args = HerdrAgentControl.AgentArguments(launch);
        Assert.Equal([modelFlag, model], args.SkipWhile(arg => arg != modelFlag).Take(2));
        var effortIndex = args.ToList().IndexOf(effort);
        Assert.True(effortIndex > 0);
        Assert.Equal(effortFlag, args[effortIndex - 1]);
        Assert.Contains(kind switch { InteractiveAgentKind.Claude => "--resume", InteractiveAgentKind.Codex => "resume", _ => "--continue" }, args);
    }

    [Fact]
    public void MissingDesktopNeverFallsBackToHeadless()
    {
        var control = new FakeControl { Unavailable = true };
        var backend = new HerdrInteractiveBackend(control, new FakeReader(null), InteractiveAgentKind.Codex, Path.GetTempPath());
        Assert.Throws<InvalidOperationException>(() => backend.Start(new BackendRequest("job", "corr", "text", "") { WorkingDirectory = Path.GetTempPath() }));
        Assert.False(control.Prompted);
    }

    [Fact]
    public void PiTranscriptRequiresTheTurnMarkerAndReturnsNativeSession()
    {
        var root = Path.Combine(Path.GetTempPath(), "atf-transcript-" + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(root, "pi-sessions", "one");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "session.jsonl"),
            [
                """{"type":"session","id":"pi-native"}""",
                """{"type":"message","message":{"role":"assistant","content":[{"type":"text","text":"old answer"}]}}""",
                """{"type":"message","message":{"role":"user","content":[{"type":"text","text":"atf-corr:new-turn"}]}}""",
                """{"type":"message","message":{"role":"assistant","content":[{"type":"text","text":"new answer"}]}}""",
                """{"type":"last-prompt","lastPrompt":"atf-corr:new-turn"}""",
            ]);
            var reader = new InteractiveTranscriptReader();
            var launch = new InteractiveLaunch(InteractiveAgentKind.Pi, "atftest", root, null, dir, Path.Combine(root, "bootstrap"));
            Assert.Equal(dir, reader.FindPiSessionDirectory(Path.Combine(root, "pi-sessions"), "pi-native"));
            var transcript = reader.Read(launch, "atf-corr:new-turn", DateTimeOffset.UtcNow);
            Assert.Equal("pi-native", transcript?.SessionId);
            Assert.Equal("new answer", transcript?.Message);
            Assert.Equal(["new answer"], transcript?.Progress);
            Assert.Null(reader.Read(launch, "atf-corr:other-turn", DateTimeOffset.UtcNow));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task HerdrControlFaultsBecomeEvidenceNotDispatcherFaults()
    {
        // Wait for terminal evidence, not a polling schedule: a loaded runner may
        // delay the consecutive failed probes beyond Collect's ordinary two-second bound.
        var cancellationToken = TestContext.Current.CancellationToken;
        var failedPrompt = new HerdrInteractiveBackend(new FakeControl { FailPrompt = true }, new FakeReader(null), InteractiveAgentKind.Codex, Path.GetTempPath(), startupTimeout: TimeSpan.FromMilliseconds(20));
        await using (var run = failedPrompt.Start(new BackendRequest("job", "corr", "text", "") { WorkingDirectory = Path.GetTempPath() }))
        {
            await run.DeliverAsync(CancellationToken.None);
            Assert.Equal([new BackendEvidence.ProtocolError("interactive_delivery_not_confirmed", "ATF did not send the task: herdr agent prompt exited 1: agent_blocked.")], await Collect(run, cancellationToken));
        }

        var failedStatus = new HerdrInteractiveBackend(new FakeControl { FailStatus = true }, new FakeReader(null), InteractiveAgentKind.Codex, Path.GetTempPath());
        await using (var run = failedStatus.Start(new BackendRequest("job", "corr", "text", "") { WorkingDirectory = Path.GetTempPath() }))
        {
            await run.DeliverAsync(CancellationToken.None);
            var failure = Assert.Single(await Collect(run, cancellationToken), evidence => evidence is BackendEvidence.ProtocolError { Code: "interactive_control_failed" });
            Assert.Contains("herdr agent get exited 1: io", ((BackendEvidence.ProtocolError)failure).Details);
        }
    }

    [Fact]
    public async Task UncertainPromptCompletesWhenNativeRecordAppearsLater()
    {
        var control = new FakeControl { FailPrompt = true };
        var reader = new DelayedReader(2, new InteractiveTranscript("native", "finished", Completed: true));
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex,
            Path.GetTempPath(), startupTimeout: TimeSpan.FromSeconds(2));
        await using var run = backend.Start(new BackendRequest("job", "corr", "work", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);
        var evidence = await Collect(run, TestContext.Current.CancellationToken);
        Assert.Contains(new BackendEvidence.Ack("corr"), evidence);
        Assert.Contains(new BackendEvidence.Result("corr", "finished"), evidence);
        Assert.DoesNotContain(evidence, item => item is BackendEvidence.ProtocolError);
    }

    [Fact]
    public async Task One_transient_gone_sample_does_not_end_a_live_turn()
    {
        var control = new FakeControl
        {
            Status = InteractiveAgentStatus.Working,
            Statuses = new([InteractiveAgentStatus.Working, InteractiveAgentStatus.Gone, InteractiveAgentStatus.Working]),
        };
        var partial = new InteractiveTranscript("native", "running verify", ["running verify"]);
        var reader = new SequenceReader(partial, partial, new InteractiveTranscript("native", "finished", ["finished"], Completed: true));
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, Path.GetTempPath());
        await using var run = backend.Start(new BackendRequest("job", "corr", "work", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);
        var evidence = await Collect(run, TestContext.Current.CancellationToken);
        Assert.Contains(new BackendEvidence.Result("corr", "finished"), evidence);
        Assert.DoesNotContain(evidence, item => item is BackendEvidence.ProtocolError);
    }

    [Fact]
    public async Task ExitedAgentClosesItsOwnedSession()
    {
        var control = new FakeControl { Status = InteractiveAgentStatus.Gone };
        var backend = new HerdrInteractiveBackend(control, new FakeReader(null), InteractiveAgentKind.Claude, Path.GetTempPath());
        var run = backend.Start(new BackendRequest("job", "corr", "text", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);
        Assert.Contains(new BackendEvidence.ProtocolError("interactive_agent_exited"), await Collect(run, TestContext.Current.CancellationToken));
        await run.DisposeAsync();
        Assert.True(control.Stopped);
    }

    [Fact]
    public async Task GoneProbeWithLivePaneNeverClosesIt()
    {
        var control = new FakeControl { Status = InteractiveAgentStatus.Gone, PaneGone = false };
        var backend = new HerdrInteractiveBackend(control, new FakeReader(null), InteractiveAgentKind.Claude, Path.GetTempPath());
        var run = backend.Start(new BackendRequest("job", "corr", "text", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);
        Assert.Contains(new BackendEvidence.ProtocolError("interactive_agent_exited"), await Collect(run, TestContext.Current.CancellationToken));
        await run.DisposeAsync();
        Assert.False(control.Stopped);
        Assert.False(run.OwnedSessionStopped);
    }

    [Fact]
    public async Task UnverifiedProbesThenTranscriptCompletionStillYieldsTheResult()
    {
        // Six real 250 ms poll delays come before the result: a loaded full-suite run needs more than a few seconds of slack.
        var control = new FakeControl { Statuses = new Queue<InteractiveAgentStatus>(Enumerable.Repeat(InteractiveAgentStatus.Unverified, 6)) };
        var reader = new DelayedReader(6, new InteractiveTranscript("native-1", "finished", ["finished"], Completed: true));
        using var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
            settleTimeout: TimeSpan.FromSeconds(10));
        var run = backend.Start(new BackendRequest("job", "corr", "text", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);

        var evidence = await Collect(run, TestContext.Current.CancellationToken);
        await run.DisposeAsync();

        Assert.Contains(new BackendEvidence.Result("corr", "finished"), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.ProtocolError);
        Assert.False(control.Stopped);
    }

    [Theory]
    [InlineData(InteractiveAgentKind.Claude)]
    [InlineData(InteractiveAgentKind.Codex)]
    [InlineData(InteractiveAgentKind.Pi)]
    public async Task Idle_before_late_transcript_never_resends_and_late_completion_wins(InteractiveAgentKind kind)
    {
        // Herdr reports idle long before the native transcript flushes (e.g. after a
        // timed-out/stalled prompt submission that was swallowed as uncertain).
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var reader = new SequenceReader(null, null, null, null, null, null, null, null,
            new InteractiveTranscript("native-1", "finished", ["finished"], Completed: true));
        var backend = new HerdrInteractiveBackend(control, reader, kind, Path.GetTempPath(), TimeSpan.FromSeconds(10));
        await using var run = backend.Start(new BackendRequest("job", "corr", "text", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);

        var evidence = await Collect(run, TestContext.Current.CancellationToken);

        Assert.Equal(1, control.Prompts);
        Assert.Contains(new BackendEvidence.Result("corr", "finished"), evidence);
    }

    [Theory]
    [InlineData(false)] // Transcript never appears (missing or unreadable).
    [InlineData(true)]  // Interim commentary only; no native completion record.
    public async Task Idle_without_native_completion_becomes_uncertain_without_resend(bool interim)
    {
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var reader = new FakeReader(interim ? new InteractiveTranscript("native-1", "let me check", ["let me check"]) : null);
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Codex, Path.GetTempPath(), TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(600));
        var run = backend.Start(new BackendRequest("job", "corr", "text", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);

        var evidence = await Collect(run, TestContext.Current.CancellationToken);
        await run.DisposeAsync();

        Assert.Equal(1, control.Prompts);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.Result);
        Assert.Equal(interim, evidence.Any(e => e is BackendEvidence.Ack));
        Assert.Equal(interim ? new BackendEvidence.ProtocolError("interactive_completion_unobserved")
            : new BackendEvidence.ProtocolError("interactive_delivery_not_confirmed", "ATF sent the task one time without confirmation. " + IInteractiveTranscriptReader.NoSessionLog), evidence[^1]);
        Assert.False(control.Stopped); // Uncertain tabs are kept, with or without a native session ID.
    }

    [Fact]
    public async Task Background_task_wait_does_not_expire_as_idle_or_complete_with_interim_text()
    {
        var waiting = new InteractiveTranscript("native-1", "waiting", ["waiting"], PendingBackgroundTasks: true);
        var reader = new SequenceReader(waiting, waiting, waiting, waiting,
            new InteractiveTranscript("native-1", "DONE", ["waiting", "DONE"], Completed: true));
        var control = new FakeControl { Status = InteractiveAgentStatus.Idle };
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Claude, Path.GetTempPath(), TimeSpan.FromMilliseconds(100));
        await using var run = backend.Start(new BackendRequest("job", "corr", "sleep", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);
        var evidence = await Collect(run, TestContext.Current.CancellationToken);
        Assert.Contains(new BackendEvidence.Result("corr", "DONE"), evidence);
        Assert.DoesNotContain(evidence, e => e is BackendEvidence.ProtocolError);
    }

    [Fact]
    public async Task Interim_text_while_idle_waits_for_the_completion_record()
    {
        var control = new FakeControl { Status = InteractiveAgentStatus.Done };
        var reader = new SequenceReader(
            new InteractiveTranscript("native-1", "interim", ["interim"]),
            new InteractiveTranscript("native-1", "interim", ["interim"]),
            new InteractiveTranscript("native-1", "final", ["interim", "final"], Completed: true));
        var backend = new HerdrInteractiveBackend(control, reader, InteractiveAgentKind.Pi, Path.GetTempPath(), TimeSpan.FromSeconds(10));
        await using var run = backend.Start(new BackendRequest("job", "corr", "text", "") { WorkingDirectory = Path.GetTempPath() });
        await run.DeliverAsync(CancellationToken.None);

        var evidence = await Collect(run, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(new BackendEvidence.Result("corr", "interim"), evidence);
        Assert.Contains(new BackendEvidence.Result("corr", "final"), evidence);
        Assert.Equal(1, control.Prompts);
    }

    [Theory]
    [InlineData("herdr --session atf-x exited 1: timeout", true)]
    [InlineData("herdr --session atf-x exited 1: agent_prompt_stalled", true)]
    [InlineData("herdr --session atf-x exited 1: agent_blocked", false)]
    public void StalledOrTimedOutPromptIsObservedNotFatal(string message, bool unsettled) =>
        Assert.Equal(unsettled, HerdrAgentControl.IsUnsettledPrompt(new HerdrLaunchException(message)));

    /// <summary>Opt-in live agent run; HerdrTerminal creates only an atf-test-* session.</summary>
    [Fact]
    public async Task RealHerdr_InteractiveCodexInOwnedTestSession()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ATF_REAL_HERDR") == "1", "set ATF_REAL_HERDR=1 for a live interactive Codex run");
        // ATF_HERDR_TEST_CWD lets the operator pre-trust an exact root in an isolated config;
        // a supplied directory that already exists is never deleted.
        var root = Environment.GetEnvironmentVariable("ATF_HERDR_TEST_CWD") is { Length: > 0 } supplied
            ? Path.GetFullPath(supplied) : Path.Combine("/tmp", "atf-herdr-turn-" + Guid.NewGuid().ToString("N"));
        var createdRoot = !Directory.Exists(root);
        Directory.CreateDirectory(root);
        var seed = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value, StringComparer.Ordinal);
        var terminal = new HerdrTerminal(new HerdrTerminalOptions { Environment = seed, SessionPrefix = "atf-test-" });
        var trace = new TracingControl(new HerdrAgentControl(terminal));
        // The reader resolves CODEX_HOME from the same seed the pane is launched with.
        var backend = new HerdrInteractiveBackend(trace, new InteractiveTranscriptReader(terminal.Env), InteractiveAgentKind.Codex, root);
        var correlation = Guid.NewGuid().ToString("N");
        IBackendRun? run = null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            run = backend.Start(new BackendRequest("real-test", correlation, "Reply exactly ATF_OK.", "model=gpt-6-luna;effort=high") { WorkingDirectory = root });
            await run.DeliverAsync(deadline.Token);
            var evidence = new List<BackendEvidence>();
            try
            {
                await foreach (var item in run.ReadEvidenceAsync(deadline.Token))
                {
                    evidence.Add(item);
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new Xunit.Sdk.XunitException("interactive result timeout; trace=" + trace.Events);
            }
            Assert.Contains(evidence, item => item is BackendEvidence.Session);
            var result = Assert.Single(evidence, item => item is BackendEvidence.Result);
            Assert.Contains("ATF_OK", ((BackendEvidence.Result)result).Output, StringComparison.Ordinal);
            Assert.Single(evidence, item => item is BackendEvidence.EndOfOutput);
            Assert.IsType<BackendEvidence.EndOfOutput>(evidence[^1]);
            Assert.Equal(1, trace.Prompts);

            // The native transcript must hold exactly one correlated user input (no resend).
            var codexHome = terminal.Env("CODEX_HOME") is { Length: > 0 } configured ? configured : Path.Combine(terminal.Env("HOME")!, ".codex");
            var marker = "atf-corr:" + correlation;
            var transcript = Assert.Single(Directory.EnumerateFiles(Path.Combine(codexHome, "sessions"), "rollout-*.jsonl", SearchOption.AllDirectories),
                path => File.GetLastWriteTimeUtc(path) >= DateTime.UtcNow.AddMinutes(-5) && File.ReadAllText(path).Contains(marker, StringComparison.Ordinal));
            Assert.Equal(1, File.ReadLines(transcript).Count(line => line.Contains(marker, StringComparison.Ordinal)
                && line.Contains("\"type\":\"response_item\"", StringComparison.Ordinal) && line.Contains("\"role\":\"user\"", StringComparison.Ordinal)));
        }
        finally
        {
            run?.TerminateOwnedChild();
            if (run is not null)
            {
                await run.DisposeAsync();
            }
            if (createdRoot)
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // Every scenario ends itself. A wall-clock limit here fails on a loaded host, because the poll delays are real.
    static async Task<List<BackendEvidence>> Collect(IBackendRun run, CancellationToken cancellationToken)
    {
        var result = new List<BackendEvidence>();
        await foreach (var evidence in run.ReadEvidenceAsync(cancellationToken))
        {
            result.Add(evidence);
        }
        return result;
    }

    [Fact]
    public async Task Idle_close_reports_false_without_probing_the_unbound_Herdr_launch()
    {
        var control = new FakeControl();
        var settings = new InteractiveRetentionSettings();
        using var backend = new HerdrInteractiveBackend(control,
            new FakeReader(new InteractiveTranscript("native-1", "finished", Completed: true)), InteractiveAgentKind.Claude,
            Path.GetTempPath(), retentionSettings: () => settings);
        Assert.Null(backend.HasLiveSession("unknown"));
        await using var first = backend.Start(new BackendRequest("parent", "first", "work", "") { WorkingDirectory = Path.GetTempPath() });
        await first.DeliverAsync(CancellationToken.None);
        await Collect(first, TestContext.Current.CancellationToken);
        await first.DisposeAsync();
        Assert.True(backend.HasLiveSession("native-1"));
        settings = settings with { MaxRetainedSessions = 0 };
        // A second settled turn applies the new cap and closes the owned pane.
        await using var second = backend.Start(new BackendRequest("child", "second", "next", "")
        { WorkingDirectory = Path.GetTempPath(), ResumeSessionId = "native-1" });
        await second.DeliverAsync(CancellationToken.None);
        await Collect(second, TestContext.Current.CancellationToken);
        await second.DisposeAsync();
        await Bounded.Until(() => control.Stopped, "pane closed after the sustained idle proof");
        control.FailStatus = true; // The real control throws after removing its binding.
        Assert.False(backend.HasLiveSession("native-1"));
    }

    [Fact]
    public async Task A_job_and_its_follow_up_accepted_as_sandboxed_under_headless_fail_when_the_daemon_now_launches_interactively()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, f.TestProfile, f.Admission, sandboxProbe: (_, _, _) => null);
        var headless = new ScriptedBackend(r => [new BackendEvidence.Session(r.Correlation, "s-1"), new BackendEvidence.Result(r.Correlation, "ok")]);
        var parent = accept.Execute(new SubmitJobRequest("k", "t", null, false) { SafetyMode = SafetyMode.Sandboxed }).Job!;
        using (var first = new DispatchJob(f.Store, headless, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { }))
        {
            await first.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        }
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(parent.JobId)!.Status);
        var child = new FollowUpJob(f.Store, JobFixture.Operator, accept).Execute(new FollowUpRequest(parent.JobId, "again", "k2")).Job!;
        var stale = accept.Execute(new SubmitJobRequest("k3", "t", null, false) { SafetyMode = SafetyMode.Sandboxed }).Job!;
        var control = new FakeControl();
        var herdr = new HerdrInteractiveBackend(control, new FixtureTranscriptReader(Path.Combine(state.Path, "native.jsonl")), InteractiveAgentKind.Claude, state.Path);

        // The daemon was reconfigured to Herdr: the stored sandboxed decisions no longer hold.
        using var second = new DispatchJob(f.Store, herdr, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await second.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        await second.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);

        Assert.Equal(0, control.Starts);
        foreach (var id in new[] { child.JobId, stale.JobId })
        {
            Assert.Equal(JobStatus.Failed, f.Store.GetJob(id)!.Status);
            Assert.Equal(SafetyDowngrade.Unavailable, f.Store.GetJob(id)!.ReasonCode);
        }
    }

    // PRFactory uploads the reply of a connector job as a document; a lead and the console read the others.
    [Theory]
    [InlineData("prfactory", 200_000)]
    [InlineData("local-operator", 32 * 1024)]
    public async Task Only_a_connector_job_keeps_a_long_interactive_reply_whole(string principal, int kept)
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var document = "# Research" + new string('x', 199_987) + "end";
        var job = f.Accept(principal: new BoundPrincipal(principal, "team", "lead"))
            .Execute(new SubmitJobRequest("long", "work", null, false)).Job!;
        var backend = new HerdrInteractiveBackend(new FakeControl(), new FakeReader(new InteractiveTranscript("native-1", document, Completed: true)),
            InteractiveAgentKind.Claude, state.Path);
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        Assert.Equal(document[^kept..], f.Store.GetJob(job.JobId)!.ResultText);
    }

    /// <summary>A completed job with a Claude session whose log is large, and its deferred follow-up.</summary>
    static async Task<JobView> FollowUpOnALargeLog(JobFixture f, ClaudeSessionLog log)
    {
        log.Append(ClaudeSessionLog.User("older task"), ClaudeSessionLog.Assistant("older answer"));
        log.Fill();
        var first = new ScriptedBackend(r => [new BackendEvidence.Session(r.Correlation, ClaudeSessionLog.Session), new BackendEvidence.Result(r.Correlation, "ok")]);
        var parent = f.Submit("large-parent");
        using var dispatcher = new DispatchJob(f.Store, first, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        return new FollowUpJob(f.Store, JobFixture.Operator, f.Accept()).Execute(new FollowUpRequest(parent.JobId, "go on", "large-child")).Job!;
    }

    [Fact]
    public async Task Follow_up_in_a_large_claude_log_goes_from_running_to_completed()
    {
        using var f = new JobFixture();
        using var log = new ClaudeSessionLog();
        var child = await FollowUpOnALargeLog(f, log);
        var control = new FakeControl { Status = InteractiveAgentStatus.Working };
        var backend = new HerdrInteractiveBackend(control, log.Reader, InteractiveAgentKind.Claude, Path.GetTempPath());
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        var run = dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);
        await Bounded.Until(() => control.Prompted, "prompt submitted");
        log.Append(ClaudeSessionLog.User(control.Prompt));
        await Bounded.Until(() => f.Store.GetRuns(child.JobId)[0].Acked || run.IsCompleted, "delivery acknowledged");
        Assert.Equal(JobStatus.Running, f.Store.GetJob(child.JobId)!.Status);
        log.Append(ClaudeSessionLog.Assistant("new answer"), """{"type":"system","subtype":"turn_duration","sessionId":"claude-native"}""");
        await run.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);

        Assert.Equal((JobStatus.Completed, "new answer"), (f.Store.GetJob(child.JobId)!.Status, f.Store.GetJob(child.JobId)!.ResultText));
        Assert.DoesNotContain(f.Store.GetEvents(child.JobId), e => e.Kind == JobStatus.NeedsReconciliation);
        Assert.Equal(1, control.Prompts);
    }

    [Theory]
    [InlineData("server_error", "Provider overloaded", "agent_api_error")]
    [InlineData("authentication_failed", "Not logged in", "agent_login_required")]
    [InlineData("rate_limit", "You've hit your session limit", "agent_rate_limited")]
    public async Task Turn_error_in_a_large_log_gives_the_same_status_and_code_as_in_a_small_log(string error, string message, string code)
    {
        var small = await Outcome(large: false);
        var large = await Outcome(large: true);

        Assert.Equal(code, small.Code);
        Assert.Equal(small, large);

        async Task<(string Status, string? Code, string? Details)> Outcome(bool large)
        {
            using var f = new JobFixture();
            using var log = new ClaudeSessionLog();
            log.Append(ClaudeSessionLog.User("older task"), ClaudeSessionLog.Assistant("older answer"));
            if (large) { log.Fill(); }
            var job = f.Submit("turn-error");
            var control = new FakeControl { Status = InteractiveAgentStatus.Working };
            var backend = new HerdrInteractiveBackend(control, log.Reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
                startupTimeout: TimeSpan.FromSeconds(3));
            using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var run = dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, stop.Token);
            await Bounded.Until(() => control.Prompted, "prompt submitted");
            log.Append(ClaudeSessionLog.User(control.Prompt),
                $$$"""{"type":"assistant","isSidechain":false,"sessionId":"claude-native","timestamp":"2026-09-27T18:04:31Z","isApiErrorMessage":true,"error":"{{{error}}}","message":{"role":"assistant","content":[{"type":"text","text":{{{ClaudeSessionLog.Text(message)}}}}]}}""",
                """{"type":"system","subtype":"turn_duration","sessionId":"claude-native"}""");
            await Bounded.Until(() => f.Store.GetJob(job.JobId)!.ReasonCode is not null, "reason code");
            var record = f.Store.GetJob(job.JobId)!;
            await stop.CancelAsync();
            try { await run; }
            catch (OperationCanceledException) { }
            return (record.Status, record.ReasonCode, record.ResultText);
        }
    }

    [Fact]
    public async Task Missing_task_in_a_large_log_reports_the_log_size_and_is_not_sent_again()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var comma = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        System.Globalization.CultureInfo.CurrentCulture = comma;
        try
        {
            using var f = new JobFixture();
            using var log = new ClaudeSessionLog();
            var child = await FollowUpOnALargeLog(f, log);
            var control = new FakeControl { Status = InteractiveAgentStatus.Working };
            var backend = new HerdrInteractiveBackend(control, log.Reader, InteractiveAgentKind.Claude, Path.GetTempPath(),
                startupTimeout: TimeSpan.FromMilliseconds(500));
            using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
            await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, TestContext.Current.CancellationToken);

            var view = f.Get().Execute(child.JobId).Job!;
            var bytes = new FileInfo(log.Path).Length;
            var mib = (bytes / 1048576.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal((JobStatus.NeedsReconciliation, "interactive_delivery_not_confirmed"), (view.Status, view.ReasonCode));
            Assert.Equal($"ATF found no record of the task in the agent's session log ({bytes} bytes, {mib} MiB). ATF does not send the task again.", view.Result);
            Assert.Equal(1, control.Prompts);
            Assert.Single(f.Store.GetRuns(child.JobId));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public async Task Codex_cyber_policy_stop_fails_the_job_with_provider_policy_block()
    {
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var file = Path.Combine(state.Path, "native.jsonl");
        var backend = new HerdrInteractiveBackend(new FakeControl { Status = InteractiveAgentStatus.Working },
            new FixtureTranscriptReader(file), InteractiveAgentKind.Codex, state.Path);
        var job = f.Submit("policy");
        var claim = f.Store.BeginNextAttempt()!;
        File.WriteAllLines(file,
        [
            """{"type":"session_meta","payload":{"id":"native-1","source":"cli"}}""",
            $$$"""{"type":"event_msg","payload":{"type":"user_message","message":"atf-corr:{{{claim.Correlation}}}"}}""",
            """{"type":"event_msg","payload":{"type":"task_complete","error":{"message":"This request was blocked by the usage policy.","codex_error_info":"cyber_policy"}}}"""
        ]);
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        await dispatcher.RunAttemptAsync(claim, TestContext.Current.CancellationToken);

        var listed = Assert.Single(f.List().Execute(new ListJobsRequest()).Page!.Jobs);
        var view = f.Get().Execute(job.JobId).Job!;
        Assert.Equal((JobStatus.Failed, "provider_policy_block"), (listed.Status, listed.ReasonCode));
        Assert.Equal((JobStatus.Failed, "provider_policy_block"), (view.Status, view.ReasonCode));
        Assert.Equal("Codex: This request was blocked by the usage policy.", view.Result);
    }

    /// <summary>Opt-in live run: the operator supplies a scratch CODEX_HOME with a login in ATF_REAL_CODEX_HOME.</summary>
    [Fact]
    public async Task RealHerdr_CodexWithAnAvailableUpdateReceivesTheTask()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ATF_REAL_HERDR") == "1", "set ATF_REAL_HERDR=1 for a live interactive Codex run");
        var home = Environment.GetEnvironmentVariable("ATF_REAL_CODEX_HOME");
        Assert.SkipUnless(home is { Length: > 0 }, "set ATF_REAL_CODEX_HOME to a scratch CODEX_HOME with a login");
        var config = Path.Combine(home!, "config.toml");
        File.WriteAllText(Path.Combine(home!, "version.json"), """{"latest_version":"99.0.0","last_checked_at":"2099-01-01T00:00:00Z"}""");
        var before = File.Exists(config) ? File.ReadAllText(config) : "";
        Assert.DoesNotContain("check_for_update_on_startup", before);
        using var root = new TempStateDir();
        var seed = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value, StringComparer.Ordinal);
        seed["CODEX_HOME"] = home;
        var terminal = new HerdrTerminal(new HerdrTerminalOptions { Environment = seed, SessionPrefix = "atf-test-" });
        var trace = new TracingControl(new HerdrAgentControl(terminal));
        using var backend = new HerdrInteractiveBackend(trace, new InteractiveTranscriptReader(terminal.Env), InteractiveAgentKind.Codex, root.Path);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var run = backend.Start(new BackendRequest("real-update", Guid.NewGuid().ToString("N"), "Reply exactly ATF_OK.", "") { WorkingDirectory = root.Path });
        try
        {
            await run.DeliverAsync(deadline.Token);
            var evidence = await Collect(run, deadline.Token);
            Assert.Contains("ATF_OK", Assert.Single(evidence.OfType<BackendEvidence.Result>()).Output, StringComparison.Ordinal);
            Assert.Equal(1, trace.Prompts);
        }
        finally
        {
            run.TerminateOwnedChild();
            await run.DisposeAsync();
        }
        Assert.Equal(before, File.Exists(config) ? File.ReadAllText(config) : "");
    }

    static async Task<HerdrInteractiveBackend> RetainedClaude(FakeControl control, params string[] sessions)
    {
        var backend = new HerdrInteractiveBackend(control, new SessionReader(), InteractiveAgentKind.Claude, Path.GetTempPath());
        foreach (var session in sessions)
        {
            var first = backend.Start(new BackendRequest("job-" + session, "corr-" + session, session, "") { WorkingDirectory = Path.GetTempPath() });
            await first.DeliverAsync(CancellationToken.None);
            await using (var evidence = first.ReadEvidenceAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken))
            {
                while (await evidence.MoveNextAsync()) { }
            }
            await first.DisposeAsync();
        }
        return backend;
    }

    static BackendRequest NextTurn(string session) =>
        new("next-" + session, "corr-next-" + session, "next", "") { WorkingDirectory = Path.GetTempPath(), ResumeSessionId = session };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_during_the_wait_never_opens_a_replacement_tab(bool interrupt)
    {
        var control = new FakeControl { Refusal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var backend = await RetainedClaude(control, "native-1");
        await using var second = backend.Start(NextTurn("native-1"));
        var delivery = second.DeliverAsync(CancellationToken.None);
        var prompts = control.Prompts;

        if (interrupt) { second.InterruptTurn(); }
        else { second.TerminateOwnedChild(); }
        control.Refusal.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery);
        Assert.Equal((1, prompts), (control.Starts, control.Prompts));
    }

    [Fact]
    public async Task Replacement_closes_only_the_tab_of_its_own_session()
    {
        var control = new FakeControl { Refusal = new TaskCompletionSource() };
        control.Refusal.SetResult();
        using var backend = await RetainedClaude(control, "native-1", "native-2");
        var first = control.Started[0];

        await using (var run = backend.Start(NextTurn("native-1")))
        {
            await run.DeliverAsync(CancellationToken.None);
            Assert.False(run.DeliveryFailed);
            Assert.True(backend.HasIdleSession("native-2"));
        }
        await using (var run = backend.Start(NextTurn("native-2")))
        {
            await run.DeliverAsync(CancellationToken.None);
        }

        Assert.Equal(first.AgentName, Assert.Single(control.Closed).AgentName);
        Assert.Equal(3, control.Starts); // Two first tabs and one replacement; native-2 keeps its tab.
    }

    [Fact]
    public async Task A_prompt_that_was_not_sent_reports_a_failed_delivery()
    {
        var control = new FakeControl { FailPrompt = true };
        using var backend = new HerdrInteractiveBackend(control, new SessionReader(), InteractiveAgentKind.Claude, Path.GetTempPath());
        await using var run = backend.Start(new BackendRequest("job", "corr", "work", "") { WorkingDirectory = Path.GetTempPath() });

        await run.DeliverAsync(CancellationToken.None);

        Assert.True(run.DeliveryFailed);
    }

    /// <summary>Each launch completes in the session that its first instruction named.</summary>
    sealed class SessionReader : IInteractiveTranscriptReader
    {
        readonly ConcurrentDictionary<string, string> _sessions = new();
        public InteractiveTranscript? Read(InteractiveLaunch launch, string correlationMarker, DateTimeOffset started) =>
            new(_sessions.GetOrAdd(launch.AgentName, _ => launch.ResumeSessionId ?? correlationMarker["atf-corr:corr-".Length..]), "ok", Completed: true);
        public string? FindPiSessionDirectory(string root, string sessionId) => null;
    }

    sealed class FakeControl : IHerdrAgentControl
    {
        public List<InteractiveLaunch> Started { get; } = [];
        public List<InteractiveLaunch> Closed { get; } = [];
        /// <summary>When set, the first prompt into a retained tab waits for it and then finds the tab not ready.</summary>
        public TaskCompletionSource? Refusal { get; init; }
        bool _refused;
        public InteractiveLaunch? Launch { get; private set; }
        public int Starts { get; private set; }
        public int Interrupts { get; private set; }
        public string Prompt { get; private set; } = "";
        public int Prompts { get; private set; }
        public bool Prompted => Prompt.Length != 0;
        public bool Unavailable { get; init; }

        public Task StartAsync(InteractiveLaunch launch, CancellationToken cancellationToken)
        {
            if (Unavailable)
            {
                throw new InteractiveTerminalUnavailableException("no desktop");
            }
            Launch = launch;
            Started.Add(launch);
            Starts++;
            return Task.CompletedTask;
        }

        public bool FailPrompt { get; init; }
        // A deferred prompt waits on its token; Escape must find that token already cancelled.
        public bool HangPrompt { get; init; }
        public bool? PromptCancelledAtInterrupt { get; private set; }
        CancellationToken _promptToken;
        public TaskCompletionSource? InterruptGate { get; init; }
        public bool FailStatus { get; set; }
        public InteractiveAgentStatus Status { get; set; } = InteractiveAgentStatus.Done;
        public Queue<InteractiveAgentStatus>? Statuses { get; set; }
        public Func<InteractiveAgentStatus>? OnStatus { get; init; }
        public bool Stopped { get; private set; }
        public bool PaneGone { get; init; } = true;
        public bool PaneIsGone(InteractiveLaunch launch) => PaneGone;

        public Task PromptAsync(InteractiveLaunch launch, string prompt, CancellationToken cancellationToken)
        {
            if (Refusal is not null && launch.LiveReuse && !_refused)
            {
                _refused = true;
                return RefuseAsync();
            }
            if (FailPrompt)
            {
                throw new HerdrLaunchException("herdr agent prompt exited 1: agent_blocked");
            }
            if (HangPrompt)
            {
                _promptToken = cancellationToken;
                return Task.Delay(Timeout.Infinite, cancellationToken);
            }
            launch.StartupProgress?.Invoke("ready");
            launch.StartupProgress?.Invoke("submitted");
            Prompt = prompt;
            Prompts++;
            return Task.CompletedTask;
        }

        public Task<InteractiveAgentStatus> StatusAsync(InteractiveLaunch launch, CancellationToken cancellationToken) =>
            FailStatus ? throw new HerdrLaunchException("herdr agent get exited 1: io") : Task.FromResult(OnStatus?.Invoke() ?? (Statuses?.Count > 0 ? Statuses.Dequeue() : Status));

        async Task RefuseAsync()
        {
            await Refusal!.Task;
            throw new HerdrLaunchException("interactive agent not ready before prompt delivery")
            { Refusal = new PromptRefusal(PromptRefusalKind.NotReady, DateTimeOffset.UtcNow.AddMinutes(3)) };
        }

        public void StopOwned(InteractiveLaunch launch)
        {
            Stopped = true;
            Closed.Add(launch);
        }
        public async Task InterruptAsync(InteractiveLaunch launch, CancellationToken cancellationToken)
        {
            PromptCancelledAtInterrupt = _promptToken.IsCancellationRequested;
            Interrupts++;
            if (InterruptGate is not null) { await InterruptGate.Task; }
        }
    }

    sealed class DelayedReader(int emptyReads, InteractiveTranscript result) : IInteractiveTranscriptReader
    {
        int _reads;
        public InteractiveTranscript? Read(InteractiveLaunch launch, string correlationMarker, DateTimeOffset started) =>
            Interlocked.Increment(ref _reads) <= emptyReads ? null : result;
        public string? FindPiSessionDirectory(string root, string sessionId) => null;
    }

    sealed class FakeReader(InteractiveTranscript? output) : IInteractiveTranscriptReader
    {
        public InteractiveTranscript? Read(InteractiveLaunch launch, string correlationMarker, DateTimeOffset started) => output;
        public string? FindPiSessionDirectory(string root, string sessionId) => "/tmp/pi-one";
    }

    sealed class MutableReader(InteractiveTranscript? output) : IInteractiveTranscriptReader
    {
        public InteractiveTranscript? Output { get; set; } = output;
        public InteractiveTranscript? Read(InteractiveLaunch launch, string correlationMarker, DateTimeOffset started) => Output;
        public string? FindPiSessionDirectory(string root, string sessionId) => null;
    }

    sealed class BoundMutableReader(InteractiveTranscript? output) : IInteractiveTranscriptReader
    {
        public InteractiveTranscript? Output { get; set; } = output;
        public InteractiveTranscript? Read(InteractiveLaunch launch, string correlationMarker, DateTimeOffset started)
        {
            if (Output?.SessionId is { } id) { launch.NativeTranscript = new NativeTranscriptBinding(id, "/tmp/test-transcript"); }
            return Output;
        }
        public string? FindPiSessionDirectory(string root, string sessionId) => null;
    }

    sealed class SequenceReader(params InteractiveTranscript?[] snapshots) : IInteractiveTranscriptReader
    {
        readonly Queue<InteractiveTranscript?> _snapshots = new(snapshots);
        public InteractiveTranscript? Read(InteractiveLaunch launch, string correlationMarker, DateTimeOffset started) =>
            _snapshots.Count > 0 ? _snapshots.Dequeue() : snapshots[^1];
        public string? FindPiSessionDirectory(string root, string sessionId) => null;
    }

    sealed class TracingControl(IHerdrAgentControl inner) : IHerdrAgentControl
    {
        readonly List<string> _events = [];
        int _polls;
        public string Events => string.Join(",", _events);
        public int Prompts { get; private set; }

        public async Task StartAsync(InteractiveLaunch launch, CancellationToken cancellationToken)
        {
            _events.Add("start");
            await inner.StartAsync(launch, cancellationToken);
            _events.Add("started");
        }

        public async Task PromptAsync(InteractiveLaunch launch, string prompt, CancellationToken cancellationToken)
        {
            _events.Add("prompt");
            Prompts++;
            await inner.PromptAsync(launch, prompt, cancellationToken);
            _events.Add("prompted");
        }

        public async Task<InteractiveAgentStatus> StatusAsync(InteractiveLaunch launch, CancellationToken cancellationToken)
        {
            var status = await inner.StatusAsync(launch, cancellationToken);
            if (++_polls % 20 == 1)
            {
                _events.Add(status.ToString());
            }
            return status;
        }

        public void StopOwned(InteractiveLaunch launch) => inner.StopOwned(launch);
        public Task InterruptAsync(InteractiveLaunch launch, CancellationToken cancellationToken) => inner.InterruptAsync(launch, cancellationToken);
    }
}
