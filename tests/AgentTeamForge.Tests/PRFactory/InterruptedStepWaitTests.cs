using System.Net;
using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;
using Rig = AgentTeamForge.Tests.PRFactory.MessageInterruptTests.Rig;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>A step in which a ticket message interrupted a turn waits, instead of failing, while work is uncommitted.</summary>
public sealed class InterruptedStepWaitTests
{
    const string Question = "I received the new scope, but I did not start it. Do you want me to continue with the new scope?";
    static CancellationToken Cancel => TestContext.Current.CancellationToken;
    static string Git(string cwd, params string[] args) => ChainHarness.Git(cwd, args);
    static string Head(string cwd) => Git(cwd, "rev-parse", "HEAD");

    static void CommitAll(string cwd)
    {
        Git(cwd, "add", "-A");
        Git(cwd, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-m", "work");
    }

    static void Write(string cwd, string file, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(cwd, file))!);
        File.WriteAllText(Path.Combine(cwd, file), content);
    }

    /// <summary>A writable Claude step whose first turn runs; the harness's own intake accepts only codex.</summary>
    static async Task<(JobRecord Job, RunRef Run)> ClaudeWorking(Rig rig)
    {
        rig.Block = _ => null;
        var accept = new AcceptJob(rig.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), new SpikeLimits(), true,
            new AdmissionGate(), [BackendCatalog.Claude], _ => ["opus"]);
        await rig.H.Adapter(submit: request => accept.Execute(request with { Model = "opus", Effort = "high" }), clock: rig.Clock)
            .TickAsync(ChainHarness.Machine, Cancel);
        return rig.Start();
    }

    static Rig ClaudeRig() => new(readOnly: false, agent: PRFactoryAgentType.ClaudeCode);

    /// <summary>The first turn leaves a change, a message interrupts it, and the message turn ends without a commit.</summary>
    static async Task<(JobRecord First, JobRecord Message)> Wait(Rig rig, string answer = Question, bool claude = false, bool newFile = false)
    {
        var first = claude ? await ClaudeWorking(rig) : await rig.Working();
        Write(first.Job.Cwd!, "base.txt", "changed");
        if (newFile) { Write(first.Job.Cwd!, "src/new.txt", "new"); }
        var command = rig.Send();
        await rig.Tick();
        var next = rig.Start();
        Assert.Equal(rig.Turn(command).JobId, next.Job.JobId);
        rig.Complete(next.Run, answer);
        await rig.Tick(3);
        return (rig.Job(first.Job.JobId), rig.Job(next.Job.JobId));
    }

    static void NoSideEffects(Rig rig)
    {
        Assert.Empty(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Failures);
        Assert.Empty(rig.H.Server.Artefacts);
        Assert.Null(rig.H.RemoteHead($"prfactory/{rig.Id:D}"));
    }

    static List<JsonElement> Waiting(Rig rig) => [.. rig.H.Server.Batches.Where(b =>
        b.GetProperty("batchId").GetString()!.StartsWith("uncommitted:", StringComparison.Ordinal))];

    static string? LastState(Rig rig, string member) => rig.H.Server.Batches.SelectMany(b => b.GetProperty("events").EnumerateArray())
        .Where(e => e.GetProperty("kind").GetString() == "member" && e.GetProperty("agentName").GetString() == member)
        .Select(e => e.GetProperty("state").GetString()).LastOrDefault();

    static string Failure(Rig rig) => Assert.Single(rig.H.Server.Failures);

    // T01
    [Fact]
    public async Task Interrupting_message_is_typed_and_the_committed_step_completes()
    {
        using var rig = ClaudeRig();
        var first = await ClaudeWorking(rig);
        Write(first.Job.Cwd!, "base.txt", "changed");
        var m = rig.Send("Use option B");

        await rig.Tick();

        Assert.Equal((JobStatus.Cancelled, "interrupted"), (rig.Job(first.Job.JobId).Status, rig.Job(first.Job.JobId).ReasonCode));
        Assert.DoesNotContain(";native_claude=1", rig.Turn(m).Options, StringComparison.Ordinal);
        Assert.Equal("Use option B\n\n" + PRFactoryWorkItems.ContinueInstruction, rig.Turn(m).Instruction);
        var next = rig.Start();
        Assert.Equal((first.Job.SessionId, first.Job.Cwd), (next.Job.SessionId, next.Job.Cwd));
        CommitAll(next.Job.Cwd!);
        Write(next.Job.Cwd!, "__pycache__/x.pyc", "generated");
        rig.Complete(next.Run, "Done with option B");
        await rig.Tick(3);

        Assert.Contains("Done with option B", Assert.Single(rig.H.Server.Completions).GetRawText(), StringComparison.Ordinal);
        Assert.Empty(rig.H.Server.Failures);
        Assert.Empty(Waiting(rig));
        Assert.Equal(Head(next.Job.Cwd!), rig.H.RemoteHead($"prfactory/{rig.Id:D}"));
    }

    // T03
    [Fact]
    public async Task Uncommitted_changes_after_an_interrupt_hold_the_step()
    {
        using var rig = new Rig(readOnly: false);
        var first = await rig.Working();
        var cwd = first.Job.Cwd!;
        Write(cwd, "base.txt", "changed");
        Write(cwd, "src/new.txt", "new");
        var status = Git(cwd, "status", "--porcelain");
        rig.Send();
        await rig.Tick();
        rig.Complete(rig.Start().Run, Question);

        for (var i = 0; i < 3; i++)
        {
            await rig.Tick();
            NoSideEffects(rig);
        }

        var team = rig.H.Teams.Get(ChainServer.Url, rig.Id)!.State;
        Assert.True(team is not ("failed" or "completed"), team);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(cwd, "base.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(cwd, "src/new.txt")));
        Assert.Equal(status, Git(cwd, "status", "--porcelain"));
        Assert.Null(rig.Store.BeginNextAttempt());
    }

    // T04
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Waiting_step_shows_the_state_and_the_last_answer(bool question)
    {
        using var rig = new Rig(readOnly: false);
        var answer = question ? Question : "I changed the file.";
        var (_, message) = await Wait(rig, answer);
        await rig.Tick(3);

        var batch = Assert.Single(Waiting(rig));
        Assert.Equal($"uncommitted:{message.JobId}", batch.GetProperty("batchId").GetString());
        Assert.Equal(rig.H.Server.Item.LeaseToken, batch.GetProperty("leaseToken").GetGuid());
        Assert.Equal(0, batch.GetProperty("lines").GetArrayLength());
        var e = Assert.Single(batch.GetProperty("events").EnumerateArray().ToList());
        foreach (var (name, value) in new[]
        {
            ("kind", "member"), ("teamId", rig.Id.ToString("D")), ("agentName", "lead"), ("backend", message.Backend), ("state", "Waiting"),
        })
        {
            Assert.True(e.TryGetProperty(name, out var actual));
            Assert.Equal(value, actual.GetString());
        }
        Assert.Equal(rig.H.Server.Item.RepositoryId, e.GetProperty("repositoryId").GetGuid());
        Assert.True(!e.TryGetProperty("spawnedBy", out var spawned) || spawned.ValueKind == JsonValueKind.Null);
        var all = rig.H.Server.Batches.Select(b => b.GetRawText()).ToList();
        var answered = rig.H.Server.Batches.FindIndex(b => b.GetProperty("lines").EnumerateArray()
            .Any(l => l.GetProperty("recordKind").GetString() == "job-result" && l.GetProperty("text").GetString() == answer));
        Assert.InRange(answered, 0, all.IndexOf(batch.GetRawText()) - 1);
        Assert.Equal("Waiting", LastState(rig, "lead"));
    }

    // T05
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Next_message_continues_the_waiting_session(bool interrupt)
    {
        using var rig = ClaudeRig();
        var (first, _) = await Wait(rig, claude: true, newFile: true);
        NoSideEffects(rig);
        var turns = rig.TurnsOf("lead").Count;
        var m = rig.Send("Yes, continue", interrupt);

        await rig.Tick();

        Assert.Equal(turns + 1, rig.TurnsOf("lead").Count);
        Assert.DoesNotContain(";native_claude=1", rig.Turn(m).Options, StringComparison.Ordinal);
        Assert.Equal(interrupt, rig.Turn(m).Instruction.Contains(PRFactoryWorkItems.ContinueInstruction, StringComparison.Ordinal));
        var next = rig.Start();
        Assert.Equal((first.SessionId, first.Cwd), (next.Job.SessionId, next.Job.Cwd));
        Assert.True(File.Exists(Path.Combine(next.Job.Cwd!, "src/new.txt")));
        CommitAll(next.Job.Cwd!);
        rig.Complete(next.Run, "finished");
        await rig.Tick(3);

        Assert.Equal("started", rig.State(m));
        Assert.Single(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Failures);
        Assert.Equal(Head(next.Job.Cwd!), rig.H.RemoteHead($"prfactory/{rig.Id:D}"));
    }

    // T06
    [Fact]
    public async Task Second_uncommitted_turn_waits_again()
    {
        using var rig = new Rig(readOnly: false);
        var (_, message) = await Wait(rig);
        rig.Send("Go on", false);
        await rig.Tick();
        var next = rig.Start();
        rig.Complete(next.Run, "still not committed");

        await rig.Tick(3);

        NoSideEffects(rig);
        Assert.Equal([$"uncommitted:{message.JobId}", $"uncommitted:{next.Job.JobId}"],
            Waiting(rig).Select(b => b.GetProperty("batchId").GetString()!));
        Assert.Equal("Waiting", LastState(rig, "lead"));
    }

    // T07
    [Fact]
    public async Task Waiting_step_survives_a_restart()
    {
        using var rig = ClaudeRig();
        var (first, message) = await Wait(rig, claude: true);
        var status = Git(first.Cwd!, "status", "--porcelain");
        new JobStore(rig.H.Database, DurabilityCheckpoints.None).QuarantineUncertainAttempts();
        PRFactoryWorkItems.ForgetWaitingReport(message.JobId);

        await rig.Tick(2);

        NoSideEffects(rig);
        Assert.Null(rig.Store.BeginNextAttempt());
        Assert.Equal(status, Git(first.Cwd!, "status", "--porcelain"));
        Assert.Equal([$"uncommitted:{message.JobId}", $"uncommitted:{message.JobId}"],
            Waiting(rig).Select(b => b.GetProperty("batchId").GetString()!));

        rig.Send("Finish", false);
        await rig.Tick();
        var next = rig.Start();
        Assert.Equal((first.SessionId, first.Cwd), (next.Job.SessionId, next.Job.Cwd));
        CommitAll(next.Job.Cwd!);
        rig.Complete(next.Run);
        await rig.Tick(3);
        Assert.Single(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Failures);
    }

    // T08
    [Theory]
    [InlineData("KillAgent")]
    [InlineData("cancel")]
    public async Task Stop_ends_a_waiting_step_as_today(string action)
    {
        using var rig = new Rig(readOnly: false);
        var (first, _) = await Wait(rig);
        NoSideEffects(rig);
        Assert.Single(Waiting(rig));
        var turns = rig.TurnsOf("lead").Count;
        if (action == "cancel") { rig.H.Server.Status = 5; }
        else { rig.Kill(); }

        await rig.Tick(3);

        if (action == "cancel")
        {
            Assert.Empty(rig.H.Server.Completions);
            Assert.Empty(rig.H.Server.Failures);
            Assert.Empty(rig.H.Server.Artefacts);
            Assert.Equal("cancelled", rig.H.Authorities.Disposition(ChainServer.Url, rig.Id));
            Assert.Equal("failed", rig.H.Teams.Get(ChainServer.Url, rig.Id)!.State);
        }
        else
        {
            Assert.Contains("Publication requires committed output", Failure(rig), StringComparison.Ordinal);
            Assert.Contains("base.txt", Failure(rig), StringComparison.Ordinal);
            Assert.Empty(rig.H.Server.Completions);
        }
        Assert.Null(rig.H.RemoteHead($"prfactory/{rig.Id:D}"));
        Assert.Equal("changed", File.ReadAllText(Path.Combine(first.Cwd!, "base.txt")));
        Assert.Equal(turns, rig.TurnsOf("lead").Count);
        Assert.Single(Waiting(rig));
    }

    // T09
    [Fact]
    public async Task Unconfirmed_typed_message_is_not_delivered_or_resent()
    {
        using var rig = ClaudeRig();
        await ClaudeWorking(rig);
        // The server keeps offering the command, as after lost acknowledgements.
        rig.H.Server.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/ack", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"applied\":1}") } : null;
        var m = rig.Send();
        await rig.Tick();
        Assert.DoesNotContain(";native_claude=1", rig.Turn(m).Options, StringComparison.Ordinal);
        var claim = rig.Store.BeginNextAttempt()!;
        rig.Store.RecordPrompt(new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), sent: false);
        rig.Store.QuarantineUncertainAttempts();

        await rig.Tick(3);

        Assert.Equal("starting", rig.State(m));
        Assert.DoesNotContain(rig.Events(m), e => e.State == "started");
        Assert.Equal(2, rig.TurnsOf("lead").Count);
        Assert.Single(rig.Store.GetRuns(claim.Job.JobId));
        Assert.Null(rig.Store.BeginNextAttempt());
        Assert.Empty(rig.H.Server.Completions);
        Assert.Empty(Waiting(rig));
    }

    // T11
    [Fact]
    public async Task Step_without_an_interrupt_is_unchanged()
    {
        using var rig = ClaudeRig();
        var first = await ClaudeWorking(rig);
        var a = rig.Send("A", false);
        var b = rig.Send("B", false);
        await rig.Tick();
        Assert.Equal(JobStatus.Running, rig.Job(first.Job.JobId).Status);
        Write(first.Job.Cwd!, "base.txt", "changed");
        rig.Complete(first.Run);
        var order = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var next = rig.Start();
            order.Add(next.Job.JobId);
            Assert.Contains(";native_claude=1", next.Job.Options, StringComparison.Ordinal);
            rig.Complete(next.Run);
        }

        await rig.Tick(3);

        Assert.Equal([rig.Turn(a).JobId, rig.Turn(b).JobId], order);
        Assert.Equal(("A", "B"), (rig.Turn(a).Instruction, rig.Turn(b).Instruction));
        Assert.Contains("Publication requires committed output", Failure(rig), StringComparison.Ordinal);
        Assert.Empty(Waiting(rig));
        Assert.Empty(rig.H.Server.Completions);
        Assert.Null(rig.H.RemoteHead($"prfactory/{rig.Id:D}"));
    }

    // T13
    [Theory]
    [InlineData("ended-by-itself")]
    [InlineData("other-work-item")]
    public async Task Only_an_interrupt_of_this_step_holds_it(string variant)
    {
        using var rig = new Rig(readOnly: false);
        var first = await rig.Working();
        var other = Guid.NewGuid();
        var otherCommand = Guid.NewGuid();
        if (variant == "ended-by-itself")
        {
            rig.Interrupt = id =>
            {
                rig.Complete(first.Run, "own result");
                return rig.H.Stop.Execute(id, true);
            };
            rig.Send();
            await rig.Tick();
            var next = rig.Start();
            Write(next.Job.Cwd!, "base.txt", "changed");
            rig.Complete(next.Run);
        }
        else
        {
            var job = rig.H.Accept.Execute(new SubmitJobRequest("other-item", "work", null, false) { Backend = BackendCatalog.Codex, Cwd = rig.H.Repo }).Job!;
            rig.Store.Cancel(job.JobId, "prfactory", "connector", interrupt: true);
            Assert.Equal((JobStatus.Cancelled, "interrupted"), (rig.Job(job.JobId).Status, rig.Job(job.JobId).ReasonCode));
            rig.H.Teams.EnsureMessage(ChainServer.Url, other, otherCommand, "lead", true, rig.Clock.GetUtcNow());
            rig.H.Teams.SetInterruptedJob(ChainServer.Url, other, otherCommand, job.JobId);
            Write(first.Job.Cwd!, "base.txt", "changed");
            rig.Complete(first.Run);
        }
        var row = rig.H.Teams.Message(ChainServer.Url, other, otherCommand);

        await rig.Tick(3);

        Assert.Contains("Publication requires committed output", Failure(rig), StringComparison.Ordinal);
        Assert.Empty(Waiting(rig));
        Assert.Equal(row, rig.H.Teams.Message(ChainServer.Url, other, otherCommand));
    }

    static (JobRecord Job, RunRef Run) StartOf(Rig rig, string member)
    {
        var next = rig.Start();
        Assert.Contains(rig.TurnsOf(member), t => t.JobId == next.Job.JobId);
        return next;
    }

    /// <summary>The lead checkout and the member checkout of the named repository.</summary>
    static (string Lead, string Worker) Checkouts(Rig rig, bool secondary)
    {
        var key = $"{ChainServer.Url}|{rig.Id:D}";
        if (secondary) { key = new PRFactoryRepositorySetStore(rig.H.Database).Get(key)!.Members[1].WorkspaceKey; }
        var workspace = new PRFactoryWorkspaceStore(rig.H.Database).Get(key)!;
        return (workspace.LeadPath, workspace.Members[0].Path);
    }

    /// <summary>Steps 1 to 5 of T16: the merge turn for the late commit is queued.</summary>
    static async Task<(string Sha, string Lead)> LateCommit(Rig rig, bool secondary)
    {
        await rig.Tick();
        var lead = StartOf(rig, "lead");
        var worker = StartOf(rig, "worker-1");
        rig.Send(member: "worker-1");
        await rig.Tick();
        var workerNext = StartOf(rig, "worker-1");
        var (_, workerCwd) = Checkouts(rig, false);
        Write(workerCwd, "src/worker.txt", "worker");
        rig.Complete(workerNext.Run, Question);
        ChainHarness.Commit(lead.Job.Cwd!, "lead.txt", "lead");
        rig.Complete(lead.Run);
        await rig.Tick(3);

        NoSideEffects(rig);
        Assert.Null(rig.H.Teams.MemberJob(ChainServer.Url, rig.Id, "lead", 1000));
        var held = Assert.Single(Waiting(rig)).GetProperty("events")[0];
        Assert.Equal(("worker-1", "lead"), (held.GetProperty("agentName").GetString(), held.GetProperty("spawnedBy").GetString()));
        Assert.NotEqual(worker.Job.JobId, workerNext.Job.JobId);

        rig.Send("commit", false, "worker-1");
        await rig.Tick();
        var commit = StartOf(rig, "worker-1");
        CommitAll(workerCwd);
        rig.Complete(commit.Run);
        await rig.Tick(3);
        var finalize = StartOf(rig, "lead");
        Assert.Equal(finalize.Job.JobId, rig.H.Teams.MemberJob(ChainServer.Url, rig.Id, "lead", 1000));
        rig.Send();
        await rig.Tick();
        var interrupted = StartOf(rig, "lead");
        Write(lead.Job.Cwd!, "review.txt", "review");
        rig.Complete(interrupted.Run, Question);
        await rig.Tick(3);
        NoSideEffects(rig);

        var (leadRepo, workerRepo) = Checkouts(rig, secondary);
        rig.Send("correct it", false, "worker-1");
        await rig.Tick();
        var correction = StartOf(rig, "worker-1");
        var sha = ChainHarness.Commit(workerRepo, "correction.txt", "correction");
        rig.Complete(correction.Run);
        await rig.Tick(3);
        NoSideEffects(rig);
        Assert.Null(rig.Store.BeginNextAttempt());

        rig.Send("finish", false);
        await rig.Tick();
        var finish = StartOf(rig, "lead");
        CommitAll(lead.Job.Cwd!);
        rig.Complete(finish.Run);
        await rig.Tick(2);
        Assert.Empty(rig.H.Server.Completions);
        return (sha, leadRepo);
    }

    static List<JobRecord> MergeTurns(Rig rig, string sha) =>
        [.. rig.TurnsOf("lead").Where(t => t.IdempotencyKey.Contains("prf-late-merge:", StringComparison.Ordinal)
            && t.Instruction.Contains(sha, StringComparison.Ordinal))];

    // T16
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uncommitted_member_holds_the_merge(bool secondary)
    {
        using var rig = new Rig(["worker-1"], readOnly: false);
        if (secondary) { rig.H.AddSecondary(Guid.NewGuid()); }
        var (sha, leadRepo) = await LateCommit(rig, secondary);
        var key = secondary ? new PRFactoryRepositorySetStore(rig.H.Database).Get($"{ChainServer.Url}|{rig.Id:D}")!.Members[1].WorkspaceKey
            : $"{ChainServer.Url}|{rig.Id:D}";
        var merged = new PRFactoryWorkspaceStore(rig.H.Database).Integration(key, 1);

        var merge = Assert.Single(MergeTurns(rig, sha));
        Assert.Contains("worker-1", merge.Instruction, StringComparison.Ordinal);
        Assert.Contains(leadRepo, merge.Instruction, StringComparison.Ordinal);
        var turn = StartOf(rig, "lead");
        Assert.Equal(merge.JobId, turn.Job.JobId);
        Git(leadRepo, "-c", "user.name=Test", "-c", "user.email=test@localhost", "merge", "--no-edit", sha);
        rig.Complete(turn.Run);
        await rig.Tick(3);

        Assert.Single(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Failures);
        var remote = secondary ? rig.H.SecondaryRemote! : rig.H.Remote;
        Assert.Equal("correction", Git(remote, "show", $"prfactory/{rig.Id:D}:correction.txt"));
        Assert.Equal("lead", Git(rig.H.Remote, "show", $"prfactory/{rig.Id:D}:lead.txt"));
        Assert.Equal(merged, new PRFactoryWorkspaceStore(rig.H.Database).Integration(key, 1));
    }

    // T17
    [Fact]
    public async Task Unmerged_late_commit_fails_the_step()
    {
        using var rig = new Rig(["worker-1"], readOnly: false);
        var (sha, _) = await LateCommit(rig, false);
        rig.Complete(StartOf(rig, "lead").Run);

        await rig.Tick(3);

        Assert.Contains("worker-1", Failure(rig), StringComparison.Ordinal);
        Assert.Contains(sha, Failure(rig), StringComparison.Ordinal);
        Assert.Single(MergeTurns(rig, sha));
        Assert.Empty(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Artefacts);
        Assert.Null(rig.H.RemoteHead($"prfactory/{rig.Id:D}"));
    }

    // T18
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uncommitted_secondary_repository_holds_the_step(bool readOnly)
    {
        using var rig = new Rig(readOnly: false);
        rig.H.AddSecondary(Guid.NewGuid());
        if (readOnly)
        {
            rig.H.Server.Item.ContextJson = rig.H.Server.Item.ContextJson!.Replace("\"defaultBranch\":\"main\"",
                "\"defaultBranch\":\"main\",\"readOnly\":true", StringComparison.Ordinal);
        }
        var first = await rig.Working();
        rig.Send();
        await rig.Tick();
        var next = rig.Start();
        ChainHarness.Commit(next.Job.Cwd!, "work.txt", "work");
        var key = new PRFactoryRepositorySetStore(rig.H.Database).Get($"{ChainServer.Url}|{rig.Id:D}")!.Members[1].WorkspaceKey;
        Write(new PRFactoryWorkspaceStore(rig.H.Database).Get(key)!.LeadPath, "base.txt", "changed");
        rig.Complete(next.Run, Question);

        await rig.Tick(3);

        if (readOnly)
        {
            Assert.Empty(Waiting(rig));
            Assert.Contains("Read-only repository secondary changed", Failure(rig), StringComparison.Ordinal);
        }
        else
        {
            NoSideEffects(rig);
            Assert.Equal("lead", Assert.Single(Waiting(rig)).GetProperty("events")[0].GetProperty("agentName").GetString());
        }
        Assert.Null(rig.H.RemoteHead($"prfactory/{rig.Id:D}"));
        Assert.Equal("", Git(rig.H.SecondaryRemote!, "branch", "--list", "prfactory/*"));
    }

    // T19
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task Refused_waiting_event_does_not_fail_the_step(HttpStatusCode status)
    {
        using var rig = new Rig(readOnly: false);
        var refuse = true;
        var attempts = new List<string>();
        rig.H.Server.Intercept = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/agent-stream", StringComparison.Ordinal)) { return null; }
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            request.Content = new StringContent(body);
            if (!body.Contains("\"batchId\":\"uncommitted:", StringComparison.Ordinal)) { return null; }
            attempts.Add(body);
            return refuse ? new HttpResponseMessage(status) : null;
        };

        var (first, message) = await Wait(rig);

        NoSideEffects(rig);
        Assert.NotEmpty(attempts);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(first.Cwd!, "base.txt")));
        if (status == HttpStatusCode.BadRequest)
        {
            Assert.Single(attempts);
            Assert.Single(rig.H.Logs, l => l.Contains("waiting event rejected", StringComparison.Ordinal));
        }
        else if (status == HttpStatusCode.ServiceUnavailable)
        {
            refuse = false;
            await Bounded.Until(async () =>
            {
                await rig.Tick();
                return Waiting(rig).Count > 0 ? "accepted" : null;
            }, "the waiting event to be accepted");
            var sent = attempts.Count;
            await rig.Tick(3);
            Assert.Equal(sent, attempts.Count);
            Assert.All(attempts, body => Assert.Contains($"\"batchId\":\"uncommitted:{message.JobId}\"", body, StringComparison.Ordinal));
        }
        else
        {
            Assert.False(PRFactoryWorkItems.RemembersWaitingReport(message.JobId));
            NoSideEffects(rig);
        }
    }

    // T02 and T14
    [Theory]
    [InlineData("ClaudeCode")]
    [InlineData("Codex")]
    public async Task RealHerdr_InterruptingMessageFinishesTheStep(string agent)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("ATF_REAL_HERDR") == "1",
            "set ATF_REAL_HERDR=1 on Linux for a live interactive run");
        var claude = agent == "ClaudeCode";
        var output = TestContext.Current.TestOutputHelper!;
        using var rig = new Rig(readOnly: false, agent: claude ? PRFactoryAgentType.ClaudeCode : PRFactoryAgentType.Codex);
        rig.H.Server.Item.Prompt = "Do these steps in order. 1: Write the word FIRST to base.txt. 2: Run the shell command `sleep 90` "
            + "and wait for it. 3: Create second.txt with the word SECOND. 4: Commit base.txt and second.txt with git. Then reply with one short line.";
        var seed = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value, StringComparer.Ordinal);
        var sessions = new System.Collections.Concurrent.ConcurrentBag<string>();
        var terminal = new HerdrTerminal(new HerdrTerminalOptions
        {
            Environment = seed,
            SessionPrefix = "atf-test-",
            NewSessionName = () =>
            {
                var session = "atf-test-" + Guid.NewGuid().ToString("N")[..12];
                sessions.Add(session);
                return session;
            },
        });
        var name = claude ? BackendCatalog.Claude : BackendCatalog.Codex;
        var model = claude ? "sonnet" : "gpt-6-luna";
        using var backend = new HerdrInteractiveBackend(terminal, claude ? InteractiveAgentKind.Claude : InteractiveAgentKind.Codex,
            Path.GetDirectoryName(rig.H.WorkspaceRoot)!);
        using var dispatcher = new DispatchJob(rig.Store, new BackendCatalog().Register(name, () => backend),
            new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), line => output.WriteLine(line));
        var stop = new StopJob(rig.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), dispatcher.CancelRunning,
            interruptRunning: dispatcher.InterruptRunning, signal: dispatcher.Signal, interruptOnlyRunning: true);
        rig.Interrupt = id => stop.Execute(id, true);
        rig.Block = dispatcher.InterruptBlock;
        var accept = new AcceptJob(rig.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), new SpikeLimits(), true,
            new AdmissionGate(), [name], _ => [model]);
        await rig.H.Adapter(submit: request => accept.Execute(request with { Model = model, Effort = "medium" }), clock: rig.Clock)
            .TickAsync(ChainHarness.Machine, Cancel);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var loop = dispatcher.RunAsync(lifetime.Token);
        var lead = rig.TurnsOf("lead")[0].JobId;
        try
        {
            var cwd = rig.Job(lead).Cwd!;
            await Until(() => Task.FromResult(File.ReadAllText(Path.Combine(cwd, "base.txt")).Contains("FIRST", StringComparison.Ordinal)
                && rig.H.Teams.LatestRun(lead) is { PromptSent: true } or { Acked: true }), "the first change");
            var m = rig.Send("Change of plan: base.txt must contain exactly the text OPTION_B and nothing else, not FIRST.");

            await Until(async () =>
            {
                await rig.Tick();
                return rig.H.Server.Completions.Count + rig.H.Server.Failures.Count > 0;
            }, "the step to end");

            var message = rig.Turn(m);
            output.WriteLine($"message turn: {message.Status}; answer: {message.ResultText}");
            Assert.Empty(rig.H.Server.Failures);
            Assert.Single(rig.H.Server.Completions);
            Assert.Equal(rig.Job(lead).SessionId, message.SessionId);
            if (claude) { Assert.DoesNotContain(";native_claude=1", message.Options, StringComparison.Ordinal); }
            Assert.Equal(2, rig.TurnsOf("lead").Count);
            var branch = $"prfactory/{rig.Id:D}";
            Assert.Equal("OPTION_B", Git(rig.H.Remote, "show", branch + ":base.txt"));
            Assert.Equal("SECOND", Git(rig.H.Remote, "show", branch + ":second.txt"));
        }
        finally
        {
            foreach (var turn in rig.TurnsOf("lead")) { output.WriteLine($"{turn.JobId}: {turn.Status} {turn.ReasonCode} {turn.ResultText}"); }
            await lifetime.CancelAsync();
            try { await loop; }
            catch (OperationCanceledException) { }
            // Only the sessions that this test named.
            foreach (var session in sessions)
            {
                foreach (var verb in new[] { "stop", "delete" })
                {
                    using var herdr = System.Diagnostics.Process.Start("herdr", ["session", verb, session]);
                    await herdr.WaitForExitAsync(CancellationToken.None);
                }
            }
        }

        static async Task Until(Func<Task<bool>> ready, string what)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!await ready())
            {
                Assert.True(clock.Elapsed < TimeSpan.FromMinutes(8), "timed out waiting for " + what);
                await Task.Delay(1000, Cancel);
            }
        }
    }
}
