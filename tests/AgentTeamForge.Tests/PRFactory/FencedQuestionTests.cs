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

        PRFactoryWorkItems.ForgetTransportFailures(ChainServer.Url, rig.Id);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Slow_definitive_answer_closes_the_item_only_within_the_budget(bool inTime)
    {
        using var rig = new Rig();
        await rig.FenceWith409();
        rig.Answer = null;
        rig.H.Server.Status = 5; // Directly after the stale answer at 0:00.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.H.Server.Hold = r =>
        {
            if (!Rig.IsQuestion(r, rig.Id)) { return null; }
            reached.TrySetResult();
            return held.Task;
        };
        var wait = TimeSpan.FromSeconds(20);
        var budget = (int)PRFactoryWorkItems.FencedAnswerBudget.TotalSeconds;

        var tick = rig.Tick(Limit + 2);
        await reached.Task.WaitAsync(wait, TestContext.Current.CancellationToken);
        rig.Clock.Second = Limit + 2 + budget - (inTime ? 1 : 0);
        Assert.True(rig.Clock.Second < 360);
        if (inTime) { held.SetResult(); }
        await tick.WaitAsync(wait, TestContext.Current.CancellationToken);
        rig.H.Server.Hold = null;

        if (inTime)
        {
            Assert.Equal("failed", rig.Team(rig.Id).State);
            Assert.Empty(rig.StatusLines());
            return;
        }
        rig.AssertStatusNamesFence();
        await rig.Tick(2 * Limit + 1);
        Assert.Empty(rig.Questions(rig.Id));
        await rig.Tick(2 * Limit + 2);
        Assert.Equal("failed", rig.Team(rig.Id).State);
    }

    [Fact]
    public async Task Released_item_that_is_not_queued_again_leaves_no_time_behind()
    {
        using var rig = new Rig();
        await rig.FenceWith409();
        Assert.True(PRFactoryWorkItems.RemembersQuestion(ChainServer.Url, rig.Id));

        Assert.Equal(PRFactoryReleaseResult.Released, rig.H.Teams.ReleaseFenced(ChainServer.Url, rig.Id));
        await rig.Tick(2);
        Assert.False(PRFactoryWorkItems.RemembersQuestion(ChainServer.Url, rig.Id));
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

        public Task Tick(int second, bool intake = false)
        {
            Clock.Second = second;
            return H.Adapter(clock: Clock).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken, intake);
        }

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

        public Guid StorePending(Guid? lease)
        {
            var item = NewItem(lease);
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
