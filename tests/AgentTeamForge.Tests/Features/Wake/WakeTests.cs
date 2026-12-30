using System.Text.RegularExpressions;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Wake;
using AgentTeamForge.DAL.Features.Wake;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Features.Sessions;
using AgentTeamForge.DAL.Features.External;
using AgentTeamForge.Business.Features.External;
using AgentTeamForge.Host.Features.Jobs;
using AgentTeamForge.Host.Features.Wake;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Load;
using AgentTeamForge.Tests.Support;
using System.Net.Sockets;
using System.Text;

namespace AgentTeamForge.Tests.Features.Wake;

public sealed class WakeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_stop_wake_query_matches_native_session_and_home(bool codex)
    {
        using var f = await AgentTeamForge.Tests.Features.Jobs.NativeInterruptFixture.Create(codex);
        var wake = new WakeStore(f.Jobs.Database);
        var target = NativeTarget(f, wake);
        NativeNotice(f, target);
        f.Stop.Execute(f.Child);
        Assert.True(f.Store.HasPendingNativeInterruptForWake(target.Kind, target.Address, target.Home));
        Assert.False(f.Store.HasPendingNativeInterruptForWake(target.Kind, target.Address, target.Home + "other"));
        Assert.False(f.Store.HasPendingNativeInterruptForWake(target.Kind, target.Address + "other", target.Home));
        var clock = DateTimeOffset.UtcNow;
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, clock: () => clock, coalesce: TimeSpan.Zero,
            claudeGone: _ => false, pendingNativeInterrupt: f.Store.HasPendingNativeInterruptForWake);
        var before = Assert.Single(wake.Pending());
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Empty(poster.Attempts);
        Assert.Equal(before.NotifiedSeq, Assert.Single(wake.Pending()).NotifiedSeq);
        Assert.Equal(before.Unread, Assert.Single(wake.Pending()).Unread);
        f.Quarantine("native_interrupt_unconfirmed");
        Assert.Equal("native_released", f.Stop.Release(f.Child).Outcome);
        Assert.False(f.Store.HasPendingNativeInterruptForWake(target.Kind, target.Address, target.Home));
        clock += TimeSpan.FromSeconds(3);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);
        Assert.Equal(before.LatestSeq, Assert.Single(wake.Pending()).NotifiedSeq);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_native_stop_defers_wake_and_detects_inflight_wake_race(bool codex)
    {
        using var f = await AgentTeamForge.Tests.Features.Jobs.NativeInterruptFixture.Create(codex);
        var wake = new WakeStore(f.Jobs.Database);
        var target = NativeTarget(f, wake);
        NativeNotice(f, target);
        var poster = new DelayedPoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero, claudeGone: _ => false,
            pendingNativeInterrupt: f.Store.HasPendingNativeInterruptForWake);
        var posting = coordinator.TickAsync(TestContext.Current.CancellationToken);
        try
        {
            await poster.Started.Task.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
            f.Stop.Execute(f.Child);
            await f.Until(() => f.Control.Escapes == 1);
            // This notice passed the last routing check before the durable stop was recorded.
            f.HumanInput();
            f.Confirm();
        }
        finally { poster.Release.TrySetResult(); await posting; }
        await f.Until(() => f.Store.GetJob(f.Child)!.ReasonCode == "native_interrupt_misdirected");
        Assert.True(f.Store.IsSessionFenced(f.Child));
        Assert.NotEqual(JobStatus.Cancelled, f.Store.GetJob(f.Child)!.Status);
        var unrelated = wake.Register("other", "codex", "other-session", "", "/other-home");
        NativeNotice(f, unrelated, "unrelated");
        var otherPoster = new FakePoster();
        await new WakeCoordinator(wake, otherPoster, _ => { }, coalesce: TimeSpan.Zero, claudeGone: _ => false,
            pendingNativeInterrupt: f.Store.HasPendingNativeInterruptForWake).TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(otherPoster.Attempts, attempt => attempt.Target.Key == unrelated.Key);
    }

    static WakeRegistration NativeTarget(AgentTeamForge.Tests.Features.Jobs.NativeInterruptFixture f, WakeStore wake)
    {
        var target = wake.Register("native", f.Codex ? "codex" : "claude", f.Codex ? f.Session : "/test/managed.sock", "secret", f.Codex ? f.Home : "123");
        if (!f.Codex)
        {
            var sessions = new LeadSessionStore(f.Jobs.Database);
            var lead = sessions.Start(f.Home, "managed-child:" + f.Parent);
            sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        }
        return target;
    }

    static void NativeNotice(AgentTeamForge.Tests.Features.Jobs.NativeInterruptFixture f, WakeRegistration target, string key = "notice")
    {
        var accepted = f.Accept.Execute(new(key, "notice source", null, false)
        { Backend = f.Codex ? "codex" : "claude", TargetAgent = key, WakeKey = target.Key, WakeGeneration = target.Generation });
        Assert.NotNull(accepted.Job);
        var claim = f.Store.BeginNextAttempt()!;
        Assert.Equal(accepted.Job.JobId, claim.Job.JobId);
        Assert.True(f.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done"));
    }

    [Fact]
    public async Task Policy_blocked_jobs_are_counted_in_the_notice_without_their_message()
    {
        using var f = new JobFixture();
        var wake = new WakeStore(f.Database);
        var first = wake.Register("codex:policy", "codex", "thread-1", "", "/tmp");
        var second = wake.Register("codex:other", "codex", "thread-2", "", "/tmp");
        string Fail(WakeRegistration target, string key, string code, string message)
        {
            Assert.Equal("accepted", f.Accept().Execute(new SubmitJobRequest(key, "work", null, false)
            { WakeKey = target.Key, WakeGeneration = target.Generation }).Outcome);
            var claim = f.Store.BeginNextAttempt()!;
            Assert.True(f.Store.EndUnsuccessfully(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation),
                JobStatus.Failed, code, message));
            return claim.Job.JobId;
        }
        var blocked = new[]
        {
            Fail(first, "p1", "provider_policy_block", "Codex: secret policy text"),
            Fail(first, "p2", "provider_policy_block", "Codex: secret policy text"),
        };
        Finish(f, first, "normal");
        using (var connection = f.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            // A second event row of one job, so the join repeats the job.
            command.CommandText = "INSERT INTO events (job_id, kind, created_at) SELECT job_id, kind, created_at FROM events WHERE job_id=$job AND kind='failed'";
            command.Parameters.AddWithValue("$job", blocked[0]);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Fail(second, "other", "agent_api_error", "Codex: mentions provider_policy_block");
        var clock = DateTimeOffset.UtcNow;
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, clock: () => clock, coalesce: TimeSpan.Zero, claudeGone: _ => false);

        await coordinator.TickAsync(TestContext.Current.CancellationToken);

        long Revision(WakeRegistration target) => wake.Pending().Single(s => s.Target.Key == target.Key).LatestSeq;
        string Notice(WakeRegistration target) => poster.Attempts.Single(a => a.Target.Key == target.Key).Notice;
        var mixed = Notice(first);
        Assert.Contains("3 job(s) finished", mixed);
        Assert.Matches(@"\b2 of the finished\b[^.]*provider_policy_block", mixed);
        Assert.Matches($@"revision {Revision(first)}\b", mixed);
        AssertListsUnread(mixed);
        var plain = Notice(second);
        Assert.Contains("1 job(s) finished", plain);
        Assert.DoesNotContain("provider_policy_block", plain);
        Assert.Matches($@"revision {Revision(second)}\b", plain);
        AssertListsUnread(plain);
        Assert.All(new[] { mixed, plain }, notice => Assert.DoesNotContain("secret policy text", notice));

        foreach (var id in blocked) { wake.MarkRead(id, JobStatus.Failed, first.Key, first.Generation); }
        Finish(f, first, "later");
        poster.Attempts.Clear();
        clock += TimeSpan.FromMinutes(30);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        clock += TimeSpan.FromMinutes(30);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain("provider_policy_block", poster.Attempts.First(a => a.Target.Key == first.Key).Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void Pending_counts_each_active_target_separately_and_ignores_inactive_targets()
    {
        using var f = new JobFixture();
        var wake = new WakeStore(f.Database);
        var targets = "a,b,c".Split(',').Select(n => wake.Register("codex:" + n, "codex", "thread-" + n, "", "/tmp")).ToArray();
        List<string> Finished(WakeRegistration target, int count)
        {
            var ids = new List<string>();
            for (var i = 0; i < count; i++)
            {
                Assert.Equal("accepted", f.Accept().Execute(new SubmitJobRequest(target.Key + i, "work", null, false)
                { WakeKey = target.Key, WakeGeneration = target.Generation }).Outcome);
                var claim = f.Store.BeginNextAttempt()!;
                f.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done");
                ids.Add(claim.Job.JobId);
            }
            return ids;
        }
        var a = Finished(targets[0], 2);
        var b = Finished(targets[1], 2);
        var c = Finished(targets[2], 1);
        wake.MarkRead(b[0], JobStatus.Completed, targets[1].Key, targets[1].Generation);
        wake.Invalidate(targets[2].Key);
        long Highest(params string[] ids)
        {
            using var db = LoadDatabase.Open(f.DatabasePath);
            return ids.Max(id => LoadDatabase.Scalar(db, $"SELECT max(seq) FROM events WHERE job_id='{id}' AND kind='completed'"));
        }

        var first = wake.Pending().OrderBy(s => s.Target.Key, StringComparer.Ordinal).ToArray();

        Assert.Equal([("codex:a", 2, Highest([.. a])), ("codex:b", 1, Highest(b[1]))],
            first.Select(s => (s.Target.Key, s.Unread, s.LatestSeq)));
        foreach (var id in a) { wake.MarkRead(id, JobStatus.Completed, targets[0].Key, targets[0].Generation); }

        var second = Assert.Single(wake.Pending());

        Assert.Equal(("codex:b", 1, Highest(b[1])), (second.Target.Key, second.Unread, second.LatestSeq));
        Assert.NotEmpty(c);
    }

    sealed class FakePoster(Func<WakeRegistration, string, bool>? send = null) : IWakePoster
    {
        public readonly List<(WakeRegistration Target, string Notice)> Attempts = [];
        public Task<bool> PostAsync(WakeRegistration target, string notice, CancellationToken cancellationToken)
        {
            Attempts.Add((target, notice));
            return Task.FromResult(send?.Invoke(target, notice) ?? true);
        }
    }

    sealed class DelayedPoster : IWakePoster
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<bool> PostAsync(WakeRegistration target, string notice, CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return true;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Completion_after_a_folder_move_wakes_the_lead(bool newTargetBound)
    {
        using var f = new JobFixture();
        var sessions = new AgentTeamForge.DAL.Features.Sessions.LeadSessionStore(f.Database);
        var wake = new WakeStore(f.Database);
        var old = sessions.Start("/workspace/first", "old", "claude", "native-a", "/home/.claude");
        var oldTarget = wake.Register("codex:old", "codex", "old", "", "/tmp");
        sessions.BindWake(old.SessionId, oldTarget.Key, oldTarget.Generation);
        var job = f.Accept().Execute(new SubmitJobRequest("job", "hello", null, false)
        { LeadSessionId = old.SessionId, WakeKey = oldTarget.Key, WakeGeneration = oldTarget.Generation }).Job!;
        var claim = f.Store.BeginNextAttempt()!;

        Assert.NotNull(sessions.Resume(old.SessionId, "/workspace/second", "new", "claude", "native-a", "/home/.claude").Session);
        var expected = oldTarget.Key;
        if (newTargetBound)
        {
            var newTarget = wake.Register("codex:new", "codex", "new", "", "/tmp");
            sessions.BindWake(old.SessionId, newTarget.Key, newTarget.Generation);
            expected = newTarget.Key;
        }
        Assert.True(f.Store.Complete(new AgentTeamForge.DAL.Features.Jobs.RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done"));
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero, claudeGone: _ => false);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);

        Assert.Equal(expected, Assert.Single(poster.Attempts).Target.Key);
    }

    /// <summary>A lead with a running job and queued follow-ups behind it; time moves only through <see cref="Tick"/>.</summary>
    sealed class Blocked : IDisposable
    {
        public readonly JobFixture F = new();
        public readonly WakeStore Wake;
        public readonly LeadSessionStore Sessions;
        public readonly string Lead;
        public readonly RunRef Run;
        public readonly List<string> FollowUps = [];
        public DateTimeOffset Clock = DateTimeOffset.UtcNow;
        public FakePoster Poster = new();
        WakeCoordinator coordinator;

        public Blocked(int followUps = 1, bool register = true)
        {
            Wake = new WakeStore(F.Database);
            Sessions = new LeadSessionStore(F.Database);
            Lead = Sessions.Start("/workspace/blocked", "blocked").SessionId;
            if (register) { Register("codex:blocked"); }
            var parent = F.Accept().Execute(new SubmitJobRequest("p", "work", null, false) { LeadSessionId = Lead }).Job!;
            var claim = F.Store.BeginNextAttempt()!;
            Run = new(parent.JobId, claim.RunId, claim.Generation, claim.Correlation);
            F.Store.RecordSession(Run, "native");
            var follow = new FollowUpJob(F.Store, JobFixture.Operator, F.Accept());
            for (var i = 0; i < followUps; i++)
            {
                var result = follow.Execute(new FollowUpRequest(parent.JobId, "secret instruction", "f" + i) { Defer = true, LeadSessionId = Lead });
                FollowUps.Add(result.Job!.JobId);
            }
            coordinator = Coordinator(Wake);
        }

        public void Register(string key)
        {
            var target = Wake.Register(key, "codex", key, "", "/tmp");
            Sessions.BindWake(Lead, target.Key, target.Generation);
        }

        WakeCoordinator Coordinator(WakeStore store) => new(store, Poster, _ => { }, clock: () => Clock, coalesce: TimeSpan.Zero, claudeGone: _ => false);

        public void Restart() => coordinator = Coordinator(new WakeStore(AgentTeamForge.DAL.Sqlite.JobDatabase.Open(F.DatabasePath, TimeSpan.FromSeconds(2))));

        public void Block() => Assert.True(F.Store.EndUnsuccessfully(Run, JobStatus.NeedsReconciliation, "interactive_completion_unobserved"));

        public void SetParent(string status, int fenced)
        {
            using var db = LoadDatabase.Open(F.DatabasePath);
            LoadDatabase.Execute(db, "UPDATE jobs SET status=$s,session_fenced=$f WHERE job_id=$id", ("$s", status), ("$f", fenced), ("$id", Run.JobId));
        }

        public async Task Tick(int seconds = 0)
        {
            Clock += TimeSpan.FromSeconds(seconds);
            await coordinator.TickAsync(TestContext.Current.CancellationToken);
        }

        public string[] Notices => Poster.Attempts.Select(a => a.Notice).Where(n => n.Contains("is accepted but blocked", StringComparison.Ordinal)).ToArray();

        public void Dispose() => F.Dispose();
    }

    [Fact]
    public async Task Blocked_follow_up_notifies_the_lead_after_fifteen_seconds()
    {
        using var b = new Blocked();
        b.Block();
        await b.Tick();
        await b.Tick(14);
        Assert.Empty(b.Notices);

        await b.Tick(2);

        var blocker = b.Run.JobId;
        Assert.Equal($"[AgentTeamForge wake] Follow-up {b.FollowUps[0]} is accepted but blocked by job {blocker} (parent_needs_reconciliation). "
            + $"Call mcp__agentteamforge__get_job with job_id={blocker}. To release the session, call mcp__agentteamforge__stop_job with job_id={blocker}; "
            + "this also cancels queued follow-ups that were sent to that job.", Assert.Single(b.Notices));
    }

    [Fact]
    public async Task Short_or_interrupted_block_sends_no_notice()
    {
        using var b = new Blocked();
        b.Block();
        await b.Tick();
        b.SetParent(JobStatus.Running, 0);
        await b.Tick(10);
        b.SetParent(JobStatus.NeedsReconciliation, 1);
        await b.Tick(10);
        await b.Tick(14);
        Assert.Empty(b.Notices);

        await b.Tick(2);
        Assert.Single(b.Notices);
    }

    [Fact]
    public async Task Blocked_notice_is_not_repeated_after_restart_or_new_registration()
    {
        using var b = new Blocked();
        b.Block();
        await b.Tick();
        await b.Tick(16);
        Assert.Single(b.Notices);

        b.Register("codex:second");
        b.Restart();
        await b.Tick();
        await b.Tick(600);
        b.SetParent(JobStatus.Running, 0);
        await b.Tick(1);
        b.SetParent(JobStatus.NeedsReconciliation, 1);
        await b.Tick();
        await b.Tick(16);

        Assert.Single(b.Notices);
    }

    [Fact]
    public async Task Each_blocked_follow_up_is_announced_once()
    {
        using var b = new Blocked(followUps: 2);
        b.Block();
        await b.Tick();
        await b.Tick(16);
        await b.Tick(600);

        Assert.Equal(2, b.Notices.Length);
        Assert.All(b.FollowUps, id => Assert.Single(b.Notices, n => n.Contains("Follow-up " + id, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocked_notice_waits_until_the_lead_can_receive_it(bool failedPost)
    {
        using var b = new Blocked(register: failedPost);
        var reachable = !failedPost;
        b.Poster = new FakePoster((_, _) => reachable);
        b.Restart();
        b.Block();
        await b.Tick();
        await b.Tick(60);
        Assert.Equal(JobReasons.ParentNeedsReconciliation, b.F.Get().Execute(b.FollowUps[0]).Job!.ReasonCode);
        var failed = b.Notices.Length;

        reachable = true;
        if (!failedPost) { b.Register("codex:late"); }
        await b.Tick(3);
        await b.Tick(16);
        await b.Tick(600);

        Assert.Equal(failed + 1, b.Notices.Length);
    }

    [Fact]
    public async Task Released_follow_up_starts_and_gets_no_notice()
    {
        using var b = new Blocked();
        b.Block();
        await b.Tick();
        Assert.True(b.F.Store.SettleInterrupted(b.Run.JobId));

        await b.Tick(16);

        Assert.Empty(b.Notices);
        Assert.Equal(b.FollowUps[0], b.F.Store.BeginNextAttempt(hasMarkedProcess: (_, _) => false)!.Job.JobId);
    }

    [Fact]
    public async Task Block_that_ends_during_the_scan_sends_no_notice()
    {
        using var b = new Blocked(followUps: 2);
        b.Poster = new FakePoster((_, notice) =>
        {
            if (notice.Contains("is accepted but blocked", StringComparison.Ordinal)) { b.SetParent(JobStatus.Running, 0); }
            return true;
        });
        b.Restart();
        b.Block();
        await b.Tick();
        await b.Tick(16);

        Assert.Single(b.Notices);
    }

    static string Finish(JobFixture fixture, WakeRegistration target, string key)
    {
        var accepted = fixture.Accept().Execute(new SubmitJobRequest(key, "secret result", null, false) { WakeKey = target.Key, WakeGeneration = target.Generation });
        Assert.Equal("accepted", accepted.Outcome);
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(fixture.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "secret result"));
        return claim.Job.JobId;
    }

    static string Park(JobFixture fixture, string leadSessionId, string key)
    {
        var accepted = fixture.Accept().Execute(new SubmitJobRequest(key, "work", null, false)
        { LeadSessionId = leadSessionId });
        Assert.Equal("accepted", accepted.Outcome);
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(fixture.Store.EndUnsuccessfully(
            new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation),
            JobStatus.NeedsReconciliation, "interactive_completion_unobserved"));
        return claim.Job.JobId;
    }

    /// <summary>Claude Code drops a channel message whose sender and body repeat within 30s, yet the write succeeds.</summary>
    sealed class DedupingPoster : IWakePoster
    {
        public readonly List<string> Delivered = [];
        public Task<bool> PostAsync(WakeRegistration target, string notice, CancellationToken cancellationToken)
        {
            if (!Delivered.Contains(notice)) { Delivered.Add(notice); }
            return Task.FromResult(true);
        }
    }

    static (WakeStore Wake, ExternalTeam Team, LeadSessionInfo Lead, string MemberToken) ExternalSetup(JobFixture fixture, string name)
    {
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/" + name, name + "-lead");
        var target = wake.Register("claude:" + name, "claude", "/tmp/" + name + ".sock", "secret", "1");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        var team = new ExternalTeam(new ExternalMemberStore(fixture.Database), wake);
        var member = team.Join(lead.SessionId, team.CreateTicket(lead.SessionId, lead.Workspace, "worker", null).Ticket!.Token).Member!;
        return (wake, team, lead, member.MemberToken);
    }

    static async Task<WakeSnapshot> NotifyAsync(WakeStore wake, WakeCoordinator coordinator, int unread)
    {
        var pending = Assert.Single(wake.PendingExternal());
        Assert.Equal(unread, pending.Unread);
        Assert.True(pending.LatestSeq > pending.NotifiedSeq);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Equal(pending.LatestSeq, Assert.Single(wake.PendingExternal()).NotifiedSeq);
        return pending;
    }

    [Fact]
    public async Task External_notices_differ_when_unread_returns_to_one_within_the_native_dedup_window()
    {
        using var fixture = new JobFixture();
        var (wake, team, lead, token) = ExternalSetup(fixture, "dedup");
        var poster = new DedupingPoster();
        var clock = DateTimeOffset.UtcNow;
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, clock: () => clock, coalesce: TimeSpan.Zero);
        var seqs = new List<long>();
        for (var step = 0; step < 3; step++)
        {
            Assert.True(step == 1
                ? team.SendFromOperator(lead.SessionId, lead.Workspace, "operator work", "op").Ok
                : team.Send(token, "agent report " + step).Ok);
            seqs.Add((await NotifyAsync(wake, coordinator, 1)).LatestSeq);
            team.ReadLead(lead.SessionId, lead.Workspace, null, 10);
            Assert.Empty(wake.PendingExternal());
        }
        Assert.Equal(3, poster.Delivered.Count);
        Assert.True(seqs[0] < seqs[1] && seqs[1] < seqs[2]);
        Assert.All(poster.Delivered, notice => Assert.DoesNotContain("report", notice));
    }

    [Fact]
    public async Task Operator_and_agent_messages_grow_the_unread_notice_alike()
    {
        using var fixture = new JobFixture();
        var (wake, team, lead, token) = ExternalSetup(fixture, "grow");
        var poster = new DedupingPoster();
        var clock = DateTimeOffset.UtcNow;
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, clock: () => clock, coalesce: TimeSpan.Zero);
        Assert.True(team.Send(token, "agent one").Ok);
        await NotifyAsync(wake, coordinator, 1);
        Assert.True(team.SendFromOperator(lead.SessionId, lead.Workspace, "operator two", "op").Ok);
        Assert.Equal(2, Assert.Single(wake.PendingExternal()).Unread);
        Assert.True(team.Send(token, "agent three").Ok);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, Assert.Single(wake.PendingExternal()).Unread);
        // The first notice is still queued in the busy session and covers the newer messages.
        Assert.Single(poster.Delivered);
    }

    [Fact]
    public async Task Operator_message_is_committed_before_exactly_one_notice()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/operator", "operator-lead");
        var target = wake.Register("codex:operator", "codex", "thread", "", "/tmp");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        var team = new ExternalTeam(new ExternalMemberStore(fixture.Database), wake);
        Assert.True(team.SendFromOperator(lead.SessionId, lead.Workspace, "operator work", "once").Ok);
        Assert.True(team.SendFromOperator(lead.SessionId, lead.Workspace, "operator work", "once").Ok);
        Assert.Equal(target, Assert.Single(wake.PendingExternal()).Target);
        var poster = new FakePoster((_, notice) =>
        {
            Assert.DoesNotContain("operator work", notice);
            var message = Assert.Single(team.ReadLead(lead.SessionId, lead.Workspace, null, 10).Inbox!.Messages);
            Assert.Equal("operator", message.From);
            Assert.Equal("operator work", message.Text);
            return true;
        });
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Completion_after_a_child_report_does_not_send_a_second_notice(bool readReport, bool failed)
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/report", "report-lead");
        var target = wake.Register("codex:report", "codex", "thread", "", "/tmp");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        var team = new ExternalTeam(new ExternalMemberStore(fixture.Database), wake);
        var job = fixture.Accept().Execute(new SubmitJobRequest("reported", "work", null, false)
        { LeadSessionId = lead.SessionId, WakeKey = target.Key, WakeGeneration = target.Generation }).Job!;
        var ticket = team.CreateTicket(lead.SessionId, lead.Workspace, "child-" + job.JobId, null).Ticket!;
        var member = team.Join(lead.SessionId, ticket.Token).Member!;
        var claim = fixture.Store.BeginNextAttempt()!;
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(team.Send(member.MemberToken, "report").Ok);
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        if (readReport) { team.ReadLead(lead.SessionId, lead.Workspace, null, 10); }
        Assert.True(failed ? fixture.Store.EndUnsuccessfully(run, JobStatus.Failed, "backend_failed")
            : fixture.Store.Complete(run, "result"));
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        // A report read before completion no longer announces it, so the completion wakes.
        Assert.Equal(failed || readReport ? 2 : 1, poster.Attempts.Count);
        Assert.Equal(failed || readReport ? 1 : 0, wake.Pending().Count);
    }

    [Fact]
    public async Task Report_read_after_completion_keeps_a_single_notice()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/late-read", "late-read-lead");
        var target = wake.Register("codex:late-read", "codex", "thread", "", "/tmp");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        var team = new ExternalTeam(new ExternalMemberStore(fixture.Database), wake);
        var job = fixture.Accept().Execute(new SubmitJobRequest("late-read", "work", null, false)
        { LeadSessionId = lead.SessionId, WakeKey = target.Key, WakeGeneration = target.Generation }).Job!;
        var member = team.Join(lead.SessionId,
            team.CreateTicket(lead.SessionId, lead.Workspace, "child-" + job.JobId, null).Ticket!.Token).Member!;
        var claim = fixture.Store.BeginNextAttempt()!;
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(team.Send(member.MemberToken, "report").Ok);
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.True(fixture.Store.Complete(run, "result"));
        team.ReadLead(lead.SessionId, lead.Workspace, null, 10);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);
        Assert.Empty(wake.Pending());
    }

    static (WakeStore Wake, ExternalMemberStore Members, LeadSessionInfo Lead, WakeRegistration Target, RunRef Run)
        CommittedReport(JobFixture fixture)
    {
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/report-order", "report-order");
        var target = wake.Register("codex:report-order", "codex", "thread", "", "/tmp");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        var job = fixture.Accept().Execute(new SubmitJobRequest("report-order", "work", null, false)
        { LeadSessionId = lead.SessionId, WakeKey = target.Key, WakeGeneration = target.Generation }).Job!;
        var members = new ExternalMemberStore(fixture.Database);
        Assert.True(members.EnsureMcpTeam(lead.SessionId, lead.Workspace, DateTimeOffset.UtcNow));
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(members.SendToLead(lead.SessionId, "child-" + job.JobId, "report", DateTimeOffset.UtcNow, null));
        return (wake, members, lead, target, new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation));
    }

    [Fact]
    public async Task Read_waiting_for_completion_transaction_does_not_duplicate_the_report_notice()
    {
        using var fixture = new JobFixture();
        var (wake, members, lead, _, run) = CommittedReport(fixture);
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        using var writer = fixture.Database.OpenConnection();
        using var tx = writer.BeginTransaction(deferred: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = Task.Run(() =>
        {
            started.SetResult();
            return members.ReadLeadCompat(lead.SessionId, null, 10, () => DateTimeOffset.UtcNow, null);
        }, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(reading.IsCompleted);
        // Commit the completion while the read is waiting for this write transaction.
        using var complete = writer.CreateCommand();
        complete.Transaction = tx;
        complete.CommandText = """
            UPDATE jobs SET status='completed',updated_at=$now WHERE job_id=$id;
            INSERT INTO events(job_id,kind,created_at) VALUES ($id,'completed',$now);
            """;
        complete.Parameters.AddWithValue("$id", run.JobId);
        complete.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        complete.ExecuteNonQuery();
        tx.Commit();
        Assert.Single((await reading.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!.Messages);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Empty(wake.Pending());
        Assert.Single(poster.Attempts);
    }

    [Fact]
    public async Task Retention_preserves_report_evidence_until_the_unread_job_is_retired()
    {
        using var fixture = new JobFixture();
        var (wake, members, lead, target, run) = CommittedReport(fixture);
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.True(fixture.Store.Complete(run, "result"));
        members.ReadLeadCompat(lead.SessionId, null, 10, () => DateTimeOffset.UtcNow, null);
        Assert.Empty(wake.Pending());
        var cutoff = DateTimeOffset.UtcNow.AddDays(40);
        var jobs = new PruneJobs(fixture.Database);
        Assert.Empty(jobs.Execute(cutoff, dryRun: false));
        Assert.Equal(0, members.Prune(cutoff, dryRun: true));
        Assert.Equal(0, members.Prune(cutoff, dryRun: false));
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Empty(wake.Pending());
        Assert.Single(poster.Attempts);

        // Reading the job retires its pin, so neither the job nor report is kept indefinitely.
        wake.MarkRead(run.JobId, JobStatus.Completed, target.Key, target.Generation);
        Assert.Equal(run.JobId, Assert.Single(jobs.Execute(cutoff, dryRun: false)));
        Assert.Equal(1, members.Prune(cutoff, dryRun: true));
        Assert.Equal(1, members.Prune(cutoff, dryRun: false));
    }

    [Fact]
    public void Prune_deletes_only_old_read_messages_without_an_unread_completion_report()
    {
        using var fixture = new JobFixture();
        var (_, members, lead, target, run) = CommittedReport(fixture);
        Assert.True(fixture.Store.Complete(run, "result"));
        var running = fixture.Accept().Execute(new SubmitJobRequest("running", "work", null, false)
        { LeadSessionId = lead.SessionId, WakeKey = target.Key, WakeGeneration = target.Generation }).Job!;
        Assert.Equal(running.JobId, fixture.Store.BeginNextAttempt()!.Job.JobId);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(1);
        // seq 1 is the completion report from CommittedReport. These are seq 2 to 5.
        Assert.True(members.SendToLead(lead.SessionId, "plain", "old read", now, null));
        Assert.True(members.SendToLead(lead.SessionId, "child-" + running.JobId, "running", now, null));
        Assert.True(members.SendToLead(lead.SessionId, "unread", "old unread", now, null));
        Assert.True(members.SendToLead(lead.SessionId, "new", "new read", cutoff.AddDays(1), null));
        using var db = fixture.Database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE external_messages SET read_at=$now WHERE sender<>'unread'";
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        Assert.Equal(4, command.ExecuteNonQuery());
        command.CommandText = "SELECT group_concat(seq ORDER BY seq) FROM external_messages";
        var all = (string)command.ExecuteScalar()!;

        Assert.Equal(2, members.Prune(cutoff, dryRun: true));
        Assert.Equal(all, command.ExecuteScalar());

        Assert.Equal(2, members.Prune(cutoff, dryRun: false));
        var kept = all.Split(',');
        Assert.Equal($"{kept[0]},{kept[3]},{kept[4]}", command.ExecuteScalar());
    }

    [Fact]
    public async Task An_earlier_turn_report_does_not_suppress_completion()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/old-report", "old-report-lead");
        var target = wake.Register("codex:old-report", "codex", "thread", "", "/tmp");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        var members = new ExternalMemberStore(fixture.Database);
        var team = new ExternalTeam(members, wake);
        var job = fixture.Accept().Execute(new SubmitJobRequest("old-report", "work", null, false)
        { LeadSessionId = lead.SessionId, WakeKey = target.Key, WakeGeneration = target.Generation }).Job!;
        Assert.True(members.EnsureMcpTeam(lead.SessionId, lead.Workspace, DateTimeOffset.UtcNow));
        Assert.True(members.SendToLead(lead.SessionId, "child-" + job.JobId, "old report", DateTimeOffset.UtcNow.AddMinutes(-1), null));
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(fixture.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "result"));
        var poster = new FakePoster();
        await new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero).TickAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, poster.Attempts.Count);
        Assert.Single(wake.Pending());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Follow_up_completion_uses_only_the_root_members_current_turn_report(bool reported)
    {
        using var fixture = new JobFixture();
        var (endpoint, wake, lead) = FollowUpSetup(fixture);
        var root = Submit(endpoint, lead, "root");
        var team = new ExternalTeam(new ExternalMemberStore(fixture.Database), wake);
        var member = team.Join(lead.SessionId,
            team.CreateTicket(lead.SessionId, lead.Workspace, "child-" + root, null).Ticket!.Token).Member!;
        var claim = fixture.Store.BeginNextAttempt()!;
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(fixture.Store.RecordSession(run, "native"));
        Assert.True(team.Send(member.MemberToken, "previous turn").Ok);
        Assert.True(fixture.Store.Complete(run, "first"));
        team.ReadLead(lead.SessionId, lead.Workspace, null, 10);
        var parent = root;
        for (var turn = 0; turn < 2; turn++)
        {
            var next = endpoint.Handle(new IpcRequest
            {
                Op = IpcProtocol.JobFollowUp,
                LeadSessionId = lead.SessionId,
                Workspace = lead.Workspace,
                JobId = parent,
                Instruction = "next",
                IdempotencyKey = "next-" + turn
            });
            Assert.True(next.Ok, next.Error);
            claim = fixture.Store.BeginNextAttempt()!;
            run = new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
            Assert.True(fixture.Store.RecordSession(run, "native"));
            if (reported) { Assert.True(team.Send(member.MemberToken, "current turn").Ok); }
            Assert.True(fixture.Store.Complete(run, "next"));
            Assert.Equal(reported ? 0 : 1, wake.Pending().Count);
            parent = next.Job!.JobId;
        }
    }

    [Fact]
    public async Task Interactive_park_notifies_once()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/park", "parent=1");
        var target = wake.Register("codex:park", "codex", "thread", "", "/tmp");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        Park(fixture, lead.SessionId, "park-once");
        Assert.Empty(wake.Pending());

        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);

        Assert.Single(poster.Attempts);
        Assert.Contains("idle without a native completion", poster.Attempts[0].Notice);
        Assert.Empty(wake.PendingParks());
    }

    [Fact]
    public void Sessionless_park_keeps_terminal_notice()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var target = wake.Register("codex:nosession", "codex", "thread", "", "/tmp");
        var accepted = fixture.Accept().Execute(new SubmitJobRequest("park-nosession", "work", null, false)
        { WakeKey = target.Key, WakeGeneration = target.Generation });
        Assert.Equal("accepted", accepted.Outcome);
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(fixture.Store.EndUnsuccessfully(
            new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation),
            JobStatus.NeedsReconciliation, "interactive_completion_unobserved"));

        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);
        Assert.Empty(wake.PendingParks());
    }

    [Fact]
    public async Task Registration_after_interactive_park_catches_up()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/park", "parent=2");
        Park(fixture, lead.SessionId, "park-before-registration");
        Assert.Empty(wake.PendingParks());

        var target = wake.Register("codex:late", "codex", "thread", "", "/tmp");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        var poster = new FakePoster();
        await new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero)
            .TickAsync(TestContext.Current.CancellationToken);

        Assert.Equal(target, Assert.Single(poster.Attempts).Target);
    }

    [Fact]
    public async Task Acknowledged_park_stays_quiet_after_reregistration_and_restart()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/park", "parent=3");
        var first = wake.Register("codex:park", "codex", "old", "", "/tmp");
        sessions.BindWake(lead.SessionId, first.Key, first.Generation);
        Park(fixture, lead.SessionId, "park-acked");
        var firstPoster = new FakePoster();
        await new WakeCoordinator(wake, firstPoster, _ => { }, coalesce: TimeSpan.Zero)
            .TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(firstPoster.Attempts);

        var second = wake.Register("codex:new", "codex", "new", "", "/tmp");
        sessions.BindWake(lead.SessionId, second.Key, second.Generation);
        var reopened = AgentTeamForge.DAL.Sqlite.JobDatabase.Open(fixture.Database.Path, TimeSpan.FromSeconds(2));
        var restarted = new WakeStore(reopened);
        Assert.Empty(restarted.PendingParks());
        var poster = new FakePoster();
        await new WakeCoordinator(restarted, poster, _ => { }, coalesce: TimeSpan.Zero)
            .TickAsync(TestContext.Current.CancellationToken);
        Assert.Empty(poster.Attempts);
    }

    [Fact]
    public void Cancelled_job_counts_as_finished_and_can_be_marked_read()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("codex:test", "codex", "thread", "", "/tmp");
        var job = fixture.Accept().Execute(new SubmitJobRequest("stopped", "work", null, false) { WakeKey = target.Key, WakeGeneration = target.Generation }).Job!;
        Assert.Empty(store.Pending());

        new StopJob(fixture.Store, JobFixture.Operator, _ => { }).Execute(job.JobId);

        Assert.Equal(1, Assert.Single(store.Pending()).Unread);
        store.MarkRead(job.JobId, JobStatus.Cancelled, target.Key, target.Generation);
        Assert.Empty(store.Pending());
    }

    [Fact]
    public void Completion_racing_a_read_of_the_running_job_stays_unread()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("codex:race", "codex", "thread", "", "/tmp");
        var job = fixture.Accept().Execute(new SubmitJobRequest("race", "work", null, false) { WakeKey = target.Key, WakeGeneration = target.Generation }).Job!;
        var claim = fixture.Store.BeginNextAttempt()!;
        var observed = fixture.Get().Execute(job.JobId).Job!; // get_job/list_jobs saw it running...

        Assert.True(fixture.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done"));
        store.MarkRead(job.JobId, observed.Status, target.Key, target.Generation); // ...and marks after it completed.

        Assert.Equal(JobStatus.Running, observed.Status);
        Assert.Equal(1, Assert.Single(store.Pending()).Unread);
    }

    [Fact]
    public async Task Coalesces_committed_jobs_and_only_reposts_after_read_or_renotify()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("codex:test", "codex", "thread", "", "/tmp");
        var first = Finish(fixture, target, "one");
        var second = Finish(fixture, target, "two");
        var time = DateTimeOffset.UtcNow;
        var poster = new FakePoster((_, notice) =>
        {
            Assert.DoesNotContain("secret result", notice);
            Assert.Equal("completed", fixture.Store.GetJob(first)!.Status);
            Assert.Equal("completed", fixture.Store.GetJob(second)!.Status);
            return true;
        });
        var coordinator = new WakeCoordinator(store, poster, _ => { }, () => time);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        time += TimeSpan.FromSeconds(1);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Empty(poster.Attempts);
        time += TimeSpan.FromSeconds(1);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);
        Assert.Contains("2 job(s)", poster.Attempts[0].Notice);
        Assert.Contains("list_jobs", poster.Attempts[0].Notice);
        Assert.Contains("unread=true", poster.Attempts[0].Notice);
        Assert.Contains("get_job", poster.Attempts[0].Notice);
        time += TimeSpan.FromSeconds(10);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);
        store.MarkRead(first, JobStatus.Completed, target.Key, target.Generation);
        store.MarkRead(second, JobStatus.Completed, target.Key, target.Generation);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Finish(fixture, target, "three");
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        time += TimeSpan.FromSeconds(2);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, poster.Attempts.Count);
    }

    [Fact]
    public async Task Failed_post_retries_with_bounded_backoff_and_keeps_unread()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("codex:test", "codex", "thread", "", "/tmp");
        Finish(fixture, target, "one");
        var time = DateTimeOffset.UtcNow;
        var poster = new FakePoster((_, _) => false);
        var failures = new List<string>();
        var coordinator = new WakeCoordinator(store, poster, failures.Add, () => time, TimeSpan.Zero);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);
        Assert.Contains(failures, line => line.Contains("wake post rejected:") && line.Contains("source=jobs"));
        time += TimeSpan.FromSeconds(1);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);
        time += TimeSpan.FromSeconds(1);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, poster.Attempts.Count);
        Assert.Equal(1, store.Pending().Single().Unread);
        var backoff = new WakeBackoff();
        for (var i = 0; i < 20; i++)
        {
            backoff.Failed(time);
        }

        Assert.Equal(TimeSpan.FromMinutes(5), backoff.Delay);
    }

    [Fact]
    public async Task Dead_claude_targets_are_pruned_live_ones_never_and_unread_rows_stay()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var gone = fixture.DatabasePath + ".gone.sock";
        var dead = store.Register("claude:dead", "claude", gone, "secret", "2147483647");
        var legacy = store.Register("claude:" + gone, "claude", gone, "", "");
        var live = store.Register("claude:live", "claude", fixture.DatabasePath, "secret", Environment.ProcessId.ToString());
        Finish(fixture, dead, "dead");
        Finish(fixture, legacy, "legacy");
        Finish(fixture, live, "live");
        var logs = new List<string>();
        var time = DateTimeOffset.UtcNow;
        // The Unix rule on every OS; per-platform liveness is covered by Claude_target_is_gone_only_when_its_owner_is_gone.
        async Task Tick() => await new WakeCoordinator(store, new FakePoster((_, _) => false), logs.Add, () => time, TimeSpan.Zero,
            claudeGone: t => WakeCoordinator.ClaudeTargetGone(t, "linux")).TickAsync(TestContext.Current.CancellationToken);
        await Tick();
        Assert.Equal(3, store.Pending().Count); // registered moments ago: inside the grace period

        time += TimeSpan.FromMinutes(11);
        await Tick();
        Assert.Equal("claude:live", Assert.Single(store.Pending()).Target.Key);
        Assert.Contains(logs, line => line.Contains("wake target pruned: target=claude:dead"));
        Assert.Contains(logs, line => line.Contains($"wake target pruned: target={legacy.Key}"));

        // Unread work survives the prune and wakes again once the session registers anew.
        store.Register("claude:dead", "claude", gone, "secret", "2147483647");
        Assert.Equal(1, store.Pending().Single(x => x.Target.Key == "claude:dead").Unread);
        store.Invalidate("claude:dead");

        // A live lead is never pruned: not after days of rejected posts, nor when new work lands after days idle.
        time += TimeSpan.FromDays(4);
        await Tick();
        Finish(fixture, live, "after-idle");
        time += TimeSpan.FromMinutes(11);
        await Tick();
        Assert.Equal(2, Assert.Single(store.Pending()).Unread);
        Assert.DoesNotContain(logs, line => line.Contains("pruned: target=claude:live"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_relay_keeps_a_resumable_leads_target_and_reconnect_delivers(bool completedOwner)
    {
        using var fixture = new JobFixture();
        var owner = fixture.Submit("orchestrator");
        var run = fixture.Store.BeginNextAttempt()!;
        if (completedOwner)
        {
            Assert.True(fixture.Store.Complete(new(run.Job.JobId, run.RunId, run.Generation, run.Correlation), "done"));
        }
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/orchestrator", "managed-child:" + owner.JobId, "claude", "native-lead");
        var store = new WakeStore(fixture.Database);
        var target = store.Register("claude:resumable", "claude", fixture.DatabasePath + ".gone.sock", "secret", "2147483647");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        Finish(fixture, target, "child");
        var mailbox = new ClaudeWakeMailbox();
        var time = DateTimeOffset.UtcNow;
        var logs = new List<string>();
        var coordinator = new WakeCoordinator(store, mailbox, logs.Add, () => time, TimeSpan.Zero,
            claudeGone: t => WakeCoordinator.ClaudeTargetGone(t, "linux"));
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Contains(logs, line => line.Contains("reason=no_relay"));
        time += TimeSpan.FromDays(4);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.True(store.IsCurrent(target));
        Assert.Equal(0, Assert.Single(store.Pending()).NotifiedSeq);

        // The same channel can reconnect without re-registering or changing generation.
        Assert.Null(mailbox.Take(target.Address, target.Secret, target.Home));
        time += TimeSpan.FromMinutes(11);
        var posting = coordinator.TickAsync(TestContext.Current.CancellationToken);
        var offer = Assert.IsType<ClaudeWakeNotice>(mailbox.Take(target.Address, target.Secret, target.Home));
        Assert.True(mailbox.Complete(offer.Id, target.Address, target.Secret, target.Home, posted: true));
        await posting;
        var notified = Assert.Single(store.Pending());
        Assert.Equal(notified.LatestSeq, notified.NotifiedSeq);
        Assert.True(store.IsCurrent(target));

        // Explicit closure ends resumability: a missing channel and dead PID may now be pruned.
        if (!completedOwner)
        {
            Assert.True(fixture.Store.Complete(new(run.Job.JobId, run.RunId, run.Generation, run.Correlation), "done"));
        }
        Assert.True(sessions.Close(lead.SessionId, lead.Workspace));
        time += TimeSpan.FromMinutes(11);
        Assert.Equal(target.Key, Assert.Single(store.PruneDead(time, _ => true)));
        Assert.False(store.IsCurrent(target));
    }

    [Theory]
    [InlineData("linux")]
    [InlineData("macos")]
    [InlineData("windows")]
    public void Claude_target_is_gone_only_when_its_owner_is_gone(string platform)
    {
        var self = Environment.ProcessId.ToString();
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".sock");
        var existing = Environment.ProcessPath!;
        Assert.True(WakeCoordinator.ClaudeTargetGone(new("k", 1, "claude", missing, "s", "2147483647"), platform));
        Assert.False(WakeCoordinator.ClaudeTargetGone(new("k", 1, "claude", missing, "s", self), platform));
        Assert.False(WakeCoordinator.ClaudeTargetGone(new("k", 1, "claude", existing, "s", self), platform));
        // Unix: a live socket file keeps the target; a legacy row without a pid goes with its socket.
        // Windows: pipes cannot be probed, so a row without a pid is never judged gone.
        Assert.Equal(platform == "windows", WakeCoordinator.ClaudeTargetGone(new("k", 1, "claude", existing, "s", "2147483647"), platform));
        Assert.Equal(platform != "windows", WakeCoordinator.ClaudeTargetGone(new("k", 1, "claude", missing, "", ""), platform));
        Assert.False(WakeCoordinator.ClaudeTargetGone(new("k", 1, "claude", missing, "s", self), "unsupported"));
    }

    [Fact]
    public async Task Rejected_post_logs_its_reason_once_per_target_and_reason()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("claude:norelay", "claude", fixture.DatabasePath, "secret", Environment.ProcessId.ToString());
        Finish(fixture, target, "one");
        var mailbox = new ClaudeWakeMailbox();
        var time = DateTimeOffset.UtcNow;
        var logs = new List<string>();
        var coordinator = new WakeCoordinator(store, new NativeWakePoster(fixture.DatabasePath + ".state", mailbox), logs.Add, () => time, TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            await coordinator.TickAsync(TestContext.Current.CancellationToken);
            time += TimeSpan.FromMinutes(5);
        }
        var rejected = Assert.Single(logs, line => line.Contains("wake post rejected:"));
        Assert.Contains("reason=no_relay", rejected);

        // A live relay that reports a failed delivery is a new reason, again logged once.
        using var stop = new CancellationTokenSource();
        var relay = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (mailbox.Take(target.Address, target.Secret, target.Home) is { } offer)
                {
                    mailbox.Complete(offer.Id, target.Address, target.Secret, target.Home, posted: false);
                }
                await Task.Delay(20);
            }
        }, TestContext.Current.CancellationToken);
        mailbox.Take(target.Address, target.Secret, target.Home);
        for (var i = 0; i < 3; i++)
        {
            await coordinator.TickAsync(TestContext.Current.CancellationToken);
            time += TimeSpan.FromMinutes(5);
        }
        await stop.CancelAsync();
        await relay;
        Assert.Equal(2, logs.Count(line => line.Contains("wake post rejected:")));
        Assert.Contains(logs, line => line.Contains("reason=relay_failed"));
    }

    [Fact]
    public async Task Legacy_lead_wake_is_rebound_to_a_live_bridge_for_external_messages_and_jobs()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/wake", "parent=1");
        var team = new ExternalTeam(new ExternalMemberStore(fixture.Database), wake);
        var legacy = wake.Register("claude:/tmp/123.sock", "claude", "/tmp/123.sock", "", "");
        sessions.BindWake(lead.SessionId, legacy.Key, legacy.Generation);
        var ticket = team.CreateTicket(lead.SessionId, lead.Workspace, "visitor", null).Ticket!;
        var member = team.Join(lead.SessionId, ticket.Token).Member!;
        Assert.True(team.Send(member.MemberToken, "reply").Ok);
        var job = fixture.Accept().Execute(new SubmitJobRequest("legacy-job", "work", null, false)
        { LeadSessionId = lead.SessionId, WakeKey = legacy.Key, WakeGeneration = legacy.Generation });
        Assert.True(job.Error is null, job.Error);
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(fixture.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done"));

        var target = new IpcRequest
        {
            Op = IpcProtocol.WakeRegister,
            WakeKey = "claude:hash",
            WakeKind = "claude",
            WakeAddress = legacy.Address,
            WakeSecret = "token",
            WakeHome = "123"
        };
        var oldStatus = wake.Status(lead.SessionId);
        Assert.False(oldStatus.Usable);
        Assert.Equal(JobsMcpBridge.WakeRepair.Register, JobsMcpBridge.RepairWake(oldStatus, target, legacy.Generation));
        var current = wake.Register(target.WakeKey!, target.WakeKind!, target.WakeAddress!, target.WakeSecret!, target.WakeHome!);
        sessions.BindWake(lead.SessionId, current.Key, current.Generation);
        Assert.Equal(current.Key, wake.Status(lead.SessionId).Key);
        Assert.Equal(JobsMcpBridge.WakeRepair.Keep, JobsMcpBridge.RepairWake(wake.Status(lead.SessionId), target, current.Generation));
        Assert.Equal(current.Key, Assert.Single(wake.PendingExternal()).Target.Key);
        Assert.Equal(current.Key, Assert.Single(wake.Pending()).Target.Key);
        var poster = new FakePoster();
        await new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero)
            .TickAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, poster.Attempts.Count);
        Assert.Contains(poster.Attempts, attempt => attempt.Notice.Contains("external message(s)"));
        Assert.Contains(poster.Attempts, attempt => attempt.Notice.Contains("job(s) finished"));
    }

    [Fact]
    public async Task Follow_up_acknowledges_the_completed_parent_so_it_does_not_renotify()
    {
        using var fixture = new JobFixture();
        var (endpoint, wake, lead) = FollowUpSetup(fixture);
        var parent = Submit(endpoint, lead, "p");
        var claim = fixture.Store.BeginNextAttempt()!;
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(fixture.Store.RecordSession(run, "sess"));
        Assert.True(fixture.Store.Complete(run, "done"));
        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);

        var followed = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobFollowUp,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = parent,
            Instruction = "next",
            IdempotencyKey = "f1"
        });
        Assert.True(followed.Ok, followed.Error);
        Assert.Empty(wake.Pending());
        var poster = new FakePoster();
        await new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero, renotify: TimeSpan.Zero)
            .TickAsync(TestContext.Current.CancellationToken);
        Assert.Empty(poster.Attempts);
    }

    [Fact]
    public void Reading_a_follow_up_acknowledges_a_parent_that_finished_after_it_was_queued()
    {
        using var fixture = new JobFixture();
        var (endpoint, wake, lead) = FollowUpSetup(fixture);
        var parent = Submit(endpoint, lead, "p");
        var claim = fixture.Store.BeginNextAttempt()!;
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(fixture.Store.RecordSession(run, "sess"));
        var followed = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobFollowUp,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = parent,
            Instruction = "next",
            IdempotencyKey = "f1",
            Defer = true
        });
        Assert.True(followed.Ok, followed.Error);
        Assert.Empty(wake.Pending());
        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobGet,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = followed.Job!.JobId
        }).Ok);
        Assert.True(fixture.Store.Complete(run, "done"));
        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);

        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobGet,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = followed.Job!.JobId
        }).Ok);
        Assert.Empty(wake.Pending());
    }

    [Fact]
    public void Refused_follow_up_does_not_acknowledge_the_parent()
    {
        using var fixture = new JobFixture();
        var (endpoint, wake, lead) = FollowUpSetup(fixture);
        var parent = Submit(endpoint, lead, "p");
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(fixture.Store.Complete(new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done"));
        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);

        var refused = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobFollowUp,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = parent,
            Instruction = "next",
            IdempotencyKey = "f1"
        });

        Assert.False(refused.Ok);
        Assert.Equal(JobErrors.ParentNotReady, refused.Error);
        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);
    }

    [Fact]
    public void Another_lead_denied_the_child_does_not_acknowledge_its_parent()
    {
        using var fixture = new JobFixture();
        var (endpoint, wake, lead) = FollowUpSetup(fixture);
        var parent = Submit(endpoint, lead, "p");
        var claim = fixture.Store.BeginNextAttempt()!;
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Assert.True(fixture.Store.RecordSession(run, "sess"));
        var followed = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobFollowUp,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = parent,
            Instruction = "next",
            IdempotencyKey = "f1",
            Defer = true
        });
        Assert.True(followed.Ok, followed.Error);
        Assert.True(fixture.Store.Complete(run, "done"));
        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);

        var other = new LeadSessionStore(fixture.Database).Start(lead.Workspace, "other=1");
        var target = wake.Status(lead.SessionId);
        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionBindWake,
            LeadSessionId = other.SessionId,
            Workspace = other.Workspace,
            WakeKey = target.Key,
            WakeGeneration = target.Generation
        }).Ok);
        Assert.Equal("owned_by_previous_session", endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobGet,
            LeadSessionId = other.SessionId,
            Workspace = other.Workspace,
            JobId = followed.Job!.JobId
        }).Error);
        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);
    }

    static (JobsEndpoint Endpoint, WakeStore Wake, LeadSessionInfo Lead) FollowUpSetup(JobFixture fixture)
    {
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/wake-followup", "parent=1");
        var accept = fixture.Accept();
        var endpoint = new JobsEndpoint(accept, fixture.Get(), new FollowUpJob(fixture.Store, JobFixture.Operator, accept), fixture.List(),
            new StopJob(fixture.Store, JobFixture.Operator, _ => { }), new AgentTeamForge.DAL.Sqlite.DurabilityCheckpoints(null),
            () => { }, wake, jobStore: fixture.Store, sessions: sessions);
        var registration = wake.Register("codex:followup", "codex", "addr", "", "/tmp");
        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionBindWake,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            WakeKey = registration.Key,
            WakeGeneration = registration.Generation
        }).Ok);
        return (endpoint, wake, lead);
    }

    static string Submit(JobsEndpoint endpoint, LeadSessionInfo lead, string key)
    {
        var submitted = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobSubmit,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            Backend = "fake",
            IdempotencyKey = key,
            Instruction = key
        });
        Assert.True(submitted.Ok, submitted.Error);
        return submitted.Job!.JobId;
    }

    [Fact]
    public async Task Resume_preserves_read_jobs_and_get_stop_list_drain_unread_completions()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start(Path.GetFullPath("/workspace/wake-read"), "parent=1");
        var accept = fixture.Accept();
        var endpoint = new JobsEndpoint(accept, fixture.Get(), new FollowUpJob(fixture.Store, JobFixture.Operator, accept), fixture.List(),
            new StopJob(fixture.Store, JobFixture.Operator, _ => { }), new AgentTeamForge.DAL.Sqlite.DurabilityCheckpoints(null),
            () => { }, wake, jobStore: fixture.Store, sessions: sessions,
            stopAgent: new StopAgent(fixture.Store, JobFixture.Operator, new BackendCatalog()));

        IpcResponse Submit(string key) => endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobSubmit,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            Backend = "fake",
            IdempotencyKey = key,
            Instruction = key
        });

        void Complete(string jobId)
        {
            var claim = fixture.Store.BeginNextAttempt()!;
            Assert.Equal(jobId, claim.Job.JobId);
            Assert.True(fixture.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done"));
        }

        var beforeWake = Submit("before-wake");
        Assert.True(beforeWake.Ok, beforeWake.Error);
        Complete(beforeWake.Job!.JobId);

        var first = wake.Register("codex:before-restart", "codex", "old", "", "/tmp");
        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionBindWake,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            WakeKey = first.Key,
            WakeGeneration = first.Generation
        }).Ok);
        Assert.Empty(wake.Pending()); // A terminal job predating wake binding is already known history.

        var getBeforeResume = Submit("get-before-resume");
        var getAfterResume = Submit("get-after-resume");
        var stopAgent = Submit("stop-agent");
        var listJobs = Submit("list-jobs");
        foreach (var submitted in new[] { getBeforeResume, getAfterResume, stopAgent, listJobs })
        {
            Assert.True(submitted.Ok, submitted.Error);
            Complete(submitted.Job!.JobId);
        }
        Assert.Equal(4, Assert.Single(wake.Pending()).Unread);

        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobGet,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = getBeforeResume.Job!.JobId
        }).Ok);
        Assert.Equal(3, Assert.Single(wake.Pending()).Unread);

        var resumed = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionResume,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            BindingKey = "parent=restart"
        });
        Assert.True(resumed.Ok, resumed.Error);
        var current = wake.Register("codex:after-restart", "codex", "new", "", "/tmp");
        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionBindWake,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            WakeKey = current.Key,
            WakeGeneration = current.Generation
        }).Ok);
        Assert.Equal(3, Assert.Single(wake.Pending()).Unread); // Resume must not resurrect the read job.

        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobGet,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = getAfterResume.Job!.JobId
        }).Ok);
        Assert.Equal(2, Assert.Single(wake.Pending()).Unread);

        var stopped = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobStopAgent,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = stopAgent.Job!.JobId
        });
        Assert.True(stopped.Ok, stopped.Error);
        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);

        var refused = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobStopAgent,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = "job_missing"
        });
        Assert.False(refused.Ok);
        Assert.False(string.IsNullOrEmpty(refused.ErrorDetail));

        var listed = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobList,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace
        });
        Assert.True(listed.Ok, listed.Error);
        Assert.Contains(listed.Page!.Jobs, job => job.JobId == listJobs.Job!.JobId);
        Assert.Empty(wake.Pending());

        var newJob = Submit("after-read");
        Assert.True(newJob.Ok, newJob.Error);
        Complete(newJob.Job!.JobId);
        var poster = new FakePoster();
        await new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero)
            .TickAsync(TestContext.Current.CancellationToken);
        Assert.Contains("1 job(s)", Assert.Single(poster.Attempts).Notice);
    }

    [Fact]
    public async Task Lead_message_reads_drain_the_external_wake_counter_with_and_without_from_agent_and_since_seq()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/wake-messages", "parent=1");
        var team = new ExternalTeam(new ExternalMemberStore(fixture.Database), wake);
        var accept = fixture.Accept();
        var endpoint = new JobsEndpoint(accept, fixture.Get(), new FollowUpJob(fixture.Store, JobFixture.Operator, accept), fixture.List(),
            new StopJob(fixture.Store, JobFixture.Operator, _ => { }), new AgentTeamForge.DAL.Sqlite.DurabilityCheckpoints(null),
            () => { }, wake, jobStore: fixture.Store, sessions: sessions, external: team);
        var target = wake.Register("codex:messages", "codex", "addr", "", "/tmp");
        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionBindWake,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            WakeKey = target.Key,
            WakeGeneration = target.Generation
        }).Ok);
        string Member(string name) => team.Join(lead.SessionId,
            team.CreateTicket(lead.SessionId, lead.Workspace, name, null).Ticket!.Token).Member!.MemberToken;
        var a = Member("a");
        var b = Member("b");
        IpcResponse Read(string? fromAgent = null, long? sinceSeq = null, int? limit = null) => endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.ExternalLeadRead,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            FromAgent = fromAgent,
            SinceSeq = sinceSeq,
            Limit = limit
        });
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero);

        Assert.True(team.Send(a, "a1").Ok);
        Assert.True(team.Send(b, "b1").Ok);
        Assert.True(team.Send(a, "a2").Ok);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Contains("3 external message(s)", Assert.Single(poster.Attempts).Notice);

        // A full read reports what is still unread after it, and the wake has nothing left to announce.
        var full = Read(limit: 10000);
        Assert.True(full.Ok, full.Error);
        Assert.Equal(3, full.Messages!.Count);
        Assert.Equal(0, full.UnreadCount);
        Assert.False(full.HasMore);
        Assert.Empty(wake.PendingExternal());

        Assert.True(team.Send(a, "a3").Ok);
        Assert.True(team.Send(b, "b2").Ok);
        Assert.True(team.Send(a, "a4").Ok);
        var fromA = Read(fromAgent: "a", sinceSeq: 2);
        Assert.Equal(["a3", "a4"], fromA.Messages!.Select(m => m.Text));
        Assert.Equal(0, fromA.UnreadCount);
        Assert.Equal(1, Assert.Single(wake.PendingExternal()).Unread);

        // A global filter must leave messages it did not return unread and retrievable.
        var past = Read(sinceSeq: full.NextSeq + 3);
        Assert.True(past.Ok, past.Error);
        Assert.Empty(past.Messages!);
        Assert.Equal(0, past.UnreadCount);
        Assert.Equal(1, Assert.Single(wake.PendingExternal()).Unread);

        var remaining = Read();
        Assert.Equal("b2", Assert.Single(remaining.Messages!).Text);
        Assert.Equal(0, remaining.UnreadCount);
        Assert.Empty(wake.PendingExternal());

        Assert.True(team.Send(a, "a5").Ok);
        Assert.True(team.Send(a, "a6").Ok);
        Assert.True(team.Send(b, "b3").Ok);
        var later = Read(sinceSeq: past.NextSeq + 1, limit: 1);
        Assert.Equal("a6", Assert.Single(later.Messages!).Text);
        Assert.True(later.HasMore);
        Assert.Equal(2, Assert.Single(wake.PendingExternal()).Unread);
        Assert.Empty(Read(sinceSeq: later.NextSeq, limit: 0).Messages!);
        Assert.Equal(2, Assert.Single(wake.PendingExternal()).Unread);
        var earlier = Read(limit: 1);
        Assert.Equal("a5", Assert.Single(earlier.Messages!).Text);
        Assert.Equal(1, Assert.Single(wake.PendingExternal()).Unread);
        var last = Read(sinceSeq: later.NextSeq);
        Assert.Equal("b3", Assert.Single(last.Messages!).Text);
        Assert.Equal(0, last.UnreadCount);
        Assert.Empty(wake.PendingExternal());

        poster.Attempts.Clear();
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Empty(poster.Attempts);
        Assert.Equal(0, Read(limit: 0).UnreadCount);
    }

    [Fact]
    public async Task Lead_job_reads_drain_the_jobs_wake_counter_for_list_get_and_output()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/wake-jobs", "parent=1");
        var accept = fixture.Accept();
        var endpoint = new JobsEndpoint(accept, fixture.Get(), new FollowUpJob(fixture.Store, JobFixture.Operator, accept), fixture.List(),
            new StopJob(fixture.Store, JobFixture.Operator, _ => { }), new AgentTeamForge.DAL.Sqlite.DurabilityCheckpoints(null),
            () => { }, wake, logs: new JobLogs(Path.GetDirectoryName(fixture.DatabasePath)!), jobStore: fixture.Store, sessions: sessions);
        var target = wake.Register("codex:jobs", "codex", "addr", "", "/tmp");
        Assert.True(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionBindWake,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            WakeKey = target.Key,
            WakeGeneration = target.Generation
        }).Ok);
        string SubmitAndComplete(string key)
        {
            var jobId = Submit(endpoint, lead, key);
            var claim = fixture.Store.BeginNextAttempt()!;
            Assert.Equal(jobId, claim.Job.JobId);
            Assert.True(fixture.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done"));
            return jobId;
        }
        IpcResponse Call(string op, string? jobId = null, bool unread = false) => endpoint.Handle(new IpcRequest
        {
            Op = op,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            JobId = jobId,
            Unread = unread
        });
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero);

        var listed = SubmitAndComplete("listed");
        var got = SubmitAndComplete("got");
        var output = SubmitAndComplete("output");
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Contains("3 job(s)", Assert.Single(poster.Attempts).Notice);

        Assert.True(Call(IpcProtocol.JobOutput, output).Ok);
        Assert.Equal(2, Assert.Single(wake.Pending()).Unread);
        Assert.True(Call(IpcProtocol.JobGet, got).Ok);
        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);
        var unread = Call(IpcProtocol.JobList, unread: true);
        Assert.True(unread.Ok, unread.Error);
        Assert.Equal(listed, Assert.Single(unread.Page!.Jobs).JobId);
        Assert.Empty(wake.Pending());
        Assert.Empty(Call(IpcProtocol.JobList, unread: true).Page!.Jobs);

        poster.Attempts.Clear();
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Empty(poster.Attempts);
    }

    [Fact]
    public void Wake_repair_adopts_its_own_generation_and_never_takes_another_live_binding()
    {
        var mine = new IpcRequest { Op = IpcProtocol.WakeRegister, WakeKey = "claude:a", WakeKind = "claude", WakeAddress = "/tmp/a.sock" };
        static WakeRegistrationStatus Bound(string key, long generation, string address, bool usable = true) =>
            new(true, key, generation, "claude", address, usable);
        Assert.Equal(JobsMcpBridge.WakeRepair.Keep, JobsMcpBridge.RepairWake(Bound("claude:a", 3, "/tmp/a.sock"), mine, 3));
        Assert.Equal(JobsMcpBridge.WakeRepair.Adopt, JobsMcpBridge.RepairWake(Bound("claude:a", 4, "/tmp/a.sock"), mine, 3));
        // Another bridge resumed this session on its own channel: do not steal it back on every call.
        Assert.Equal(JobsMcpBridge.WakeRepair.Keep, JobsMcpBridge.RepairWake(Bound("claude:b", 1, "/tmp/b.sock"), mine, 3));
        // Our own channel under a legacy key, a dead registration or no binding is repaired.
        Assert.Equal(JobsMcpBridge.WakeRepair.Register, JobsMcpBridge.RepairWake(Bound("claude:/tmp/a.sock", 1, "/tmp/a.sock"), mine, 3));
        Assert.Equal(JobsMcpBridge.WakeRepair.Register, JobsMcpBridge.RepairWake(Bound("claude:b", 1, "/tmp/b.sock", usable: false), mine, 3));
        Assert.Equal(JobsMcpBridge.WakeRepair.Register, JobsMcpBridge.RepairWake(new(false, null, null, null, null), mine, 3));
    }

    [Fact]
    public void Jobs_follow_the_sessions_current_wake_binding_not_a_stale_bridge_generation()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/wake", "parent=1");
        var accept = fixture.Accept();
        var endpoint = new JobsEndpoint(accept, fixture.Get(), new FollowUpJob(fixture.Store, JobFixture.Operator, accept), fixture.List(),
            new StopJob(fixture.Store, JobFixture.Operator, _ => { }), new AgentTeamForge.DAL.Sqlite.DurabilityCheckpoints(null),
            () => { }, wake, jobStore: fixture.Store, sessions: sessions);
        var stale = wake.Register("claude:a", "claude", "/tmp/a.sock", "token", "123");
        var current = wake.Register("claude:a", "claude", "/tmp/a.sock", "token", "123");
        sessions.BindWake(lead.SessionId, current.Key, current.Generation);
        var submitted = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobSubmit,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            Backend = "fake",
            IdempotencyKey = "stale-wake",
            Instruction = "work",
            WakeKey = stale.Key,
            WakeGeneration = stale.Generation
        });
        Assert.True(submitted.Ok, submitted.Error);
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(fixture.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done"));
        Assert.Equal(current.Key, Assert.Single(wake.Pending()).Target.Key);
    }

    [Fact]
    public async Task Re_registration_replaces_generation_and_catches_up_unread()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var old = store.Register("codex:test", "codex", "old", "", "/tmp");
        var jobId = Finish(fixture, old, "one");
        var current = store.Register(old.Key, "codex", "new", "", "/tmp");
        Assert.Equal(old.Generation + 1, current.Generation);
        Assert.False(store.MarkNotified(new(old, 1, 1, 0, null, false), DateTimeOffset.UtcNow));
        var time = DateTimeOffset.UtcNow;
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(store, poster, _ => { }, () => time);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        time += TimeSpan.FromSeconds(2);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Equal(current, Assert.Single(poster.Attempts).Target);
        store.MarkRead(jobId, JobStatus.Completed, old.Key, old.Generation);
        Assert.Equal(1, store.Pending().Single().Unread);
        store.MarkRead(jobId, JobStatus.Completed, current.Key, current.Generation);
        Assert.Empty(store.Pending());
    }

    [Fact]
    public async Task Clear_waits_for_delayed_post_then_tombstones_and_rebinds_unread_after_restart()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/wake", "parent=1");
        var first = wake.Register("codex:first", "codex", "first", "", "/tmp");
        sessions.BindWake(lead.SessionId, first.Key, first.Generation);
        var accepted = fixture.Accept().Execute(new SubmitJobRequest("one", "secret result", null, false)
        { LeadSessionId = lead.SessionId, WakeKey = first.Key, WakeGeneration = first.Generation });
        var claim = fixture.Store.BeginNextAttempt()!;
        fixture.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done");
        var poster = new DelayedPoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero);
        var posting = coordinator.TickAsync(TestContext.Current.CancellationToken);
        await poster.Started.Task;
        var clearing = Task.Run(() =>
        {
            using var gate = WakeRoutingGate.Enter();
            return wake.ClearLead(lead.SessionId, first.Key, first.Generation);
        });
        Assert.False(clearing.IsCompleted);
        poster.Release.SetResult();
        await posting;
        Assert.True(await clearing);
        Assert.False(wake.IsCurrent(first));
        Assert.Empty(wake.Pending());
        var reopened = AgentTeamForge.DAL.Sqlite.JobDatabase.Open(fixture.Database.Path, TimeSpan.FromSeconds(2));
        var restartedWake = new WakeStore(reopened);
        var restartedSessions = new LeadSessionStore(reopened);
        var second = restartedWake.Register("codex:second", "codex", "second", "", "/tmp");
        restartedSessions.BindWake(lead.SessionId, second.Key, second.Generation);
        Assert.Equal(second.Key, Assert.Single(restartedWake.Pending()).Target.Key);
        Assert.Equal(accepted.Job!.JobId, claim.Job.JobId);
    }

    [Fact]
    public void Codex_queue_requires_submission_id_even_on_successful_exit()
    {
        Assert.False(CodexQueueWake.HasSubmissionId(""));
        Assert.False(CodexQueueWake.HasSubmissionId("{\"status\":\"ok\"}"));
        Assert.True(CodexQueueWake.HasSubmissionId("{\"submission_id\":\"queued-123\"}"));
        // Verbatim codex-cli 0.157.1 stdout.
        const string real = "Queued message 01a0e232-13f4-7e00-9ca4-31d3154ede83 for thread 01a0e231-f050-7442-9454-9252aad0242f.\n";
        Assert.True(CodexQueueWake.HasSubmissionId(real, "01a0e231-f050-7442-9454-9252aad0242f"));
        Assert.False(CodexQueueWake.HasSubmissionId(real, "11111111-1111-4111-8111-111111111111"));
    }

    [Fact]
    public async Task Replacement_during_delayed_post_queues_only_on_the_new_target_after_return()
    {
        using var fixture = new JobFixture();
        var wake = new WakeStore(fixture.Database);
        var old = wake.Register("codex:old", "codex", "old", "", "/tmp");
        Finish(fixture, old, "one");
        var delayed = new DelayedPoster();
        var posting = new WakeCoordinator(wake, delayed, _ => { }, coalesce: TimeSpan.Zero)
            .TickAsync(TestContext.Current.CancellationToken);
        await delayed.Started.Task;
        var replacing = Task.Run(() =>
        {
            using var gate = WakeRoutingGate.Enter();
            return wake.Register(old.Key, "codex", "new", "", "/tmp");
        });
        Assert.False(replacing.IsCompleted);
        delayed.Release.SetResult();
        await posting;
        var current = await replacing;
        Assert.False(wake.IsCurrent(old));
        var notices = new FakePoster();
        await new WakeCoordinator(wake, notices, _ => { }, coalesce: TimeSpan.Zero)
            .TickAsync(TestContext.Current.CancellationToken);
        Assert.Equal(current, Assert.Single(notices.Attempts).Target);
    }

    [Fact]
    public async Task Run_stops_quietly_when_cancelled_during_a_post()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("codex:test", "codex", "thread", "", "/tmp");
        Finish(fixture, target, "one");
        using var cts = new CancellationTokenSource();
        var poster = new FakePoster((_, _) =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var coordinator = new WakeCoordinator(store, poster, _ => { }, coalesce: TimeSpan.Zero);
        await coordinator.RunAsync(cts.Token);
        Assert.Single(poster.Attempts);
    }

    [Fact]
    public void Unread_counts_jobs_not_terminal_events()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("codex:test", "codex", "thread", "", "/tmp");
        var jobId = Finish(fixture, target, "one");
        using (var connection = fixture.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'needs_reconciliation', 'now')";
            command.Parameters.AddWithValue("$id", jobId);
            command.ExecuteNonQuery();
        }

        Assert.Equal(1, store.Pending().Single().Unread);
    }

    [Fact]
    public async Task Codex_adapter_checks_thread_before_queuing()
    {
        var verified = false;
        var queued = false;
        var target = new WakeRegistration("codex:test", 1, "codex", "thread", "", "/tmp");
        var adapter = new CodexQueueWake(_ => verified, (_, _, _) => { queued = true; return Task.FromResult(true); });
        Assert.False(await adapter.PostAsync(target, "notice", CancellationToken.None));
        Assert.False(queued);
        verified = true;
        Assert.True(await adapter.PostAsync(target, "notice", CancellationToken.None));
        Assert.True(queued);
    }

    [Fact]
    public void Explicit_codex_registration_requires_a_verified_thread()
    {
        using var dir = new TempStateDir();
        var thread = Guid.NewGuid().ToString("D");
        var sessions = dir.File("sessions");
        Directory.CreateDirectory(sessions);
        File.WriteAllText(Path.Combine(sessions, $"rollout-2026-09-26-{thread}.jsonl"), "");

        var request = HostSessionWake.ForCodexThread(thread, dir.Path);
        Assert.NotNull(request);
        Assert.Equal("codex:" + thread, request.WakeKey);
        Assert.Equal(thread, request.WakeAddress);
        Assert.Null(HostSessionWake.ForCodexThread(Guid.NewGuid().ToString("D"), dir.Path));
        Assert.Null(HostSessionWake.ForCodexThread(thread.ToUpperInvariant(), dir.Path));
        Assert.Null(HostSessionWake.ForCodexThread(thread, "relative-home"));
    }

    [Fact]
    public void Codex_home_comes_from_the_host_process_environment()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var dir = new TempStateDir();
        var proc = dir.File("proc");
        var host = Path.Combine(proc, "123");
        Directory.CreateDirectory(host);
        var environ = Path.Combine(host, "environ");
        File.WriteAllBytes(environ, Encoding.UTF8.GetBytes("HOME=/trusted\0CODEX_HOME=/trusted/custom\0"));
        Assert.Equal("/trusted/custom", HostSessionWake.CodexHome(123, proc));
        File.WriteAllBytes(environ, Encoding.UTF8.GetBytes("HOME=/trusted\0"));
        Assert.Equal("/trusted/.codex", HostSessionWake.CodexHome(123, proc));
        File.Delete(environ);
        Assert.Null(HostSessionWake.CodexHome(123, proc));
    }

    [Fact]
    public async Task Claude_adapter_posts_two_notice_only_json_lines_to_fake_socket()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var dir = new TempStateDir();
        var path = dir.File("claude.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var accepted = listener.AcceptAsync(TestContext.Current.CancellationToken);
        var target = new WakeRegistration("claude:test", 1, "claude", path, "token", "");
        var poster = new ClaudeChannelWake();
        Assert.True(await poster.PostAsync(target, "call job_get", TestContext.Current.CancellationToken));
        using var client = await accepted;
        using var stream = new NetworkStream(client, ownsSocket: false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        Assert.Equal("{\"type\":\"auth\",\"token\":\"token\"}", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
        Assert.Contains("call job_get", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pi_adapter_writes_private_notice_for_extension()
    {
        using var dir = new TempStateDir();
        var path = dir.File("pi-wake-123.jsonl");
        var target = new WakeRegistration("pi:123", 2, "pi", path, "", "");
        var poster = new PiExtensionWake(dir.Path);
        Assert.True(await poster.PostAsync(target, "call job_get", TestContext.Current.CancellationToken));
        Assert.Contains("call job_get", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }
    static (WakeStore Wake, LeadSessionStore Sessions, string LeadId, WakeRegistration Target) LeadWithWake(JobFixture fixture, string name)
    {
        var wake = new WakeStore(fixture.Database);
        var sessions = new LeadSessionStore(fixture.Database);
        var lead = sessions.Start("/workspace/" + name, "parent=1");
        var target = wake.Register("codex:" + name, "codex", "thread", "", "/tmp");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);
        return (wake, sessions, lead.SessionId, target);
    }

    static (string JobId, RunRef Run) LeadJob(JobFixture fixture, string leadId, WakeRegistration target, string key)
    {
        var job = fixture.Accept().Execute(new SubmitJobRequest(key, "work", null, false)
        { LeadSessionId = leadId, WakeKey = target.Key, WakeGeneration = target.Generation }).Job!;
        var claim = fixture.Store.BeginNextAttempt()!;
        return (job.JobId, new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation));
    }

    [Fact]
    public void Read_while_wake_is_cleared_survives_reregistration()
    {
        using var fixture = new JobFixture();
        var (wake, sessions, leadId, target) = LeadWithWake(fixture, "cleared");
        var (jobId, run) = LeadJob(fixture, leadId, target, "cleared");
        Assert.True(fixture.Store.Complete(run, "done"));
        Assert.True(wake.ClearLead(leadId, target.Key, target.Generation));

        wake.MarkReadForLead(jobId, JobStatus.Completed, null, leadId);
        var again = wake.Register(target.Key, "codex", "thread", "", "/tmp");
        sessions.BindWake(leadId, again.Key, again.Generation);

        Assert.Empty(wake.Pending());
    }

    [Fact]
    public async Task New_completion_wakes_after_coalesce_while_an_older_job_is_unread()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("codex:new", "codex", "thread", "", "/tmp");
        Finish(fixture, target, "old");
        var time = DateTimeOffset.UtcNow;
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(store, poster, _ => { }, () => time, TimeSpan.Zero);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);

        Finish(fixture, target, "new");
        time += TimeSpan.FromSeconds(1);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, poster.Attempts.Count);
        Assert.Contains("2 job(s)", poster.Attempts[1].Notice);
    }

    static void AssertListsUnread(string notice)
    {
        Assert.Contains("mcp__agentteamforge__list_jobs", notice);
        Assert.Contains("unread=true", notice);
        Assert.Contains("get_job", notice);
    }

    static void AssertListsStuck(string notice)
    {
        AssertListsUnread(notice);
        Assert.Contains($"status={JobStatus.NeedsReconciliation}", notice);
    }

    static void AssertReminder(string notice)
    {
        Assert.Contains("Reminder", notice);
        Assert.Contains("nothing new", notice);
    }

    static string End(JobFixture fixture, WakeRegistration target, string key, string status, string reason = "backend_eof")
    {
        Assert.Equal("accepted", fixture.Accept().Execute(new SubmitJobRequest(key, "secret result", null, false)
        { WakeKey = target.Key, WakeGeneration = target.Generation }).Outcome);
        var claim = fixture.Store.BeginNextAttempt()!;
        Assert.True(fixture.Store.EndUnsuccessfully(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), status, reason));
        return claim.Job.JobId;
    }

    sealed class NoticeLead : IDisposable
    {
        public readonly JobFixture Fixture = new();
        public readonly FakePoster Poster;
        public readonly WakeStore Wake;
        public WakeRegistration Target;
        public WakeCoordinator Coordinator;
        public DateTimeOffset Time = DateTimeOffset.UtcNow;
        public bool Accept = true;

        public NoticeLead()
        {
            Poster = new FakePoster((_, _) => Accept);
            Wake = new WakeStore(Fixture.Database);
            Target = Register();
            Coordinator = NewCoordinator();
        }

        public WakeRegistration Register() => Wake.Register("codex:notice", "codex", "thread", "", "/tmp");
        public WakeCoordinator NewCoordinator() => new(Wake, Poster, _ => { }, () => Time, TimeSpan.Zero, claudeGone: _ => false);

        public async Task<string> Tick(TimeSpan after = default)
        {
            Time += after;
            var before = Poster.Attempts.Count;
            await Coordinator.TickAsync(TestContext.Current.CancellationToken);
            Assert.Equal(before + 1, Poster.Attempts.Count);
            return Poster.Attempts[^1].Notice;
        }

        public void Dispose() => Fixture.Dispose();
    }

    [Fact]
    public async Task Notice_counts_finished_and_stuck_jobs_separately()
    {
        using var lead = new NoticeLead();
        var done = Enumerable.Range(0, 6).Select(i => Finish(lead.Fixture, lead.Target, "done" + i)).ToArray();
        End(lead.Fixture, lead.Target, "stuck", JobStatus.NeedsReconciliation);
        using (var connection = lead.Fixture.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            // A second ended event of one job, so the join repeats the job.
            command.CommandText = "INSERT INTO events (job_id, kind, created_at) SELECT job_id, kind, created_at FROM events WHERE job_id=$job AND kind='completed'";
            command.Parameters.AddWithValue("$job", done[0]);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var revision = Assert.Single(lead.Wake.Pending()).LatestSeq;

        var notice = await lead.Tick();

        Assert.Contains("6 job(s) finished", notice);
        Assert.Contains("1 job(s) need action", notice);
        Assert.Matches($@"revision {revision}\b", notice);
        AssertListsStuck(notice);
        Assert.DoesNotContain("secret result", notice);
    }

    [Fact]
    public async Task Notice_with_only_finished_jobs_does_not_mention_action()
    {
        using var lead = new NoticeLead();
        Finish(lead.Fixture, lead.Target, "completed");
        End(lead.Fixture, lead.Target, "failed", JobStatus.Failed);
        var cancelled = lead.Fixture.Accept().Execute(new SubmitJobRequest("cancelled", "work", null, false)
        { WakeKey = lead.Target.Key, WakeGeneration = lead.Target.Generation }).Job!;
        lead.Fixture.Store.BeginNextAttempt();
        lead.Fixture.Store.CancelOwned(cancelled.JobId, "stopped");

        var notice = await lead.Tick();

        Assert.Contains("3 job(s) finished", notice);
        Assert.DoesNotContain("need action", notice);
        Assert.DoesNotContain("needs_reconciliation", notice);
    }

    [Fact]
    public async Task Repeated_notice_without_a_new_ended_job_is_a_reminder()
    {
        using var lead = new NoticeLead();
        Finish(lead.Fixture, lead.Target, "one");

        Assert.DoesNotContain("Reminder", await lead.Tick());
        var reminder = await lead.Tick(TimeSpan.FromMinutes(5));
        AssertReminder(reminder);
        Assert.Contains("1 job(s) finished", reminder);
        lead.Coordinator = lead.NewCoordinator();
        AssertReminder(await lead.Tick(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Notice_after_a_new_ended_job_is_not_a_reminder()
    {
        using var lead = new NoticeLead();
        Finish(lead.Fixture, lead.Target, "one");
        await lead.Tick();

        Finish(lead.Fixture, lead.Target, "two");
        var notice = await lead.Tick();
        Assert.Contains("2 job(s) finished", notice);
        Assert.DoesNotContain("Reminder", notice);

        var read = Finish(lead.Fixture, lead.Target, "read");
        lead.Wake.MarkRead(read, JobStatus.Completed, lead.Target.Key, lead.Target.Generation);
        var reminder = await lead.Tick(TimeSpan.FromMinutes(5));
        AssertReminder(reminder);
        Assert.Contains("2 job(s) finished", reminder);
    }

    [Fact]
    public async Task Notice_with_only_stuck_jobs_says_how_to_list_them()
    {
        using var lead = new NoticeLead();
        End(lead.Fixture, lead.Target, "stuck", JobStatus.NeedsReconciliation);

        var notice = await lead.Tick();

        Assert.Contains("1 job(s) need action", notice);
        AssertListsStuck(notice);
        Assert.DoesNotContain("job(s) finished", notice);
        // Only the filtered listing is offered.
        Assert.Single(Regex.Matches(notice, "list_jobs"));
    }

    [Fact]
    public async Task No_reminder_after_every_job_is_read_with_get_job()
    {
        using var fixture = new JobFixture();
        var (endpoint, wake, lead) = FollowUpSetup(fixture);
        var ids = new[] { Submit(endpoint, lead, "one"), Submit(endpoint, lead, "two") };
        for (var i = 0; i < ids.Length; i++)
        {
            var claim = fixture.Store.BeginNextAttempt()!;
            Assert.True(fixture.Store.Complete(new(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation), "done"));
        }
        var time = DateTimeOffset.UtcNow;
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(wake, poster, _ => { }, () => time, TimeSpan.Zero, claudeGone: _ => false);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);

        foreach (var id in ids)
        {
            Assert.True(endpoint.Handle(new IpcRequest
            { Op = IpcProtocol.JobGet, JobId = id, LeadSessionId = lead.SessionId, Workspace = lead.Workspace }).Ok);
        }
        time += TimeSpan.FromMinutes(5);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);

        Assert.Single(poster.Attempts);
    }

    [Fact]
    public async Task Listing_from_the_notice_shows_only_the_stuck_job()
    {
        using var fixture = new JobFixture();
        var (endpoint, wake, lead) = FollowUpSetup(fixture);
        Submit(endpoint, lead, "one");
        Submit(endpoint, lead, "two");
        var stuck = Submit(endpoint, lead, "stuck");
        for (var i = 0; i < 3; i++)
        {
            var claim = fixture.Store.BeginNextAttempt()!;
            var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
            Assert.True(claim.Job.JobId == stuck
                ? fixture.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "backend_eof")
                : fixture.Store.Complete(run, "done"));
        }
        var poster = new FakePoster();
        await new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero, claudeGone: _ => false)
            .TickAsync(TestContext.Current.CancellationToken);
        AssertListsStuck(Assert.Single(poster.Attempts).Notice);

        var listed = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobList,
            LeadSessionId = lead.SessionId,
            Workspace = lead.Workspace,
            Status = JobStatus.NeedsReconciliation,
            Unread = true
        });

        Assert.True(listed.Ok, listed.Error);
        Assert.Equal(stuck, Assert.Single(listed.Page!.Jobs).JobId);
        var remaining = Assert.Single(wake.Pending());
        Assert.Equal((2, 0), (remaining.Unread, remaining.NeedsAction));
    }

    [Fact]
    public async Task Undelivered_notice_is_resent_with_current_counts_and_no_reminder_label()
    {
        using var lead = new NoticeLead();
        Finish(lead.Fixture, lead.Target, "one");
        lead.Accept = false;
        await lead.Tick();
        Finish(lead.Fixture, lead.Target, "two");
        lead.Accept = true;

        var retry = await lead.Tick(TimeSpan.FromSeconds(3));

        Assert.Contains("2 job(s) finished", retry);
        Assert.DoesNotContain("Reminder", retry);

        // Two single jobs must not give the same text, or Claude Code drops the second one.
        using var other = new NoticeLead();
        var read = Finish(other.Fixture, other.Target, "one");
        var one = await other.Tick();
        other.Wake.MarkRead(read, JobStatus.Completed, other.Target.Key, other.Target.Generation);
        Finish(other.Fixture, other.Target, "two");
        Assert.NotEqual(one, await other.Tick());
    }

    [Fact]
    public async Task Policy_blocked_jobs_stay_in_the_finished_count()
    {
        using var lead = new NoticeLead();
        End(lead.Fixture, lead.Target, "p1", JobStatus.Failed, "provider_policy_block");
        End(lead.Fixture, lead.Target, "p2", JobStatus.Failed, "provider_policy_block");
        End(lead.Fixture, lead.Target, "other", JobStatus.Failed);

        var notice = await lead.Tick();

        Assert.Contains("3 job(s) finished", notice);
        Assert.Contains("2 of the finished job(s) stopped with provider_policy_block", notice);
        Assert.DoesNotContain("need action", notice);
    }

    [Fact]
    public async Task First_notice_to_a_new_registration_is_not_a_reminder()
    {
        using var lead = new NoticeLead();
        Finish(lead.Fixture, lead.Target, "one");
        await lead.Tick();
        lead.Target = lead.Register();

        var notice = await lead.Tick();

        Assert.Contains("1 job(s) finished", notice);
        Assert.DoesNotContain("Reminder", notice);
    }

    [Fact]
    public async Task Renotify_backs_off_for_an_unchanged_unread_set()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("codex:backoff", "codex", "thread", "", "/tmp");
        Finish(fixture, target, "one");
        var time = DateTimeOffset.UtcNow;
        var poster = new FakePoster();
        var coordinator = new WakeCoordinator(store, poster, _ => { }, () => time, TimeSpan.Zero);
        async Task Tick(TimeSpan advance)
        {
            time += advance;
            await coordinator.TickAsync(TestContext.Current.CancellationToken);
        }

        await Tick(TimeSpan.Zero);
        Assert.Single(poster.Attempts);
        await Tick(TimeSpan.FromMinutes(5));
        Assert.Equal(2, poster.Attempts.Count);
        await Tick(TimeSpan.FromMinutes(5)); // next reminder is due after 10 minutes
        Assert.Equal(2, poster.Attempts.Count);
        await Tick(TimeSpan.FromMinutes(5));
        Assert.Equal(3, poster.Attempts.Count);
    }

    sealed class ExternalLead
    {
        public DateTimeOffset Time = DateTimeOffset.UtcNow;
        public bool Accept = true;
        public readonly FakePoster Poster;
        public WakeStore Wake;
        public readonly ExternalTeam Team;
        public readonly LeadSessionInfo Lead;
        readonly JobFixture fixture;
        readonly string token;
        WakeCoordinator coordinator;

        public ExternalLead(JobFixture fixture, string kind = "codex")
        {
            this.fixture = fixture;
            Poster = new FakePoster((_, _) => Accept);
            Wake = new WakeStore(fixture.Database);
            var sessions = new LeadSessionStore(fixture.Database);
            Lead = sessions.Start("/workspace/codex-held", "codex-held-lead");
            var target = Wake.Register(kind + ":held", kind, "thread", "", "/tmp");
            sessions.BindWake(Lead.SessionId, target.Key, target.Generation);
            Team = new ExternalTeam(new ExternalMemberStore(fixture.Database), Wake, () => Time);
            token = Team.Join(Lead.SessionId, Team.CreateTicket(Lead.SessionId, Lead.Workspace, "worker", null).Ticket!.Token).Member!.MemberToken;
            coordinator = new WakeCoordinator(Wake, Poster, _ => { }, () => Time, TimeSpan.Zero);
        }

        public Task Send(string text, TimeSpan after = default)
        {
            Time += after;
            Commit(text);
            return Tick();
        }

        public void Commit(string text) => Assert.True(Team.Send(token, text).Ok);

        public void Restart()
        {
            Wake = new WakeStore(fixture.Database);
            coordinator = new WakeCoordinator(Wake, Poster, _ => { }, () => Time, TimeSpan.Zero);
        }

        public Task Tick(TimeSpan after = default)
        {
            Time += after;
            return coordinator.TickAsync(TestContext.Current.CancellationToken);
        }

        public void Read(int limit) => Team.ReadLead(Lead.SessionId, Lead.Workspace, null, limit);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task External_notice_is_held_while_nothing_is_read_and_rearms_after_a_read(string kind)
    {
        using var fixture = new JobFixture();
        var lead = new ExternalLead(fixture, kind);
        await lead.Send("one");
        foreach (var text in new[] { "two", "three", "four" }) { await lead.Send(text, TimeSpan.FromMinutes(1)); }
        Assert.Single(lead.Poster.Attempts);

        lead.Read(50);
        await lead.Send("five");
        Assert.Equal(2, lead.Poster.Attempts.Count);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task External_notice_is_dropped_when_a_read_lands_between_scan_and_post(string kind)
    {
        using var fixture = new JobFixture();
        var lead = new ExternalLead(fixture, kind);
        lead.Commit("one");
        Task ticking;
        using (WakeRoutingGate.Enter())
        {
            ticking = lead.Tick();
            lead.Read(50);
        }
        await ticking;
        Assert.Empty(lead.Poster.Attempts);

        // The dropped notice did not count as a post, so the next message still wakes the lead.
        await lead.Send("two");
        Assert.Contains("1 external message(s)", Assert.Single(lead.Poster.Attempts).Notice);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task Held_reminder_is_dropped_when_a_read_lands_before_the_post_and_the_next_message_wakes(string kind)
    {
        using var fixture = new JobFixture();
        var lead = new ExternalLead(fixture, kind);
        await lead.Send("one");
        await lead.Send("two", TimeSpan.FromMinutes(1));
        Assert.Single(lead.Poster.Attempts);

        Task ticking;
        using (WakeRoutingGate.Enter())
        {
            ticking = lead.Tick(TimeSpan.FromMinutes(5)); // the reminder is due
            lead.Read(50);
        }
        await ticking;
        Assert.Single(lead.Poster.Attempts);

        // No empty tick in between: the held state from the dropped reminder must not hold the new message.
        await lead.Send("three");
        Assert.Equal(2, lead.Poster.Attempts.Count);
        Assert.Contains("1 external message(s)", lead.Poster.Attempts[^1].Notice);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task External_hold_survives_a_daemon_restart_and_reminds_when_due(string kind)
    {
        using var fixture = new JobFixture();
        var lead = new ExternalLead(fixture, kind);
        await lead.Send("A");
        await lead.Send("B", TimeSpan.FromMinutes(1));
        Assert.Single(lead.Poster.Attempts);

        // A new store and coordinator, as after a daemon restart; the target is not registered again.
        lead.Restart();
        await lead.Tick(TimeSpan.FromMinutes(1));
        Assert.Single(lead.Poster.Attempts);

        await lead.Tick(TimeSpan.FromMinutes(3)); // five minutes after the post
        Assert.Equal(2, lead.Poster.Attempts.Count);
        Assert.Contains("2 external message(s)", lead.Poster.Attempts[^1].Notice);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task Rejected_external_notice_is_not_held_and_retries_until_accepted(string kind)
    {
        using var fixture = new JobFixture();
        var lead = new ExternalLead(fixture, kind) { Accept = false };
        await lead.Send("one");
        await lead.Send("two", TimeSpan.FromSeconds(20));
        Assert.Equal(2, lead.Poster.Attempts.Count);

        // No post succeeded yet, so nothing is queued in the session and the retry must not be held.
        lead.Accept = true;
        await lead.Tick(TimeSpan.FromMinutes(1));
        Assert.Equal(3, lead.Poster.Attempts.Count);
        var pending = Assert.Single(lead.Wake.PendingExternal());
        Assert.Equal(pending.LatestSeq, pending.NotifiedSeq);

        await lead.Send("three", TimeSpan.FromSeconds(20));
        Assert.Equal(3, lead.Poster.Attempts.Count);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task External_partial_read_counts_as_consumed(string kind)
    {
        using var fixture = new JobFixture();
        var lead = new ExternalLead(fixture, kind);
        await lead.Send("one");
        await lead.Send("two", TimeSpan.FromSeconds(10));
        await lead.Send("three", TimeSpan.FromSeconds(10));
        Assert.Single(lead.Poster.Attempts);

        lead.Read(1);
        await lead.Send("four", TimeSpan.FromSeconds(10));
        Assert.Equal(2, lead.Poster.Attempts.Count);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task Held_notice_reminds_on_the_doubling_cadence_with_the_latest_revision(string kind)
    {
        using var fixture = new JobFixture();
        var lead = new ExternalLead(fixture, kind);
        await lead.Send("one");
        for (var minute = 1; minute <= 16; minute++) { await lead.Send("more " + minute, TimeSpan.FromMinutes(1)); }
        // Posts at +0, +5 and +15 minutes (reminders double), not once per message.
        Assert.Equal(3, lead.Poster.Attempts.Count);
        var latest = Assert.Single(lead.Wake.PendingExternal()).LatestSeq;
        Assert.Contains($"inbox revision {latest - 1}", lead.Poster.Attempts[^1].Notice);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task Held_to_unheld_after_failed_reminders_wakes_without_waiting_for_backoff(string kind)
    {
        using var fixture = new JobFixture();
        var lead = new ExternalLead(fixture, kind);
        await lead.Send("A");
        await lead.Send("B", TimeSpan.FromMinutes(1));
        lead.Accept = false;
        for (var i = 0; i < 12; i++) { await lead.Tick(TimeSpan.FromMinutes(1)); }
        var failed = lead.Poster.Attempts.Count;
        Assert.True(failed > 1);

        lead.Accept = true;
        lead.Read(1); // reads A only; B stays unread and unannounced
        await lead.Tick();
        Assert.Equal(failed + 1, lead.Poster.Attempts.Count);
    }

    [Fact]
    public async Task Job_read_while_needs_reconciliation_wakes_again_when_it_completes()
    {
        using var fixture = new JobFixture();
        var (wake, _, leadId, target) = LeadWithWake(fixture, "rearm");
        var (jobId, run) = LeadJob(fixture, leadId, target, "rearm");
        Assert.True(fixture.Store.RecordSession(run, "native"));
        fixture.Store.RecordStartup(run, "submitted");
        Assert.Equal([jobId], fixture.Store.QuarantineUncertainAttempts());
        var observed = fixture.Store.GetJob(jobId)!;
        wake.MarkReadForLead(jobId, observed.Status, observed.Revision, leadId);
        Assert.Empty(wake.Pending());

        Assert.True(fixture.Store.ReattachQuarantined(run));
        Assert.True(fixture.Store.Complete(run, "done"));
        // The lead observed needs_reconciliation before the completion; that stale read must not consume it.
        wake.MarkReadForLead(jobId, observed.Status, observed.Revision, leadId);
        wake.MarkReadForLead(jobId, JobStatus.Completed, observed.Revision, leadId);
        Assert.Equal(1, Assert.Single(wake.Pending()).Unread);

        var poster = new FakePoster();
        await new WakeCoordinator(wake, poster, _ => { }, coalesce: TimeSpan.Zero).TickAsync(TestContext.Current.CancellationToken);
        Assert.Single(poster.Attempts);
    }

    [Fact]
    public void List_jobs_unread_returns_only_unread_finished_jobs_regardless_of_since()
    {
        using var fixture = new JobFixture();
        var (wake, _, leadId, target) = LeadWithWake(fixture, "unread");
        var (readId, readRun) = LeadJob(fixture, leadId, target, "read");
        Assert.True(fixture.Store.Complete(readRun, "done"));
        var (unreadId, unreadRun) = LeadJob(fixture, leadId, target, "unread");
        Assert.True(fixture.Store.Complete(unreadRun, "done"));
        var (runningId, _) = LeadJob(fixture, leadId, target, "running");
        wake.MarkReadForLead(readId, JobStatus.Completed, null, leadId);

        var list = new ListJobs(fixture.Store, JobFixture.Operator);
        var page = list.Execute(new ListJobsRequest(Since: DateTimeOffset.UtcNow.AddHours(1).ToString("O")) { Unread = true, LeadSessionId = leadId });
        Assert.Equal(unreadId, Assert.Single(page.Page!.Jobs).JobId);
        var unreadOnly = list.Execute(new ListJobsRequest { Unread = true, LeadSessionId = leadId }).Page!.Jobs;
        Assert.Equal(unreadId, Assert.Single(unreadOnly).JobId);
        Assert.True(unreadOnly[0].Unread);
        Assert.DoesNotContain(list.Execute(new ListJobsRequest { LeadSessionId = leadId }).Page!.Jobs, j => j.JobId == runningId && j.Unread);
    }
    [Fact]
    public async Task New_completion_wakes_after_coalesce_even_at_the_retry_cap()
    {
        using var fixture = new JobFixture();
        var store = new WakeStore(fixture.Database);
        var target = store.Register("codex:cap", "codex", "thread", "", "/tmp");
        Finish(fixture, target, "old");
        var time = DateTimeOffset.UtcNow;
        var reachable = false;
        var poster = new FakePoster((_, _) => reachable);
        var coordinator = new WakeCoordinator(store, poster, _ => { }, () => time);
        for (var i = 0; i < 10; i++)
        {
            time += TimeSpan.FromSeconds(301);
            await coordinator.TickAsync(TestContext.Current.CancellationToken);
        }
        var failed = poster.Attempts.Count;
        Assert.True(failed >= 8);

        Finish(fixture, target, "new");
        reachable = true;
        time += TimeSpan.FromSeconds(1);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);
        Assert.Equal(failed, poster.Attempts.Count); // coalesce window still open
        time += TimeSpan.FromSeconds(2);
        await coordinator.TickAsync(TestContext.Current.CancellationToken);

        Assert.Equal(failed + 1, poster.Attempts.Count);
        Assert.Contains("2 job(s)", poster.Attempts[^1].Notice);
    }
}
