using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>A ticket-page message that interrupts a running turn, through the real connector, stores and queue.</summary>
public sealed class MessageInterruptTests
{
    static CancellationToken Cancel => TestContext.Current.CancellationToken;

    internal sealed class TestClock : TimeProvider
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan span) => now += span;
    }

    internal sealed class Rig : IDisposable
    {
        public Rig(string[]? members = null, bool readOnly = true, bool capability = true, string[]? external = null,
            PRFactoryAgentType agent = PRFactoryAgentType.Codex)
        {
            var item = new PRFactoryWorkItem
            {
                Id = Guid.NewGuid(),
                Type = "Implementation",
                TicketKey = "PRF-28",
                RepositoryId = Guid.NewGuid(),
                LeaseToken = Guid.NewGuid(),
                ReadOnly = readOnly,
                AgentType = agent,
                Prompt = "Do the work",
            };
            if (members is not null)
            {
                item.TeamPlan = new PRFactoryTeamPlan
                {
                    MaxConcurrentChildren = members.Length,
                    Members = [.. members.Select((name, i) => new PRFactoryTeamMember { Name = name, Role = "Reviewer", Order = i + 1 })],
                };
            }
            H = new ChainHarness(item) { ExternalMembers = external };
            H.Server.MessageInterruptSupported = capability;
        }

        public ChainHarness H { get; }
        public TestClock Clock { get; } = new();
        public Guid Id => H.Server.Item.Id;
        public JobStore Store => H.Store;
        public Func<FollowUpRequest, JobResult>? FollowUp { get; set; }
        public Func<string, JobResult>? Interrupt { get; set; }

        public Func<JobRecord, string?>? Block { get; set; }

        public PRFactoryWorkItems Adapter() => H.Adapter(clock: Clock, followUp: FollowUp, interruptJob: Interrupt, interruptBlock: Block);

        /// <summary>What the dispatcher records around the write of a message turn's prompt.</summary>
        public void WritePrompt(RunRef run)
        {
            Store.RecordPrompt(run, sent: false);
            Store.RecordPrompt(run, sent: true);
        }

        public async Task Tick(int times = 1)
        {
            for (var i = 0; i < times; i++) { await Adapter().TickAsync(ChainHarness.Machine, Cancel); }
        }

        /// <summary>Claims the next queued turn; a follow-up keeps its parent's session.</summary>
        public (JobRecord Job, RunRef Run) Start()
        {
            var claim = Store.BeginNextAttempt();
            Assert.NotNull(claim);
            var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
            var parent = claim.Job.ParentJobId is { } id ? Store.GetJob(id) : null;
            Store.RecordSession(run, parent?.SessionId ?? "session-" + claim.Job.JobId);
            return (Store.GetJob(claim.Job.JobId)!, run);
        }

        /// <summary>Accepts the item and leaves the lead's first turn running.</summary>
        public async Task<(JobRecord Job, RunRef Run)> Working()
        {
            await Tick();
            return Start();
        }

        public void Confirm(RunRef run) => Store.RecordBackendEvidence(run, null, acked: true);
        public void Complete(RunRef run, string text = "done") => Assert.True(Store.Complete(run, text));

        public Guid Send(string text = "Use option B", bool? interrupt = true, string member = "lead", string? questionId = null)
        {
            var id = Guid.NewGuid();
            var command = new JsonObject { ["commandId"] = id, ["kind"] = "SendMessage", ["targetAgentName"] = member, ["text"] = text };
            if (interrupt is { } value) { command["interrupt"] = value; }
            if (questionId is not null) { command["questionId"] = questionId; }
            H.Server.RawCommands.Add(command.ToJsonString());
            return id;
        }

        public Guid Kill(string member = "lead")
        {
            var id = Guid.NewGuid();
            H.Server.RawCommands.Add($$"""{"commandId":"{{id}}","kind":"KillAgent","targetAgentName":"{{member}}"}""");
            return id;
        }

        public PRFactoryMessage? Row(Guid command) => H.Teams.Message(ChainServer.Url, Id, command);
        public JobRecord Turn(Guid command) => Store.GetJob(Row(command)!.MessageJob!)!;
        public JobRecord Job(string id) => Store.GetJob(id)!;

        public JsonElement? Ack(Guid command) =>
            H.Server.Acks.Cast<JsonElement?>().LastOrDefault(a => a!.Value.GetProperty("commandId").GetGuid() == command);

        public List<JsonElement> MessageBatches(Guid command) => [.. H.Server.Batches.Where(b =>
            b.GetProperty("batchId").GetString()!.StartsWith($"message:{command:D}:", StringComparison.Ordinal))];

        public List<(string State, string? Reason)> Events(Guid command) => [.. MessageBatches(command).Select(b =>
        {
            var e = Assert.Single(b.GetProperty("events").EnumerateArray().ToList());
            return (e.GetProperty("deliveryState").GetString()!,
                e.TryGetProperty("deliveryReason", out var reason) ? reason.GetString() : null);
        })];

        public string? State(Guid command) => Row(command)?.State;
        public string? Reason(Guid command) => Row(command)?.Reason;

        public List<JobRecord> TurnsOf(string member) =>
            [.. H.Teams.ManagedMembers(ChainServer.Url, Id).Where(m => m.Member == member).Select(m => Job(m.JobId))];

        public void Dispose() => H.Dispose();
    }

    static string? Text(JsonElement? node, string name) =>
        node!.Value.TryGetProperty(name, out var value) ? value.GetString() : null;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupt_stops_the_turn_and_resumes_the_same_session(bool confirmed)
    {
        using var rig = new Rig();
        var p = await rig.Working();
        if (confirmed) { rig.Confirm(p.Run); }
        var m = rig.Send();

        await rig.Tick();

        Assert.Equal((JobStatus.Cancelled, "interrupted"), (rig.Job(p.Job.JobId).Status, rig.Job(p.Job.JobId).ReasonCode));
        Assert.Equal(p.Job.JobId, rig.Row(m)!.InterruptedJob);
        Assert.Single(rig.TurnsOf("lead"), j => j.IdempotencyKey.EndsWith("prf-command:" + m.ToString("N"), StringComparison.Ordinal));
        var next = rig.Start();
        Assert.Equal(rig.Turn(m).JobId, next.Job.JobId);
        Assert.Equal(p.Job.JobId, next.Job.ParentJobId);
        Assert.Equal(p.Job.SessionId, next.Job.SessionId);
    }

    [Fact]
    public async Task Message_without_interrupt_waits_and_is_reported_waiting()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var m = rig.Send(interrupt: false);

        await rig.Tick();

        Assert.Equal(JobStatus.Running, rig.Job(p.Job.JobId).Status);
        Assert.Null(rig.Row(m)!.InterruptedJob);
        Assert.True(rig.Ack(m)!.Value.GetProperty("accepted").GetBoolean());
        Assert.Equal("waiting", Text(rig.Ack(m), "deliveryState"));
        Assert.Null(Text(rig.Ack(m), "deliveryReason"));
        Assert.Null(rig.Store.BeginNextAttempt());
        // Held in ATF's queue, so that Codex's own queue does not take it before an interrupting message.
        Assert.Contains(";hold_native=1", rig.Turn(m).Options, StringComparison.Ordinal);
        rig.Complete(p.Run);
        Assert.Equal(rig.Turn(m).JobId, rig.Start().Job.JobId);
    }

    [Fact]
    public async Task Interrupted_turn_neither_fails_nor_completes_the_phase()
    {
        using var rig = new Rig();
        await rig.Working();
        var m = rig.Send();

        await rig.Tick(2);
        var next = rig.Start();
        await rig.Tick(2);
        Assert.Empty(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Failures);

        rig.Complete(next.Run);
        await rig.Tick(3);
        Assert.Single(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Failures);
        Assert.Equal("started", rig.State(m));
    }

    [Fact]
    public async Task Interrupted_finalize_turn_keeps_its_number_and_no_second_one_starts()
    {
        using var rig = new Rig(["worker-1"], readOnly: false);
        await rig.Tick();
        rig.H.RunQueued(job =>
        {
            if (rig.TurnsOf("lead").Any(t => t.JobId == job.JobId)) { ChainHarness.Commit(job.Cwd!, "work.txt", "work"); }
        });
        await rig.Tick(2);
        var finalize = rig.Start();
        Assert.Equal(finalize.Job.JobId, rig.H.Teams.MemberJob(ChainServer.Url, rig.Id, "lead", 1000));
        var m = rig.Send();

        await rig.Tick();

        Assert.Equal((JobStatus.Cancelled, "interrupted"), (rig.Job(finalize.Job.JobId).Status, rig.Job(finalize.Job.JobId).ReasonCode));
        Assert.Equal(rig.Row(m)!.MessageJob, rig.H.Teams.MemberJob(ChainServer.Url, rig.Id, "lead", 1001));
        var next = rig.Start();
        await rig.Tick();
        Assert.Empty(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Failures);
        rig.Complete(next.Run);
        await rig.Tick(3);
        Assert.Null(rig.Store.BeginNextAttempt());
        Assert.Single(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Failures);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Idle_agent_starts_at_once_with_or_without_interrupt(bool interrupt)
    {
        using var rig = new Rig(["worker-1"]);
        await rig.Tick();
        var lead = rig.Start();
        rig.Start(); // The worker keeps the phase open.
        rig.Complete(lead.Run);
        var m = rig.Send(interrupt: interrupt);

        await rig.Tick();

        Assert.Equal("starting", Text(rig.Ack(m), "deliveryState"));
        var next = rig.Start();
        Assert.Equal(rig.Turn(m).JobId, next.Job.JobId);
        rig.Confirm(next.Run);
        await rig.Tick(2);
        Assert.Equal([("started", null)], rig.Events(m));
        Assert.Equal(JobStatus.Completed, rig.Job(lead.Job.JobId).Status);
    }

    [Fact]
    public async Task Phase_result_comes_from_the_turn_after_the_correction()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        rig.Store.RecordBackendEvidence(p.Run, null, acked: true);
        rig.Send("Do it the other way");

        await rig.Tick();
        Assert.False(rig.Store.Complete(p.Run, "wrong solution"));
        var next = rig.Start();
        rig.Complete(next.Run, "corrected result");
        await rig.Tick(3);

        var completion = Assert.Single(rig.H.Server.Completions).GetRawText();
        Assert.Contains("corrected result", completion, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong solution", completion, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Interrupting_message_starts_promptly_and_is_reported_started_on_confirmation()
    {
        using var rig = new Rig();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new HangThenHoldBackend(release.Task);
        using var dispatcher = new DispatchJob(rig.Store, new BackendCatalog().Register(BackendCatalog.Codex, () => backend),
            new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), rig.H.Logs.Add);
        var stop = new StopJob(rig.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), dispatcher.CancelRunning,
            interruptRunning: dispatcher.InterruptRunning, signal: dispatcher.Signal, interruptOnlyRunning: true);
        rig.Interrupt = id => stop.Execute(id, true);
        await rig.Tick();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var loop = dispatcher.RunAsync(lifetime.Token);
        var lead = rig.TurnsOf("lead")[0].JobId;
        await Bounded.Until(() => rig.Job(lead).SessionId is not null, "the first turn to run");
        var m = rig.Send();

        await rig.Tick();
        dispatcher.Signal();
        await Bounded.Until(() => backend.Instructions.Count == 2, "the message to reach the backend");
        await rig.Tick();
        Assert.Equal("starting", rig.State(m));
        Assert.DoesNotContain(rig.Events(m), e => e.State == "started");

        release.SetResult();
        await Bounded.Until(() => rig.Turn(m).Status == JobStatus.Completed, "the message turn to end");
        await rig.Tick(2);
        Assert.Single(rig.Events(m), e => e.State == "started");

        await lifetime.CancelAsync();
        try { await loop; }
        catch (OperationCanceledException) { }
    }

    /// <summary>The first turn hangs; the second holds its acknowledgement until released.</summary>
    sealed class HangThenHoldBackend(Task release) : IJobBackend
    {
        public List<string> Instructions { get; } = [];

        public IBackendRun Start(BackendRequest request)
        {
            Instructions.Add(request.Instruction);
            return new Run(request, Instructions.Count == 1 ? null : release);
        }

        sealed class Run(BackendRequest request, Task? release) : IBackendRun
        {
            public int? ProcessId => null;
            public Task DeliverAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public async IAsyncEnumerable<BackendEvidence> ReadEvidenceAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                yield return new BackendEvidence.Session(request.Correlation, request.ResumeSessionId ?? "session-real");
                if (release is null) { await Task.Delay(Timeout.Infinite, cancellationToken); }
                await release!.WaitAsync(cancellationToken);
                yield return new BackendEvidence.Ack(request.Correlation);
                yield return new BackendEvidence.Result(request.Correlation, "corrected");
            }

            public void TerminateOwnedChild() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Interrupting_message_carries_the_continue_instruction_after_the_text()
    {
        using var rig = new Rig();
        await rig.Working();
        var m = rig.Send("Use option B");
        var ordinary = rig.Send("And add a note", interrupt: false);

        await rig.Tick();

        Assert.Equal("Use option B\n\n" + PRFactoryWorkItems.ContinueInstruction, rig.Turn(m).Instruction);
        Assert.Contains("End with the final message that the original task asks for", rig.Turn(m).Instruction, StringComparison.Ordinal);
        Assert.Equal("And add a note", rig.Turn(ordinary).Instruction);
        Assert.Equal(3, rig.TurnsOf("lead").Count);
    }

    [Fact]
    public async Task Continue_instruction_yields_to_a_message_that_changes_or_stops_the_task()
    {
        using var rig = new Rig();
        await rig.Working();
        var m = rig.Send("Stop this task and only write a summary");
        await rig.Tick();

        Assert.Contains("unless the message changes or stops that task", rig.Turn(m).Instruction, StringComparison.Ordinal);
        rig.Complete(rig.Start().Run, "summary");
        await rig.Tick(3);
        Assert.Null(rig.Store.BeginNextAttempt());
        Assert.Single(rig.H.Server.Completions);
    }

    [Fact]
    public async Task Uncommitted_changes_survive_the_interrupt()
    {
        using var rig = new Rig(readOnly: false);
        var p = await rig.Working();
        var cwd = p.Job.Cwd!;
        File.WriteAllText(Path.Combine(cwd, "base.txt"), "changed");
        File.WriteAllText(Path.Combine(cwd, "new.txt"), "new");
        var status = ChainHarness.Git(cwd, "status", "--porcelain");
        rig.Send();

        await rig.Tick();
        var next = rig.Start();

        Assert.Equal(cwd, next.Job.Cwd);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(cwd, "base.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(cwd, "new.txt")));
        Assert.Equal(status, ChainHarness.Git(cwd, "status", "--porcelain"));
    }

    [Theory]
    [InlineData("interrupted", true, "Interrupted")]
    [InlineData("interrupted", false, "Killed")]
    [InlineData("killed", true, "Killed")]
    public async Task Interrupted_turn_is_streamed_as_interrupted_not_killed(string end, bool capability, string expected)
    {
        using var rig = new Rig();
        var p = await rig.Working();
        if (end == "killed") { rig.Kill(); }
        else { rig.Send(); }
        rig.H.Server.MessageInterruptSupported = capability;

        await rig.Tick(3);

        var states = rig.H.Server.Batches.Where(b => b.GetProperty("batchId").GetString()!.StartsWith($"managed:{p.Job.JobId}:", StringComparison.Ordinal))
            .Select(b => b.GetProperty("events")[0].GetProperty("state").GetString()).ToList();
        Assert.Equal(expected, states[^1]);
        Assert.DoesNotContain("Failed", states);
    }

    [Fact]
    public async Task Interrupting_message_runs_before_two_waiting_messages_in_order()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var a = rig.Send("A", interrupt: false);
        var b = rig.Send("B", interrupt: false);
        await rig.Tick();
        var m = rig.Send("M");

        await rig.Tick();
        var order = new List<string>();
        while (rig.Store.BeginNextAttempt() is { } claim)
        {
            var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
            rig.Store.RecordSession(run, p.Job.SessionId!);
            order.Add(claim.Job.JobId);
            rig.Complete(run, "result of " + claim.Job.Instruction.Split('\n')[0]);
        }
        await rig.Tick(3);

        string[] expected = [rig.Turn(m).JobId, rig.Turn(a).JobId, rig.Turn(b).JobId];
        Assert.Equal(expected, order);
        Assert.Equal(expected, rig.TurnsOf("lead").Skip(1).Select(j => j.JobId));
        var results = rig.H.Server.Lines.Where(l => l.RecordKind == "job-result").OrderBy(l => l.Seq).Select(l => l.Text).ToList();
        Assert.Equal(["result of M", "result of A", "result of B"], results);
        Assert.Equal(rig.H.Server.Lines.Count, rig.H.Server.Lines.Select(l => l.Seq).Distinct().Count());
    }

    [Fact]
    public async Task Interrupt_with_a_queue_stops_the_running_turn_and_loses_nothing()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var a = rig.Send("A", interrupt: false);
        var b = rig.Send("B", interrupt: false);
        await rig.Tick();
        var m = rig.Send("M");

        await rig.Tick();

        Assert.Equal((JobStatus.Cancelled, "interrupted"), (rig.Job(p.Job.JobId).Status, rig.Job(p.Job.JobId).ReasonCode));
        Guid[] commands = [m, a, b];
        Assert.All(commands, id => Assert.Equal(JobStatus.Queued, rig.Turn(id).Status));
        foreach (var _ in commands) { rig.Complete(rig.Start().Run); }
        Assert.All(commands, id => Assert.Equal((JobStatus.Completed, 1), (rig.Turn(id).Status, rig.Store.GetRuns(rig.Turn(id).JobId).Count)));
    }

    [Fact]
    public async Task Second_interrupt_stops_the_first_messages_turn_in_the_same_session()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var m1 = rig.Send("one");
        await rig.Tick();
        var first = rig.Start();
        rig.Confirm(first.Run);
        await rig.Tick();
        var m2 = rig.Send("two");

        await rig.Tick();

        Assert.Equal((JobStatus.Cancelled, "interrupted"), (rig.Turn(m1).Status, rig.Turn(m1).ReasonCode));
        Assert.Equal("started", rig.State(m1));
        var second = rig.Start();
        Assert.Equal(rig.Turn(m2).JobId, second.Job.JobId);
        Assert.Equal(p.Job.SessionId, first.Job.SessionId);
        Assert.Equal(p.Job.SessionId, second.Job.SessionId);
    }

    [Theory]
    [InlineData("cursor")]
    [InlineData("native")]
    public async Task Uninterruptible_turn_continues_and_the_reason_is_reported(string kind)
    {
        using var rig = new Rig(agent: kind == "cursor" ? PRFactoryAgentType.CursorCli : PRFactoryAgentType.Codex);
        string running;
        if (kind == "cursor")
        {
            var accept = new AcceptJob(rig.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), new SpikeLimits(), true,
                new AdmissionGate(), [BackendCatalog.Cursor]);
            await rig.H.Adapter(submit: accept.Execute, clock: rig.Clock).TickAsync(ChainHarness.Machine, Cancel);
            running = rig.Start().Job.JobId;
        }
        else
        {
            // A follow-up turn that lives in Codex's own queue, on a backend that is not Herdr.
            var first = await rig.Working();
            rig.Complete(first.Run);
            var follow = rig.H.FollowUp.Execute(new FollowUpRequest(first.Job.JobId, "next", "native-turn"));
            running = follow.Job!.JobId;
            rig.H.Teams.RecordMember(ChainServer.Url, rig.Id, "lead", 1, running);
            Assert.NotNull(rig.Store.BeginNativeCodexAttempt(_ => true, Path.GetTempPath()));
        }
        var m = rig.Send();

        await rig.Tick(2);

        Assert.Equal(("waiting", "interrupt_unsupported"), (rig.State(m), rig.Reason(m)));
        Assert.Equal("interrupt_unsupported", Text(rig.Ack(m), "deliveryReason"));
        Assert.Equal(JobStatus.Running, rig.Job(running).Status);
        Assert.Null(rig.Row(m)!.InterruptedJob);
        Assert.Null(rig.Store.PendingNativeInterrupt(running));
        Assert.False(rig.H.Teams.IsSessionFencedJob(running));
    }

    [Fact]
    public async Task External_member_gets_the_message_in_its_inbox_with_the_reason()
    {
        using var rig = new Rig(["visitor"], external: ["visitor"]);
        await rig.Tick(2);
        var external = rig.H.Teams.External(ChainServer.Url, rig.Id, "visitor")!;
        Assert.NotNull(rig.H.External.Join(external.TeamId, external.TicketToken).Member);
        var m = rig.Send(member: "visitor");

        await rig.Tick(2);

        Assert.Equal(("waiting", "interrupt_unsupported"), (rig.State(m), rig.Reason(m)));
        Assert.Equal("interrupt_unsupported", Text(rig.Ack(m), "deliveryReason"));
        Assert.False(rig.H.Teams.HasUndeliveredMessage(ChainServer.Url, rig.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Registration_and_every_poll_advertise_message_interrupt(bool listed)
    {
        using var rig = new Rig(capability: listed);
        JsonElement registration = default;
        rig.H.Server.Intercept = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/register", StringComparison.Ordinal)) { return null; }
            registration = JsonElement.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"machineId\":\"" + ChainHarness.Machine + "\",\"heartbeatIntervalSeconds\":1}",
                    System.Text.Encoding.UTF8, "application/json"),
            };
        };

        await rig.H.Server.Client().RegisterMachineAsync(Cancel);
        await rig.Tick(2);

        Assert.Single(registration.GetProperty("capabilities").EnumerateArray(), c => c.GetString() == "message-interrupt-v1");
        Assert.NotEmpty(rig.H.Server.PollQueries);
        Assert.All(rig.H.Server.PollQueries, query =>
        {
            Assert.Single(query.Split('&'), p => p == "capabilities=message-interrupt-v1");
            Assert.Contains("capabilities=base-branch-v1", query, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unconfirmed_interrupt_is_reported_and_the_message_is_not_resent(bool quarantined)
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var calls = 0;
        rig.Interrupt = id =>
        {
            calls++;
            if (quarantined) { rig.Store.QuarantineUncertainAttempts(); }
            else { rig.Store.Cancel(id, "prfactory", "connector", interrupt: true); }
            return JobResult.Fail(JobErrors.OwnershipNotProven);
        };
        var m = rig.Send();

        await rig.Tick();
        rig.Clock.Advance(TimeSpan.FromSeconds(11));
        await rig.Tick(3);

        Assert.Equal(("starting", "interrupt_unconfirmed"), (rig.State(m), rig.Reason(m)));
        // The server has it from the acknowledgement, or from a later event.
        Assert.Equal("interrupt_unconfirmed", rig.Events(m).Count > 0 ? rig.Events(m)[^1].Reason : Text(rig.Ack(m), "deliveryReason"));
        Assert.Equal(1, calls);
        Assert.Equal(JobStatus.Queued, rig.Turn(m).Status);
        Assert.Equal(2, rig.TurnsOf("lead").Count);
        Assert.Null(rig.Store.BeginNextAttempt());
        Assert.NotEqual(JobStatus.Running, rig.Job(p.Job.JobId).Status);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("slot")]
    public async Task Late_start_reports_the_account_limit_or_missing_capacity(string block)
    {
        using var rig = new Rig();
        await rig.Working();
        if (block == "account") { rig.H.Accounts = new AccountAdmission(new AccountWindowStore(rig.H.Database)); }
        var m = rig.Send();
        await rig.Tick();
        if (block == "account")
        {
            Assert.True(rig.H.Accounts!.BlockIfLimited("codex", PRFactoryWorkItems.DefaultAccount, "agent_rate_limited",
                "usage limit", rig.Clock.GetUtcNow()));
        }

        rig.Clock.Advance(TimeSpan.FromSeconds(9));
        await rig.Tick();
        Assert.Equal(("starting", null), (rig.State(m), rig.Reason(m)));
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.Tick();

        Assert.Equal(("starting", block == "account" ? "account_limit" : "no_capacity"), (rig.State(m), rig.Reason(m)));
    }

    [Fact]
    public async Task Full_queue_reports_no_capacity_while_the_turn_runs_and_does_not_interrupt()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var full = true;
        rig.FollowUp = request => full ? JobResult.Fail(JobErrors.QueueFull) : rig.H.FollowUp.Execute(request);
        var m = rig.Send();

        await rig.Tick();
        rig.Clock.Advance(TimeSpan.FromSeconds(9));
        await rig.Tick();
        Assert.Equal(("waiting", null), (rig.State(m), rig.Reason(m)));
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.Tick();

        Assert.Equal(("waiting", "no_capacity"), (rig.State(m), rig.Reason(m)));
        Assert.Null(rig.Ack(m));
        Assert.Null(rig.Row(m)!.MessageJob);
        Assert.Equal(JobStatus.Running, rig.Job(p.Job.JobId).Status);
        full = false;
        await rig.Tick();
        Assert.NotNull(rig.Ack(m));
        Assert.Equal(2, rig.TurnsOf("lead").Count);
    }

    [Theory]
    [InlineData("antigravity", "follow_up_unsupported")]
    [InlineData("killed", "member_closed")]
    [InlineData("unknown", "member_not_found")]
    public async Task Undeliverable_message_is_rejected_without_stopping_a_turn(string variant, string reason)
    {
        using var rig = new Rig(["worker-1"], agent: variant == "antigravity" ? PRFactoryAgentType.Antigravity : PRFactoryAgentType.Codex);
        if (variant == "antigravity")
        {
            var accept = new AcceptJob(rig.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), new SpikeLimits(), true,
                new AdmissionGate(), [BackendCatalog.Antigravity], _ => ["gemini-4-hydrogen-high"]);
            await rig.H.Adapter(submit: request => accept.Execute(request with { Model = "hydrogen", Effort = "high" }), clock: rig.Clock)
                .TickAsync(ChainHarness.Machine, Cancel);
        }
        else { await rig.Tick(); }
        var lead = rig.Start();
        var worker = rig.Start();
        if (variant == "killed")
        {
            rig.Kill("worker-1");
            await rig.Tick();
        }
        var target = variant switch { "antigravity" => "lead", "killed" => "worker-1", _ => "nobody" };
        var m = rig.Send(member: target);

        await rig.Tick();

        Assert.False(rig.Ack(m)!.Value.GetProperty("accepted").GetBoolean());
        Assert.Equal(reason, Text(rig.Ack(m), "reason"));
        Assert.Null(Text(rig.Ack(m), "deliveryState"));
        Assert.Equal(("notDelivered", reason), (rig.State(m), rig.Reason(m)));
        Assert.Null(rig.Row(m)!.MessageJob);
        Assert.Null(rig.Row(m)!.InterruptedJob);
        Assert.Equal(JobStatus.Running, rig.Job(lead.Job.JobId).Status);
        if (variant != "killed") { Assert.Equal(JobStatus.Running, rig.Job(worker.Job.JobId).Status); }
    }

    [Fact]
    public async Task Turn_that_ends_by_itself_keeps_its_result_and_the_message_follows()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        rig.Interrupt = id =>
        {
            rig.Complete(p.Run, "own result");
            return rig.H.Stop.Execute(id, true);
        };
        var m = rig.Send();

        await rig.Tick(2);

        Assert.Equal((JobStatus.Completed, "own result"), (rig.Job(p.Job.JobId).Status, rig.Job(p.Job.JobId).ResultText));
        Assert.DoesNotContain("Interrupted", rig.H.Server.Batches.SelectMany(b => b.GetProperty("events").EnumerateArray())
            .Select(e => e.GetProperty("state").GetString()));
        var next = rig.Start();
        Assert.Equal(rig.Turn(m).JobId, next.Job.JobId);
        await rig.Tick();
        Assert.Empty(rig.H.Server.Completions);
        rig.Complete(next.Run);
        await rig.Tick(3);
        Assert.Single(rig.H.Server.Completions);
    }

    [Theory]
    [InlineData("before-interrupt")]
    [InlineData("after-cancel")]
    public async Task Restart_before_the_new_turn_neither_loses_nor_repeats_the_message(string point)
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var lose = true;
        rig.H.Server.Intercept = request => lose && request.RequestUri!.AbsolutePath.EndsWith("/ack", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        if (point == "before-interrupt") { rig.Interrupt = _ => throw new IOException("the daemon stopped here"); }
        var m = rig.Send();
        await rig.Tick();
        rig.Interrupt = null;
        lose = false;

        // The same database and the same command offered again, as after a restart.
        await rig.Tick(2);

        Assert.Equal(JobStatus.Cancelled, rig.Job(p.Job.JobId).Status);
        Assert.Equal(2, rig.TurnsOf("lead").Count);
        var next = rig.Start();
        Assert.Equal(rig.Turn(m).JobId, next.Job.JobId);
        rig.Complete(next.Run);
        await rig.Tick(3);
        Assert.Null(rig.Store.BeginNextAttempt());
        Assert.Equal("started", rig.State(m));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kill_wins_over_a_pending_interrupting_message(bool sameTick)
    {
        using var rig = new Rig(["worker-1"]);
        await rig.Tick();
        rig.Start();
        rig.Start();
        var m = rig.Send();
        if (!sameTick) { await rig.Tick(); }
        rig.Kill();

        await rig.Tick();

        Assert.DoesNotContain(rig.TurnsOf("lead"), j => j.Status is JobStatus.Queued or JobStatus.Running);
        Assert.Null(rig.Store.BeginNextAttempt());
        Assert.Equal("notDelivered", rig.State(m));
        Assert.NotNull(rig.Reason(m));
        if (sameTick)
        {
            Assert.Equal("member_closed", rig.Reason(m));
            Assert.Null(rig.Row(m)!.MessageJob);
        }
        else { Assert.Equal("notDelivered", rig.Events(m)[^1].State); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Answer_to_a_question_ignores_interrupt_and_keeps_its_flow(bool? interrupt)
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var question = Ask(rig, p.Job);
        rig.Complete(p.Run);
        rig.Send("yes", interrupt: interrupt, questionId: question);

        await rig.Tick(2);

        Assert.Empty(rig.H.Teams.AllMessages(ChainServer.Url, rig.Id));
        var answer = rig.Start();
        Assert.Equal(answer.Job.JobId, rig.H.HumanWaits.Get(question)!.ResumedJobId);
        Assert.All(rig.H.Server.Acks, ack => Assert.False(ack.TryGetProperty("deliveryState", out _)));
        Assert.Equal(JobStatus.Completed, rig.Job(p.Job.JobId).Status);
    }

    [Fact]
    public async Task Question_is_clean_in_the_stream_and_unchanged_in_the_store()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var question = Ask(rig, p.Job, "Use Bearer questionsecret1 here?");
        rig.Complete(p.Run);

        await rig.Tick(2);

        var line = rig.H.Server.Lines.First(l => l.RecordKind == "human-wait");
        using var notice = JsonDocument.Parse(line.Text);
        Assert.Equal("Use Bearer [redacted] here?", notice.RootElement.GetProperty("question").GetString());
        Assert.All(rig.H.Server.Lines, l => Assert.DoesNotContain("questionsecret1", l.Text, StringComparison.Ordinal));
        Assert.Equal("Use Bearer questionsecret1 here?", rig.H.HumanWaits.Get(question)!.Question);
    }

    static string Ask(Rig rig, JobRecord job, string text = "Which option?")
    {
        var turn = rig.H.Teams.ManagedMembers(ChainServer.Url, rig.Id).Single(m => m.JobId == job.JobId).Turn;
        var wait = rig.H.HumanWaits.Request(ChainServer.Url, rig.Id, "lead", turn, job.JobId, "key", text);
        Assert.Null(wait.Error);
        return wait.Wait!.QuestionId;
    }

    [Fact]
    public async Task Interrupting_one_member_leaves_the_others_running()
    {
        using var rig = new Rig(["worker-1"]);
        await rig.Tick();
        var lead = rig.Start();
        var worker = rig.Start();
        var waiting = rig.Send("later", interrupt: false, member: "worker-1");
        await rig.Tick();
        var before = rig.H.Teams.ManagedMembers(ChainServer.Url, rig.Id).Where(t => t.Member == "worker-1").ToList();
        rig.Send();

        await rig.Tick();

        Assert.Equal(JobStatus.Cancelled, rig.Job(lead.Job.JobId).Status);
        Assert.Equal(JobStatus.Running, rig.Job(worker.Job.JobId).Status);
        Assert.Equal(before, rig.H.Teams.ManagedMembers(ChainServer.Url, rig.Id).Where(t => t.Member == "worker-1").ToList());
        Assert.Equal(worker.Job.JobId, rig.Turn(waiting).ParentJobId);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"interrupt\":null")]
    public async Task Command_without_the_interrupt_field_waits_as_today(string field)
    {
        using var rig = new Rig(capability: false);
        var p = await rig.Working();
        var m = Guid.NewGuid();
        rig.H.Server.RawCommands.Add($$"""{"commandId":"{{m}}","kind":"SendMessage","targetAgentName":"lead","text":"hello"{{field}}}""");

        await rig.Tick(2);

        Assert.Equal(JobStatus.Running, rig.Job(p.Job.JobId).Status);
        Assert.False(rig.Row(m)!.Interrupt);
        var ack = rig.Ack(m)!.Value;
        Assert.Equal(["commandId", "accepted", "reason"], ack.EnumerateObject().Select(x => x.Name));
        rig.Complete(p.Run);
        rig.Complete(rig.Start().Run);
        await rig.Tick(3);
        Assert.Empty(rig.MessageBatches(m));
        Assert.DoesNotContain("Interrupted", rig.H.Server.Batches.SelectMany(b => b.GetProperty("events").EnumerateArray())
            .Select(e => e.GetProperty("state").GetString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Turn_without_early_confirmation_is_starting_until_it_ends(bool succeeds)
    {
        using var rig = new Rig();
        await rig.Working();
        var m = rig.Send();
        await rig.Tick();
        var next = rig.Start();
        rig.Store.RecordBackendEvidence(next.Run, 4242, acked: false);
        rig.WritePrompt(next.Run);

        await rig.Tick(2);
        Assert.Equal("starting", rig.State(m));
        Assert.Empty(rig.Events(m));
        if (succeeds) { rig.Complete(next.Run); }
        else { rig.Store.EndUnsuccessfully(next.Run, JobStatus.Failed, "agent_error"); }
        await rig.Tick(2);

        Assert.Equal([("started", null)], rig.Events(m));
    }

    [Theory]
    [InlineData("backend_delivery_failed")]
    [InlineData("session_expired")]
    [InlineData("backend_failed")]
    public async Task Failed_write_is_reported_as_not_delivered(string reason)
    {
        using var rig = new Rig();
        await rig.Working();
        var m = rig.Send();
        await rig.Tick();
        var next = rig.Start();
        rig.Store.RecordBackendEvidence(next.Run, 4242, acked: false);
        rig.Store.EndUnsuccessfully(next.Run, JobStatus.Failed, reason);

        await rig.Tick(2);

        Assert.Equal([("notDelivered", reason)], rig.Events(m));
        Assert.Null(rig.Store.BeginNextAttempt());
    }

    [Fact]
    public async Task Second_interrupt_before_confirmation_waits_for_the_first_message()
    {
        using var rig = new Rig();
        await rig.Working();
        var a = rig.Send("A", interrupt: false);
        var m1 = rig.Send("one");
        await rig.Tick();
        var first = rig.Start();
        var m2 = rig.Send("two");

        await rig.Tick();
        Assert.Equal(("waiting", "interrupt_unsupported"), (rig.State(m2), rig.Reason(m2)));
        rig.Confirm(first.Run);
        await rig.Tick();
        Assert.Equal(JobStatus.Running, rig.Job(first.Job.JobId).Status);
        Assert.Equal(("waiting", "interrupt_unsupported"), (rig.State(m2), rig.Reason(m2)));

        rig.Complete(first.Run);
        var second = rig.Start();
        Assert.Equal(rig.Turn(m2).JobId, second.Job.JobId);
        rig.Complete(second.Run);
        Assert.Equal(rig.Turn(a).JobId, rig.Start().Job.JobId);
        Assert.Equal(rig.Turn(m1).JobId, first.Job.JobId);
    }

    [Fact]
    public async Task Message_still_pending_when_its_turn_was_interrupted_is_accepted_later()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var full = true;
        rig.FollowUp = request => full && request.Instruction == "A" ? JobResult.Fail(JobErrors.QueueFull) : rig.H.FollowUp.Execute(request);
        var a = rig.Send("A", interrupt: false);
        await rig.Tick();
        rig.Send("M");
        await rig.Tick();
        Assert.Equal((JobStatus.Cancelled, "interrupted"), (rig.Job(p.Job.JobId).Status, rig.Job(p.Job.JobId).ReasonCode));

        full = false;
        await rig.Tick();

        Assert.True(rig.Ack(a)!.Value.GetProperty("accepted").GetBoolean());
        Assert.Equal(JobStatus.Queued, rig.Turn(a).Status);
    }

    [Fact]
    public async Task Turn_that_ends_during_a_tick_is_reported_before_the_phase_completes()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var m = rig.Send(interrupt: false);
        await rig.Tick();
        rig.Complete(p.Run);
        var next = rig.Start();
        var ended = false;
        // The turn ends after the message states of this tick are judged, while its output is uploaded.
        rig.H.Server.Intercept = request =>
        {
            if (!ended && request.RequestUri!.AbsolutePath.EndsWith("/agent-stream", StringComparison.Ordinal) && !IsMessageBatch(request))
            {
                ended = true;
                rig.Complete(next.Run);
            }
            return null;
        };

        await rig.Tick(4);

        Assert.True(ended);
        Assert.Equal("started", rig.Events(m)[^1].State);
        Assert.Single(rig.H.Server.Completions);
    }

    [Fact]
    public async Task Refused_message_event_does_not_fail_the_phase()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var refused = 0;
        rig.H.Server.Intercept = request => IsMessageBatch(request) && ++refused > 0 ? new HttpResponseMessage(HttpStatusCode.BadRequest) : null;
        var m = rig.Send(interrupt: false);
        await rig.Tick();
        rig.Complete(p.Run);
        var next = rig.Start();
        rig.Confirm(next.Run);

        await rig.Tick(2);
        Assert.Equal(1, refused);
        rig.Complete(next.Run);
        await rig.Tick(3);

        Assert.Equal(1, refused);
        Assert.Empty(rig.H.Server.Failures);
        Assert.Single(rig.H.Server.Completions);
        Assert.Contains(rig.H.Logs, l => l.Contains("message event rejected", StringComparison.Ordinal));
    }

    /// <summary>The daemon stopped after it recorded the process of a message turn: restart recovery must look at the prompt.</summary>
    static (JobRecord Job, RunRef Run) ClaimWithoutSession(Rig rig)
    {
        var claim = rig.Store.BeginNextAttempt()!;
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        // No process has this id, so the restart can prove that the agent is gone.
        rig.Store.RecordBackendEvidence(run, int.MaxValue, acked: false);
        return (claim.Job, run);
    }

    [Fact]
    public async Task Restart_before_the_prompt_write_queues_the_message_again_one_time()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "process markers are read from /proc");
        using var rig = new Rig();
        await rig.Working();
        var m = rig.Send();
        await rig.Tick();
        var first = ClaimWithoutSession(rig);
        rig.Store.QuarantineUncertainAttempts();
        await rig.Tick();
        Assert.Equal("starting", rig.State(m));

        var restarted = rig.H.Database;
        var store = new JobStore(restarted, DurabilityCheckpoints.None);
        using var dispatcher = new DispatchJob(store, new BackendCatalog().Register(BackendCatalog.Codex,
                () => new ScriptedBackend(r => [new BackendEvidence.Result(r.Correlation, "corrected")])),
            new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), rig.H.Logs.Add);
        dispatcher.RestoreAfterRestart(store.RestartCandidates());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var loop = dispatcher.RunAsync(lifetime.Token);
        await Bounded.Until(() => rig.Job(first.Job.JobId).Status == JobStatus.Completed, "the message turn to run again");
        await lifetime.CancelAsync();
        try { await loop; }
        catch (OperationCanceledException) { }
        await rig.Tick(2);

        Assert.Equal(2, rig.Store.GetRuns(first.Job.JobId).Count);
        Assert.Equal((true, true), (rig.H.Teams.LatestRun(first.Job.JobId)!.Value.PromptSending, rig.H.Teams.LatestRun(first.Job.JobId)!.Value.PromptSent));
        Assert.Equal("started", rig.Events(m)[^1].State);
    }

    [Fact]
    public async Task Second_restart_before_the_prompt_write_is_reported_as_not_delivered()
    {
        using var rig = new Rig();
        await rig.Working();
        var m = rig.Send();
        await rig.Tick();
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var turn = ClaimWithoutSession(rig);
            rig.Store.QuarantineUncertainAttempts();
            Assert.True(rig.Store.FailUnattached(turn.Job.JobId));
        }

        await rig.Tick(2);

        Assert.Equal([("notDelivered", "daemon_restart_agent_gone")], rig.Events(m).TakeLast(1));
        Assert.Null(rig.Store.BeginNextAttempt());
    }

    [Fact]
    public async Task Restart_during_the_prompt_write_leaves_the_delivery_unresolved()
    {
        using var rig = new Rig();
        await rig.Working();
        var m = rig.Send();
        await rig.Tick();
        var turn = ClaimWithoutSession(rig);
        rig.Store.RecordPrompt(turn.Run, sent: false);
        rig.Store.QuarantineUncertainAttempts();
        await rig.Tick();
        Assert.Equal("starting", rig.State(m));

        Assert.True(rig.Store.FailUnattached(turn.Job.JobId));
        await rig.Tick(3);

        Assert.Equal("starting", rig.State(m));
        Assert.DoesNotContain(rig.Events(m), e => e.State is "started" or "notDelivered");
        Assert.Null(rig.Store.BeginNextAttempt());
        // The failed turn still decides the phase; the unresolved message does not hold it open.
        Assert.Single(rig.H.Server.Failures);
    }

    [Fact]
    public async Task Restart_after_an_unread_prompt_write_leaves_the_delivery_unresolved()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the fake Claude is a shell script");
        using var rig = new Rig();
        var p = await rig.Working();
        var m = rig.Send(interrupt: false);
        await rig.Tick();
        rig.Complete(p.Run);
        var job = rig.Turn(m).JobId;
        using var dir = new TempStateDir();
        var script = dir.File("claude");
        // Like Claude during initialization: the prompt fits in the pipe, and nothing reads it yet.
        File.WriteAllText(script, $$"""
            #!/usr/bin/env bash
            while [ ! -e '{{dir.File("gate")}}' ]; do sleep 0.05; done
            cat >'{{dir.File("received")}}'
            """.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (var daemon = new DispatchJob(rig.Store, new BackendCatalog().Register(BackendCatalog.Codex, () => new ClaudeCodeBackend(script)),
            new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), rig.H.Logs.Add))
        {
            using var first = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
            var running = daemon.RunAsync(first.Token);
            await Bounded.Until(() => rig.H.Teams.LatestRun(job) is { PromptSent: true }, "the end of the prompt write");
            // The database keeps the turn as running, as after a crash.
            await first.CancelAsync();
            try { await running; }
            catch (OperationCanceledException) { }
        }

        var store = new JobStore(rig.H.Database, DurabilityCheckpoints.None);
        store.QuarantineUncertainAttempts();
        await rig.Tick();
        Assert.Equal("starting", rig.State(m));

        using var restarted = new DispatchJob(store, new BackendCatalog(), new SpikeLimits(), DurabilityCheckpoints.None,
            new AdmissionGate(), rig.H.Logs.Add);
        restarted.RestoreAfterRestart(store.RestartCandidates());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var loop = restarted.RunAsync(lifetime.Token);
        await Bounded.Until(() => rig.Job(job).Status == JobStatus.Failed, "restart recovery to fail the turn");
        await lifetime.CancelAsync();
        try { await loop; }
        catch (OperationCanceledException) { }
        await rig.Tick(3);

        Assert.Equal("daemon_restart_agent_gone", rig.Job(job).ReasonCode);
        Assert.Equal("starting", rig.State(m));
        Assert.DoesNotContain(rig.Events(m), e => e.State is "started" or "notDelivered");
        Assert.False(File.Exists(dir.File("received")));
        Assert.Single(rig.TurnsOf("lead"), t => t.Instruction.Contains("Use option B", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Message_sent_after_a_priority_turn_waits_behind_the_last_queued_turn()
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var a = rig.Send("A", interrupt: false);
        var b = rig.Send("B", interrupt: false);
        await rig.Tick();
        rig.Send("M");
        await rig.Tick();
        rig.Complete(rig.Start().Run);
        var first = rig.Start();
        Assert.Equal(rig.Turn(a).JobId, first.Job.JobId);
        var c = rig.Send("C", interrupt: false);

        await rig.Tick();

        Assert.Equal(rig.Turn(b).JobId, rig.Turn(c).ParentJobId);
        Assert.Equal("waiting", Text(rig.Ack(c), "deliveryState"));
        Assert.Null(Text(rig.Ack(c), "deliveryReason"));
    }

    [Fact]
    public async Task Accepted_message_is_recovered_after_the_session_was_bound()
    {
        using var rig = new Rig();
        await rig.Tick();
        var claim = rig.Store.BeginNextAttempt()!;
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        var crash = true;
        rig.FollowUp = request =>
        {
            var accepted = rig.H.FollowUp.Execute(request);
            return crash ? throw new IOException("the daemon stopped after the acceptance") : accepted;
        };
        var m = rig.Send();
        try { await rig.Tick(); }
        catch (IOException) { }
        Assert.Null(rig.Row(m)!.MessageJob);
        crash = false;
        rig.Store.RecordSession(run, "bound-later");

        await rig.Tick();

        Assert.True(rig.Ack(m)!.Value.GetProperty("accepted").GetBoolean());
        Assert.Equal(2, rig.TurnsOf("lead").Count);
        var next = rig.Start();
        Assert.Equal(rig.Turn(m).JobId, next.Job.JobId);
        rig.Complete(next.Run);
        await rig.Tick(3);
        Assert.Equal("started", rig.State(m));
    }

    static bool IsMessageBatch(HttpRequestMessage request)
    {
        if (!request.RequestUri!.AbsolutePath.EndsWith("/agent-stream", StringComparison.Ordinal)) { return false; }
        var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        request.Content = new StringContent(body);
        return body.Contains("\"batchId\":\"message:", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task Lost_lease_on_a_message_event_is_not_treated_as_a_refusal(HttpStatusCode status, bool retried)
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var refuse = true;
        var sent = new List<string>();
        rig.H.Server.Intercept = request =>
        {
            if (!IsMessageBatch(request)) { return null; }
            sent.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            request.Content = new StringContent(sent[^1]);
            return refuse ? new HttpResponseMessage(status) : null;
        };
        var m = rig.Send(interrupt: false);
        await rig.Tick();
        rig.Complete(p.Run);
        var next = rig.Start();
        rig.Confirm(next.Run);

        try { await rig.Tick(); }
        catch (Exception ex) when (ex is WorkerTokenRejectedException or HttpRequestException) { }

        Assert.True(rig.Row(m)!.ReportedRevision < rig.Row(m)!.Revision);
        if (retried)
        {
            refuse = false;
            // A transient error backs the item off; a new adapter after the backoff sends the saved event again.
            await Bounded.Until(async () =>
            {
                await rig.Tick();
                return rig.MessageBatches(m).Count > 0 ? "sent" : null;
            }, "the event to be sent again");
            Assert.Equal(sent[0], sent[^1]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Turn_that_carries_an_answer_is_not_interrupted(bool running)
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var question = Ask(rig, p.Job);
        rig.Complete(p.Run);
        rig.Send("yes", interrupt: false, questionId: question);
        await rig.Tick(2);
        (JobRecord Job, RunRef Run)? answer = running ? rig.Start() : null;
        var m = rig.Send();

        await rig.Tick();

        Assert.Equal(("waiting", "interrupt_unsupported"), (rig.State(m), rig.Reason(m)));
        answer ??= rig.Start();
        Assert.NotEqual(rig.Turn(m).JobId, answer.Value.Job.JobId);
        rig.Confirm(answer.Value.Run);
        rig.Complete(answer.Value.Run);
        await rig.Tick();
        Assert.Equal(rig.Turn(m).JobId, rig.Start().Job.JobId);
        Assert.NotEqual("failed", rig.H.HumanWaits.Get(question)!.Status);
        Assert.Empty(rig.H.Server.Failures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Message_during_an_open_question_waits_for_the_answer_turn(bool interrupt)
    {
        using var rig = new Rig();
        var p = await rig.Working();
        var question = Ask(rig, p.Job);
        rig.Complete(p.Run);
        var m = rig.Send(interrupt: interrupt);

        await rig.Tick();
        rig.Clock.Advance(TimeSpan.FromSeconds(11));
        await rig.Tick();

        Assert.Null(rig.Row(m)!.MessageJob);
        Assert.Equal(("waiting", interrupt ? "interrupt_unsupported" : null), (rig.State(m), rig.Reason(m)));
        Assert.NotEqual("failed", rig.H.HumanWaits.Get(question)!.Status);
        rig.Send("yes", interrupt: null, questionId: question);
        await rig.Tick(3);
        var answer = rig.Start();
        Assert.Equal(answer.Job.JobId, rig.H.HumanWaits.Get(question)!.ResumedJobId);
        rig.Complete(answer.Run);
        await rig.Tick();
        Assert.Equal(rig.Turn(m).JobId, rig.Start().Job.JobId);
        Assert.Empty(rig.H.Server.Failures);
    }

    [Fact]
    public async Task Returning_to_an_earlier_state_is_sent_with_a_new_batch_id()
    {
        using var rig = new Rig();
        await rig.Working();
        var error = JobErrors.QueueFull;
        rig.FollowUp = _ => JobResult.Fail(error);
        var lose = false;
        var bodies = new List<string>();
        rig.H.Server.Intercept = request =>
        {
            if (!IsMessageBatch(request)) { return null; }
            bodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            request.Content = new StringContent(bodies[^1]);
            if (!lose) { return null; }
            lose = false;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };
        var m = rig.Send(interrupt: false);
        await rig.Tick();
        rig.Clock.Advance(TimeSpan.FromSeconds(11));
        lose = true;
        try { await rig.Tick(); }
        catch (HttpRequestException) { }
        await Bounded.Until(async () =>
        {
            await rig.Tick();
            return bodies.Count >= 3 ? "replayed" : null;
        }, "the lost event to be sent again");
        Assert.Equal(bodies[1], bodies[2]);

        var sent = bodies.Count;
        await rig.Tick();
        Assert.Equal(sent, bodies.Count);
        error = JobErrors.StorageBusy; // Still pending, but no longer refused for capacity.
        await rig.Tick();

        var batches = bodies.Select(b => JsonElement.Parse(b)).ToList();
        Assert.Equal($"message:{m:D}:1", batches[0].GetProperty("batchId").GetString());
        Assert.Equal($"message:{m:D}:3", batches[^1].GetProperty("batchId").GetString());
        Assert.Empty(batches[^1].GetProperty("lines").EnumerateArray());
        var last = batches[^1].GetProperty("events")[0];
        Assert.Equal("message", last.GetProperty("kind").GetString());
        Assert.Equal("lead", last.GetProperty("agentName").GetString());
        Assert.Equal("codex", last.GetProperty("backend").GetString());
        Assert.Equal(rig.Id.ToString("D"), last.GetProperty("teamId").GetString());
        Assert.Equal(m, last.GetProperty("commandId").GetGuid());
        Assert.Equal("waiting", last.GetProperty("deliveryState").GetString());
        Assert.False(last.TryGetProperty("deliveryReason", out _));
    }

    [Fact]
    public async Task Recording_a_message_before_several_waiting_turns_shifts_them_all()
    {
        using var rig = new Rig(["worker-1"]);
        await rig.Working();
        var commands = new[] { rig.Send("one", interrupt: false), rig.Send("two", interrupt: false), rig.Send("three", interrupt: false) };
        await rig.Tick();
        var worker = rig.H.Teams.ManagedMembers(ChainServer.Url, rig.Id).Where(t => t.Member == "worker-1").ToList();
        var m = rig.Send("M");

        await rig.Tick(2);

        var lead = rig.H.Teams.ManagedMembers(ChainServer.Url, rig.Id).Where(t => t.Member == "lead").ToList();
        Assert.Equal([0, 1, 2, 3, 4], lead.Select(t => t.Turn));
        Assert.Equal([rig.Row(m)!.MessageJob!, .. commands.Select(c => rig.Row(c)!.MessageJob!)], lead.Skip(1).Select(t => t.JobId));
        Assert.Equal(worker, rig.H.Teams.ManagedMembers(ChainServer.Url, rig.Id).Where(t => t.Member == "worker-1").ToList());
        rig.H.Teams.RecordMemberBefore(ChainServer.Url, rig.Id, "lead", rig.Row(m)!.MessageJob!);
        Assert.Equal(lead, rig.H.Teams.ManagedMembers(ChainServer.Url, rig.Id).Where(t => t.Member == "lead").ToList());
    }
}
