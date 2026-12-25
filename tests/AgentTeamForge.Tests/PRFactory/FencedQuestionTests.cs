using System.Net;
using System.Text.Json;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Support;
using Microsoft.Data.Sqlite;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>
/// ATF asks the server about a fenced item at most every five minutes. Times are seconds on a manual clock; each tick
/// uses a new adapter, as the daemon does.
/// </summary>
public sealed class FencedQuestionTests
{
    const int Limit = 300;

    [Fact]
    public async Task Refused_fenced_item_is_not_asked_again_before_five_minutes()
    {
        using var rig = new Rig();
        await rig.FenceWith409();

        await rig.Ticks(2, 150, Limit - 1);
        Assert.Empty(rig.Questions(rig.Id));
        await rig.Tick(Limit);
        Assert.Single(rig.Questions(rig.Id));
        await rig.Tick(Limit + 2);
        Assert.Single(rig.Questions(rig.Id));
        Assert.Equal("reconciliation_needed", rig.Team(rig.Id).AcceptanceState);
    }

    [Fact]
    public async Task Status_names_item_reason_and_release_command_between_questions()
    {
        using var rig = new Rig();
        await rig.FenceWith409();

        foreach (var second in new[] { 2, Limit - 1 })
        {
            await rig.Tick(second);
            rig.AssertStatusNamesFence();
        }
        Assert.Empty(rig.Questions(rig.Id));
    }

    [Fact]
    public async Task New_work_is_claimed_and_started_in_the_same_tick_as_a_silent_fenced_item()
    {
        using var rig = new Rig();
        var fenced = rig.StoreFenced();
        rig.H.Server.Offered = false;
        rig.Refuse(fenced);
        await rig.Tick(0);
        Assert.Single(rig.Questions(fenced));
        rig.Requests.Clear();

        rig.H.Server.Offered = true;
        await rig.Tick(2, intake: true);

        Assert.Single(rig.Requests, r => r.Path.Contains("/claim/", StringComparison.Ordinal));
        Assert.Equal("POST", Assert.Single(rig.Questions(rig.Id)).Method);
        Assert.Single(rig.H.Teams.MemberJobs(ChainServer.Url, rig.Id));
        Assert.Empty(rig.Questions(fenced));
        Assert.Equal("reconciliation_needed", rig.Team(fenced).AcceptanceState);
    }

    [Fact]
    public async Task Two_refused_items_get_at_most_four_questions_each_in_fifteen_minutes()
    {
        using var rig = new Rig();
        Guid[] items = [rig.StoreFenced(), rig.StoreFenced()];
        rig.Refuse(items);

        for (var second = 0; second <= 900; second += 2) { await rig.Tick(second); }

        foreach (var id in items)
        {
            Assert.Equal([0, 300, 600, 900], rig.Questions(id).Select(r => r.Second));
        }
    }

    [Theory]
    [InlineData("acceptance_not_found")]
    [InlineData("lease_rejected")]
    [InlineData("lease_missing")]
    [InlineData("handover_acceptance_mismatch")]
    [InlineData("token_rejected", "accepted")]
    [InlineData("token_rejected", "pending")]
    public async Task Every_fence_reason_uses_the_same_limit(string reason, string? state = null)
    {
        using var rig = new Rig();
        var id = rig.Id;
        var asked = 0;
        switch (reason, state)
        {
            case ("acceptance_not_found", _):
                await rig.Accept();
                rig.Answer = r => Rig.IsQuestion(r, id) ? new(HttpStatusCode.NotFound) : null;
                await rig.Tick(0);
                break;
            case ("lease_rejected", _):
                await rig.Accept();
                rig.Answer = r => r.RequestUri!.AbsolutePath.EndsWith("/agent-commands", StringComparison.Ordinal) ? new(HttpStatusCode.Conflict) : null;
                await rig.Tick(0);
                break;
            case ("lease_missing", _):
                id = rig.StorePending(lease: null);
                rig.Refuse(id);
                await rig.Tick(0);
                Assert.Empty(rig.Questions(id));
                await rig.Tick(asked = 2);
                Assert.Single(rig.Questions(id));
                break;
            case ("handover_acceptance_mismatch", _):
                await rig.Accept();
                rig.H.Server.AcceptanceReleaseIdOverride = "another-release";
                await rig.Tick(0);
                break;
            case (_, "accepted"):
                await rig.Accept();
                await rig.H.Authority.TransportFailureAsync(Guid.Empty, HttpStatusCode.Unauthorized, TestContext.Current.CancellationToken);
                break;
            default:
                id = rig.StorePending(Guid.NewGuid());
                await rig.H.Authority.TransportFailureAsync(Guid.Empty, HttpStatusCode.Unauthorized, TestContext.Current.CancellationToken);
                rig.Answer = r => !Rig.IsQuestion(r, id) ? null
                    : new(r.Method == HttpMethod.Post ? HttpStatusCode.NotFound : HttpStatusCode.Conflict);
                await rig.Tick(0);
                Assert.Equal(["POST", "GET"], rig.Questions(id).Select(r => r.Method));
                break;
        }
        rig.AssertAuthorityFenced(id, reason);
        rig.Requests.Clear();
        var published = rig.H.Server.Lines.Count;

        await rig.Ticks(asked + 2, asked + 150, asked + Limit - 1);
        Assert.Empty(rig.Questions(id));
        await rig.Tick(asked + Limit);
        Assert.Equal("GET", Assert.Single(rig.Questions(id)).Method);
        await rig.Tick(asked + Limit + 2);
        Assert.Single(rig.Questions(id));

        rig.AssertAuthorityFenced(id, reason);
        Assert.Equal(published, rig.H.Server.Lines.Count);
        Assert.Empty(rig.H.Server.Artefacts);
        Assert.Empty(rig.H.Server.Completions);
        Assert.Empty(rig.H.Server.Failures);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_question_starts_the_limit_and_keeps_the_status(bool answered)
    {
        using var rig = new Rig();
        await rig.FenceWith409();
        rig.Answer = r => !Rig.IsQuestion(r, rig.Id) ? null
            : answered ? new(HttpStatusCode.ServiceUnavailable) : throw new HttpRequestException("connection lost");

        await rig.Tick(Limit);
        Assert.Single(rig.Questions(rig.Id));
        rig.Requests.Clear();

        await rig.Ticks(Limit + 2, Limit + 150, 2 * Limit - 1);
        Assert.Empty(rig.Questions(rig.Id));
        rig.AssertStatusNamesFence();
        await rig.Tick(2 * Limit);
        Assert.Single(rig.Questions(rig.Id));
    }

    [Theory]
    [InlineData(3, "completed")]
    [InlineData(5, "failed")]
    [InlineData(4, "failed")]
    public async Task Definitive_answer_closes_the_fenced_item_at_the_next_question(int status, string closed)
    {
        using var rig = new Rig();
        await rig.FenceWith409();
        rig.Answer = null;
        rig.H.Server.Status = status;

        await rig.Tick(Limit - 1);
        Assert.Empty(rig.Questions(rig.Id));
        Assert.Equal(("claimed", "reconciliation_needed"), (rig.Team(rig.Id).State, rig.Team(rig.Id).AcceptanceState));

        await rig.Tick(Limit);
        Assert.Single(rig.Questions(rig.Id));
        Assert.Equal(closed, rig.Team(rig.Id).State);
        Assert.Empty(rig.StatusLines());

        await rig.Tick(2 * Limit);
        Assert.Single(rig.Questions(rig.Id));
    }

    [Fact]
    public async Task Restart_permits_one_immediate_question_and_then_the_limit()
    {
        using var rig = new Rig();
        await rig.FenceWith409();

        rig.Restart();
        await rig.Tick(60);
        Assert.Single(rig.Questions(rig.Id));

        await rig.Ticks(62, 200, 60 + Limit - 1);
        Assert.Single(rig.Questions(rig.Id));
        await rig.Tick(60 + Limit);
        Assert.Equal(2, rig.Questions(rig.Id).Count);
    }

    [Fact]
    public async Task Released_item_is_claimed_and_accepted_again_without_delay()
    {
        using var rig = new Rig();
        await rig.FenceWith409();
        var before = rig.Team(rig.Id).AtfJobId;
        var oldLead = Assert.Single(rig.H.Teams.MemberJobs(ChainServer.Url, rig.Id));

        Assert.Equal(PRFactoryReleaseResult.Released, rig.H.Teams.ReleaseFenced(ChainServer.Url, rig.Id));
        rig.Answer = null;
        rig.H.Server.Requeue();

        await rig.Tick(0, intake: true);
        Assert.Single(rig.Requests, r => r.Path.Contains("/claim/", StringComparison.Ordinal));
        Assert.Equal("POST", Assert.Single(rig.Questions(rig.Id)).Method);
        Assert.NotEqual(before, rig.H.Server.AcceptBodies[^1].GetProperty("jobId").GetString());
        rig.Requests.Clear();

        await rig.Tick(0);
        Assert.Equal("GET", Assert.Single(rig.Questions(rig.Id)).Method);
        Assert.Equal("accepted", rig.Team(rig.Id).AcceptanceState);
        Assert.NotEqual(oldLead, Assert.Single(rig.H.Teams.MemberJobs(ChainServer.Url, rig.Id)));
    }

    [Fact]
    public async Task Unfinished_stop_continues_on_each_tick_without_a_new_question()
    {
        using var rig = new Rig();
        await rig.Accept();
        rig.H.StartOne();
        rig.H.HoldStops = true;
        rig.Refuse(rig.Id);
        await rig.Tick(0);
        rig.Requests.Clear();

        await rig.Tick(2);
        Assert.True(rig.Authority(rig.Id).Stopping);
        Assert.Equal(PRFactoryReleaseResult.StopNotAcknowledged, rig.H.Teams.ReleaseFenced(ChainServer.Url, rig.Id));

        rig.H.HoldStops = false;
        await rig.Tick(4);
        Assert.False(rig.Authority(rig.Id).Stopping);
        Assert.Empty(rig.Questions(rig.Id));
        Assert.Equal(PRFactoryReleaseResult.Released, rig.H.Teams.ReleaseFenced(ChainServer.Url, rig.Id));
    }

    [Theory]
    [InlineData("fence state")]
    [InlineData("authority row")]
    [InlineData("close")]
    public async Task Failed_local_write_asks_again_on_the_next_tick(string write)
    {
        using var rig = new Rig();
        var id = rig.Id;
        var start = 0;
        switch (write)
        {
            case "fence state":
                await rig.Accept();
                break;
            case "authority row":
                id = rig.StorePending(Guid.NewGuid());
                rig.H.Teams.SetAcceptance(ChainServer.Url, id, "reconciliation_needed");
                rig.H.Authorities.Set(ChainServer.Url, id, "accepted", null);
                break;
            default:
                await rig.FenceWith409();
                rig.H.Server.Status = 5;
                start = Limit;
                break;
        }
        using var blocker = rig.H.Database.OpenConnection();
        var locked = false;
        rig.Answer = r =>
        {
            if (!Rig.IsQuestion(r, id)) { return null; }
            if (!locked) { locked = true; Execute(blocker, "BEGIN IMMEDIATE"); }
            return write == "close" ? null : new(HttpStatusCode.Conflict);
        };
        try { await rig.Tick(start); }
        finally { if (locked) { Execute(blocker, "ROLLBACK"); } }
        Assert.Single(rig.Questions(id));

        await rig.Tick(start + 2);
        Assert.Equal(2, rig.Questions(id).Count);
        if (write == "close")
        {
            Assert.Equal("failed", rig.Team(id).State);
            Assert.Empty(rig.StatusLines());
        }
        else
        {
            Assert.Equal("reconciliation_needed", rig.Team(id).AcceptanceState);
            rig.AssertAuthorityFenced(id, "acceptance_conflict");
        }

        await rig.Ticks(start + 4, start + 150, start + 2 + Limit - 1);
        Assert.Equal(2, rig.Questions(id).Count);
    }

    [Fact]
    public async Task Accepted_item_keeps_its_two_second_cycle_beside_a_fenced_item()
    {
        using var rig = new Rig();
        await rig.Accept();
        var (job, _) = rig.H.StartOne();
        var fenced = rig.StoreFenced();
        rig.Refuse(fenced);
        rig.Requests.Clear();

        for (var tick = 1; tick <= 10; tick++) { await rig.Tick(2 * tick); }

        Assert.Equal(10, rig.Questions(rig.Id).Count(r => r.Method == "GET"));
        Assert.Equal(10, rig.Requests.Count(r => r.Path == $"/api/worker/work-items/{rig.Id:D}/agent-commands"));
        Assert.Single(rig.Questions(fenced));
        Assert.Equal("accepted", rig.Team(rig.Id).AcceptanceState);
        Assert.Equal(JobStatus.Running, rig.H.Store.GetJob(job.JobId)!.Status);
    }

    [Fact]
    public async Task Limit_counts_from_the_start_of_the_question()
    {
        using var rig = new Rig();
        await rig.FenceWith409();
        rig.Answer = r =>
        {
            if (!Rig.IsQuestion(r, rig.Id)) { return null; }
            rig.Clock.Second += 30;
            return new(HttpStatusCode.Conflict);
        };

        await rig.Tick(Limit);
        Assert.Single(rig.Questions(rig.Id));
        await rig.Tick(2 * Limit - 1);
        Assert.Single(rig.Questions(rig.Id));
        await rig.Tick(2 * Limit);
        Assert.Equal(2, rig.Questions(rig.Id).Count);
    }

    [Fact]
    public async Task Held_fenced_question_delays_neither_new_work_nor_an_accepted_team()
    {
        using var rig = new Rig();
        var fenced = rig.StoreFenced();
        rig.Refuse(fenced);
        var held = rig.Hold(fenced);

        await rig.Tick(0, intake: true);
        Assert.Equal(1, rig.Held);
        Assert.Single(rig.Requests, r => r.Path.Contains("/claim/", StringComparison.Ordinal));
        Assert.Single(rig.H.Teams.MemberJobs(ChainServer.Url, rig.Id));
        rig.H.StartOne();
        rig.Requests.Clear();

        await rig.Ticks(2, 4, 6);
        Assert.Equal(3, rig.Questions(rig.Id).Count);
        Assert.Equal(3, rig.Requests.Count(r => r.Path == $"/api/worker/work-items/{rig.Id:D}/agent-commands"));
        Assert.Equal(1, rig.Held);
        Assert.Empty(rig.Questions(fenced)); // Still without an answer.

        held.SetResult();
        await rig.H.Questions.IdleAsync();
        Assert.Single(rig.Questions(fenced));
        Assert.Equal("reconciliation_needed", rig.Team(fenced).AcceptanceState);
    }

    [Fact]
    public async Task Two_items_due_together_close_within_six_minutes_despite_slow_answers_and_a_slow_stop()
    {
        using var rig = new Rig();
        await rig.FenceWith409();
        var second = rig.StoreFenced();
        rig.Refuse(rig.Id, second);
        await rig.Tick(0);
        rig.Requests.Clear();
        // The server cancels both directly after their questions at 0:00.
        rig.H.Server.Status = 5;
        rig.Answer = r => Rig.IsQuestion(r, second) ? rig.Disposition(second, 5) : null;
        var (olderAnswer, secondAnswer) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        rig.H.Server.Hold = r => Rig.IsQuestion(r, rig.Id) ? olderAnswer.Task : Rig.IsQuestion(r, second) ? secondAnswer.Task : null;
        using var stopping = new ManualResetEventSlim();
        using var stopped = new ManualResetEventSlim();
        rig.H.OnStop = () =>
        {
            stopping.Set();
            Assert.True(stopped.Wait(TimeSpan.FromSeconds(30)));
        };

        try
        {
            await rig.Tick(Limit + 2);
            rig.Clock.Second = Limit + 2 + 20;
            olderAnswer.SetResult();
            await Eventually(() => stopping.IsSet);
            Assert.Equal("failed", rig.Team(rig.Id).State); // Closed before its agents have stopped.

            rig.Clock.Second = Limit + 2 + 44;
            secondAnswer.SetResult();
            await Eventually(() => rig.Team(second).State == "failed");
            Assert.False(stopped.IsSet);
            Assert.True(rig.Clock.Second < 360);
            Assert.Empty(rig.StatusLines());
        }
        finally { stopped.Set(); }
        await rig.H.Questions.IdleAsync();
        Assert.False(rig.Authority(rig.Id).Stopping);
        Assert.Single(rig.Questions(rig.Id));
        Assert.Single(rig.Questions(second));
    }

    [Theory]
    [InlineData(46)]
    [InlineData(110)]
    public async Task Server_that_always_answers_slowly_still_closes_the_item(int latency)
    {
        using var rig = new Rig();
        await rig.FenceWith409();

        for (var question = 1; question <= 3; question++)
        {
            if (question == 3)
            {
                rig.Answer = null;
                rig.H.Server.Status = 5;
            }
            var held = rig.Hold(rig.Id);
            await rig.Tick(question * Limit - 1);
            Assert.Equal(question - 1, rig.Held);
            await rig.Tick(question * Limit);
            await rig.Tick(question * Limit + latency - 1); // The open question is not asked twice.
            Assert.Equal(question, rig.Held);
            rig.AssertStatusNamesFence();

            rig.Clock.Second = question * Limit + latency;
            held.SetResult();
            await rig.H.Questions.IdleAsync();
        }

        Assert.Equal("failed", rig.Team(rig.Id).State);
        Assert.Empty(rig.StatusLines());
        Assert.Equal(3, rig.Questions(rig.Id).Count);
    }

    [Fact]
    public async Task Late_answer_for_a_released_claim_does_not_touch_the_new_claim()
    {
        using var rig = new Rig();
        await rig.FenceWith409();
        var old = rig.Team(rig.Id).AtfJobId!;
        rig.Answer = null;
        var held = rig.Hold(rig.Id);
        await rig.Tick(Limit);
        rig.H.Server.Hold = _ => null;

        Assert.Equal(PRFactoryReleaseResult.Released, rig.H.Teams.ReleaseFenced(ChainServer.Url, rig.Id));
        rig.H.Server.Requeue();
        await rig.Tick(Limit, intake: true);
        Assert.NotEqual(old, rig.Team(rig.Id).AtfJobId);

        rig.Answer = r => Rig.IsQuestion(r, rig.Id) ? Rig.Disposition(old, 5) : null;
        held.SetResult();
        await rig.H.Questions.IdleAsync();
        Assert.Equal(("claimed", "accepted"), (rig.Team(rig.Id).State, rig.Team(rig.Id).AcceptanceState));
        Assert.Equal("accepted", rig.Authority(rig.Id).Disposition);
        Assert.True(rig.H.Authority.MayLaunch(rig.Id));
    }

    [Fact]
    public async Task Released_item_that_is_not_queued_again_leaves_no_time_behind()
    {
        using var rig = new Rig();
        await rig.FenceWith409();
        Assert.Equal(1, rig.H.Questions.Count);

        Assert.Equal(PRFactoryReleaseResult.Released, rig.H.Teams.ReleaseFenced(ChainServer.Url, rig.Id));
        await rig.Tick(2);
        Assert.Equal(0, rig.H.Questions.Count);
    }

    [Fact]
    public async Task Fenced_question_is_asked_and_closes_the_item_while_another_item_holds_the_tick()
    {
        using var rig = new Rig();
        await rig.Accept();
        var fenced = rig.StoreFenced();
        rig.Answer = r => Rig.Machines(r) ?? (Rig.IsQuestion(r, fenced) ? rig.Disposition(fenced, 5) : null);
        var held = rig.Hold(rig.Id);
        var closed = false;

        await rig.Connect(async (_, stop, ct) =>
        {
            if (rig.Team(fenced).State == "failed")
            {
                closed = !held.Task.IsCompleted;
                stop.Cancel();
            }
            await Task.Delay(10, ct);
        });

        Assert.True(closed, string.Join('\n', rig.H.Logs));
        Assert.Single(rig.Questions(fenced));
    }

    [Fact]
    public async Task Fenced_question_is_asked_and_closes_the_item_while_a_slow_stop_blocks_the_tick()
    {
        using var rig = new Rig();
        await rig.Accept();
        rig.H.HoldStops = true;
        rig.Refuse(rig.Id);
        await rig.Tick(0);
        rig.H.HoldStops = false;
        Assert.True(rig.Authority(rig.Id).Stopping);
        var fenced = rig.StoreFenced();
        rig.Answer = r => Rig.Machines(r) ?? (Rig.IsQuestion(r, fenced) ? rig.Disposition(fenced, 5) : null);
        using var stopped = new ManualResetEventSlim();
        var released = false;
        rig.H.OnStop = () => released |= !stopped.Wait(TimeSpan.FromSeconds(10)); // Never blocks a failing test for ever.
        var closed = false;

        await rig.Connect(async (_, stop, ct) =>
        {
            if (!closed && rig.Team(fenced).State == "failed")
            {
                closed = !released;
                stopped.Set();
                stop.Cancel();
            }
            await Task.Delay(10, ct);
        });

        Assert.True(closed, string.Join('\n', rig.H.Logs));
    }

    [Fact]
    public async Task Token_rejected_by_a_fenced_question_stops_the_connector()
    {
        using var rig = new Rig();
        var fenced = rig.StoreFenced();
        rig.H.Server.Offered = false;
        rig.Answer = r => Rig.Machines(r) ?? (Rig.IsQuestion(r, fenced) ? new(HttpStatusCode.Unauthorized) : null);
        var rejected = false;

        await rig.Connect(async (state, stop, ct) =>
        {
            if (rejected = PRFactoryConnection.IsRejected(state)) { stop.Cancel(); }
            await Task.Delay(10, ct);
        });

        Assert.True(rejected, string.Join('\n', rig.H.Logs));
        Assert.True(rig.H.Authority.IntakeBlocked);
        Assert.Single(rig.Questions(fenced));
    }

    [Fact]
    public async Task Token_fence_that_failed_halfway_is_completed_after_a_reconnect()
    {
        using var rig = new Rig();
        await rig.Accept();
        var (first, _) = rig.H.StartOne();
        var later = rig.StorePending(Guid.NewGuid(), rig.H.Server.Item.RepositoryId);
        rig.H.Teams.SetAcceptance(ChainServer.Url, later, "accepted");
        var laterJob = rig.H.Accept.Execute(new("later", "Do work", null, false) { Backend = "codex", Cwd = rig.H.Repo }).Job!.JobId;
        rig.H.Teams.RecordMember(ChainServer.Url, later, "lead", 0, laterJob);
        rig.H.StartOne();
        var reject = false;
        rig.Answer = r => reject ? new(HttpStatusCode.Unauthorized)
            : Rig.Machines(r) ?? (Rig.IsQuestion(r, later) ? rig.Disposition(later, 1) : null);
        using var sql = rig.H.Database.OpenConnection();
        var phase = "confirm";
        (string, string)? afterFailure = null;
        var waits = 0;

        await rig.Connect(async (state, stop, ct) =>
        {
            if (phase == "confirm" && rig.H.Authority.MayLaunch(rig.Id) && rig.H.Authority.MayLaunch(later))
            {
                Execute(sql, $"CREATE TRIGGER fail_later BEFORE UPDATE ON prfactory_authority WHEN NEW.work_item_id='{later:D}' BEGIN SELECT RAISE(ABORT, 'injected'); END");
                (phase, reject) = ("reject", true);
            }
            else if (phase == "reject" && PRFactoryConnection.IsRejected(state) && rig.Authority(rig.Id).Disposition == "reconciliation-needed")
            {
                afterFailure = (rig.Authority(later).Disposition, rig.H.Store.GetJob(laterJob)!.Status);
                Execute(sql, "DROP TRIGGER fail_later");
                (phase, reject) = ("reconnected", false);
                rig.Link(state, "new-token");
            }
            else if (phase == "reconnected" && ++waits == 20) { stop.Cancel(); }
            await Task.Delay(10, ct);
        });

        Assert.True(phase == "reconnected", string.Join('\n', rig.H.Logs));
        Assert.Equal<(string, string)?>(("accepted", JobStatus.Running), afterFailure);
        rig.AssertAuthorityFenced(rig.Id, "token_rejected");
        rig.AssertAuthorityFenced(later, "token_rejected");
        Assert.NotEqual(JobStatus.Running, rig.H.Store.GetJob(first.JobId)!.Status);
        Assert.NotEqual(JobStatus.Running, rig.H.Store.GetJob(laterJob)!.Status);
    }

    static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++) { await Task.Delay(10, TestContext.Current.CancellationToken); }
        Assert.True(condition());
    }

    static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    sealed record Request(string Method, string Path, int Second);

    sealed class Rig : IDisposable
    {
        readonly TempStateDir status = new();

        public Rig()
        {
            H = new(NewItem(Guid.NewGuid()));
            Restart();
            H.Server.Intercept = request =>
            {
                Requests.Add(new(request.Method.Method, request.RequestUri!.AbsolutePath, Clock.Second));
                return Answer?.Invoke(request);
            };
        }

        public ChainHarness H { get; }
        public ManualClock Clock { get; } = new();
        public List<Request> Requests { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage?>? Answer { get; set; }
        public Guid Id => H.Server.Item.Id;

        /// <summary>A new daemon remembers no question.</summary>
        public void Restart() => H.Questions = new(Clock);

        /// <summary>One tick, and the answers to its questions about fenced items unless the server holds them.</summary>
        public async Task Tick(int second, bool intake = false)
        {
            Clock.Second = second;
            await H.Adapter().TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken, intake)
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            if (H.Server.Hold is null) { await H.Questions.IdleAsync(); }
        }

        /// <summary>The server does not answer questions about this item until the returned source completes.</summary>
        public TaskCompletionSource Hold(Guid id)
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            H.Server.Hold = request =>
            {
                if (!IsQuestion(request, id)) { return null; }
                Held++;
                return held.Task;
            };
            return held;
        }

        /// <summary>Questions that reached the server while it held its answers.</summary>
        public int Held { get; private set; }

        /// <summary>The daemon's connector on the stores of this rig. <paramref name="delay"/> replaces every wait of its loop.</summary>
        public async Task Connect(Func<StateDirectory, CancellationTokenSource, CancellationToken, Task> delay)
        {
            var state = StateDirectory.Open(status.Path);
            Link(state, "fake-token");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            stop.CancelAfter(TimeSpan.FromSeconds(30));
            var connector = new PRFactoryConnector(state, H.Teams, _ => H.Authority,
                (client, _, _, _) => H.Adapter(client: client), H.Questions);
            await connector.RunAsync(stop.Token, H.Logs.Add, H.Server.Handler, (_, ct) => delay(state, stop, ct));
        }

        public void Link(StateDirectory state, string token) => Assert.Equal(0, PRFactoryConnection.Run(state, "connect",
            new Dictionary<string, string> { ["url"] = ChainServer.Url }, ["--repo", $"{H.Server.Item.RepositoryId:D}={H.Repo}"], new StringReader(token + "\n")));

        public static HttpResponseMessage? Machines(HttpRequestMessage request) =>
            request.RequestUri!.AbsolutePath.Contains("/machines/", StringComparison.Ordinal)
                ? Json($"{{\"machineId\":\"{ChainHarness.Machine:D}\",\"heartbeatIntervalSeconds\":30}}") : null;

        public HttpResponseMessage Disposition(Guid id, int status) => Disposition(Team(id).AtfJobId!, status);
        public static HttpResponseMessage Disposition(string jobId, int status) =>
            Json($"{{\"atfJobId\":\"{jobId}\",\"status\":{status}}}");

        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };

        public async Task Ticks(params int[] seconds)
        {
            foreach (var second in seconds) { await Tick(second); }
        }

        public async Task Accept()
        {
            await Tick(0, intake: true);
            Assert.Equal("accepted", Team(Id).AcceptanceState);
            Requests.Clear();
        }

        public async Task FenceWith409()
        {
            await Accept();
            Refuse(Id);
            await Tick(0);
            AssertAuthorityFenced(Id, "acceptance_conflict");
            Requests.Clear();
        }

        public void Refuse(params Guid[] ids) =>
            Answer = request => ids.Any(id => IsQuestion(request, id)) ? new(HttpStatusCode.Conflict) : null;

        public Guid StorePending(Guid? lease, Guid? repository = null)
        {
            var item = NewItem(lease);
            item.RepositoryId = repository ?? item.RepositoryId;
            Assert.True(H.Teams.CreateIfAbsent(ChainServer.Url, item.Id,
                JsonSerializer.Serialize(item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem), ChainHarness.Machine));
            return item.Id;
        }

        public Guid StoreFenced()
        {
            var id = StorePending(Guid.NewGuid());
            H.Teams.SetAcceptance(ChainServer.Url, id, "reconciliation_needed");
            H.Authorities.Set(ChainServer.Url, id, "reconciliation-needed", "acceptance_conflict");
            H.Authorities.Stopped(ChainServer.Url, id);
            return id;
        }

        static string QuestionPath(Guid id) => $"/api/worker/work-items/{id:D}/atf-acceptance";
        public static bool IsQuestion(HttpRequestMessage request, Guid id) => request.RequestUri!.AbsolutePath == QuestionPath(id);
        public List<Request> Questions(Guid id) => [.. Requests.Where(r => r.Path == QuestionPath(id))];
        public PRFactoryTeamRecord Team(Guid id) => H.Teams.Get(ChainServer.Url, id)!;
        public PRFactoryAuthorityRecord Authority(Guid id) => H.Authorities.Read(ChainServer.Url).Single(r => r.WorkItemId == id);

        public void AssertAuthorityFenced(Guid id, string reason)
        {
            var row = Authority(id);
            Assert.Equal("reconciliation-needed", row.Disposition);
            Assert.StartsWith(reason, row.Reason, StringComparison.Ordinal);
        }

        /// <summary>The lines that <c>atf prfactory status</c> prints.</summary>
        public string[] StatusLines()
        {
            PRFactoryConnection.PublishJoinTickets(StateDirectory.Open(status.Path), H.Teams, ChainServer.Url, "fake-token");
            return JsonSerializer.Deserialize(File.ReadAllText(status.File("prfactory-joins.json")), PRFactorySettingsJson.Default.StringArray)!;
        }

        public void AssertStatusNamesFence()
        {
            var line = Assert.Single(StatusLines(), l => l.Contains(Id.ToString("D"), StringComparison.Ordinal));
            Assert.Contains("acceptance_conflict", line, StringComparison.Ordinal);
            Assert.Contains($"atf prfactory release {Id:D}", line, StringComparison.Ordinal);
        }

        public void Dispose()
        {
            H.Dispose();
            status.Dispose();
        }

        static PRFactoryWorkItem NewItem(Guid? lease) => new()
        {
            Id = Guid.NewGuid(),
            RepositoryId = Guid.NewGuid(),
            ReadOnly = true,
            LeaseToken = lease,
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Do work"
        };
    }
}

/// <summary>Monotonic seconds that only the test moves; a move fires the timers that are due.</summary>
sealed class ManualClock : TimeProvider
{
    readonly Lock gate = new();
    readonly List<ManualTimer> timers = [];

    public int Second
    {
        get;
        set
        {
            field = value;
            ManualTimer[] due;
            lock (gate)
            {
                due = [.. timers.Where(t => t.Due <= value)];
                timers.RemoveAll(due.Contains);
            }
            foreach (var timer in due) { timer.Fire(); }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    sealed class ManualTimer(ManualClock clock, Action fire) : ITimer
    {
        public double Due { get; private set; }
        public void Fire() => fire();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock.gate)
            {
                clock.timers.Remove(this);
                Due = clock.Second + dueTime.TotalSeconds;
                if (dueTime >= TimeSpan.Zero) { clock.timers.Add(this); }
            }
            return true;
        }

        public void Dispose() { lock (clock.gate) { clock.timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    public override long TimestampFrequency => 1;
    public override long GetTimestamp() => Second;
}
