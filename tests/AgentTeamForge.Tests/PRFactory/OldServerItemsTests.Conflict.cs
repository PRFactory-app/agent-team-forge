using System.Text;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using Work = AgentTeamForge.Tests.PRFactory.ConflictWork;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>The conflict capability and the slots of a team that a conflict stops (PRFACTORY-83).</summary>
public sealed partial class OldServerItemsTests
{
    const string Capability = "conflict-resolution-v1";

    /// <summary>An implementation item whose base check stops, because its recorded base is the one before B.</summary>
    static Work Stopped()
    {
        var w = Work.Create();
        w.Item.Type = "Implementation";
        w.Item.ContextJson = null;
        w.Item.BaseSnapshot = new("main", w.H.BaseSha);
        w.H.Server.BaseWipSupported = true;
        return w;
    }

    static Task Tick(Work w, TimeProvider? clock = null, PRFactoryClient? client = null) =>
        w.H.Adapter(baseWip: true, clock: clock, client: client).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);

    static List<string> RecordRegistrations(ChainServer server)
    {
        var bodies = new List<string>();
        var previous = server.Intercept;
        server.Intercept = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/register", StringComparison.Ordinal)) { return previous?.Invoke(request); }
            bodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"machineId\":\"{ChainHarness.Machine}\",\"heartbeatIntervalSeconds\":30}}", Encoding.UTF8, "application/json")
            };
        };
        return bodies;
    }

    [Fact]
    public async Task Registration_and_poll_send_the_conflict_capability_when_the_server_lists_it()
    {
        using var h = new ChainHarness(NewItem());
        h.Server.ConflictResolutionSupported = true;
        h.Server.Offered = false;
        var bodies = RecordRegistrations(h.Server);
        var client = h.Server.Client();

        await client.RegisterMachineAsync("test-host", "test-host:test-user", TestContext.Current.CancellationToken);
        await h.Adapter(client: client).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);

        var listed = JsonElement.Parse(Assert.Single(bodies)).GetProperty("capabilities").EnumerateArray().Select(c => c.GetString());
        Assert.Single(listed, c => c == Capability);
        Assert.NotEmpty(h.Server.PollQueries);
        Assert.All(h.Server.PollQueries, query => Assert.Single(query.TrimStart('?').Split('&'), part => part == "capabilities=" + Capability));
    }

    [Fact]
    public async Task An_older_server_gets_the_conflict_report_but_no_capability_and_no_resolution()
    {
        using var w = Stopped();
        w.H.Server.ConflictResolutionSupported = false;
        var bodies = RecordRegistrations(w.H.Server);
        var client = w.H.Server.Client();

        await client.RegisterMachineAsync("test-host", "test-host:test-user", TestContext.Current.CancellationToken);
        await Tick(w, client: client);
        await Tick(w, client: client);

        Assert.DoesNotContain(Capability, Assert.Single(bodies));
        Assert.All(w.H.Server.PollQueries, query => Assert.DoesNotContain(Capability, query));
        Assert.Equal("base.txt", Assert.Single(Assert.Single(w.H.Server.BaseConflicts).GetProperty("conflictingPaths").EnumerateArray()).GetString());
        var report = Assert.Single(w.H.Server.RepositoryResults);
        Assert.Equal(3, report.GetProperty("refreshAction").GetInt32());
        Assert.Equal(w.S, report.GetProperty("headCommitSha").GetString());
        Assert.Empty(w.H.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
        Assert.Single(w.H.Server.ClaimBodies);
    }

    [Fact]
    public async Task A_stopped_job_leaves_its_slot_to_the_resolution_and_the_restarted_phase_is_claimed()
    {
        using var w = Stopped();
        var h = w.H;
        w.UseAccounts();
        var active = Enumerable.Range(0, 9).Select(_ => AddItem(h.Database, ChainServer.Url, "accepted", "running")).ToArray();
        h.Server.Intercept = request => AboutAny(request, active) ? new(System.Net.HttpStatusCode.ServiceUnavailable) : null;
        await Tick(w);
        Assert.Single(h.Server.BaseConflicts);
        Assert.Equal(9, h.Teams.AdmissionCount(ChainServer.Url));

        var stopped = w.Item.Id;
        var resolution = JsonSerializer.Deserialize(JsonSerializer.Serialize(w.Item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem),
            PRFactoryWorkItemJson.Default.PRFactoryWorkItem)!;
        resolution.Id = Guid.NewGuid();
        resolution.LeaseToken = Guid.NewGuid();
        resolution.PublishBranch = "prfactory/" + resolution.Id;
        var offer = w with { Item = resolution };
        offer.Describe(Work.Resolution);
        h.Server.Second = resolution;
        await Tick(w);
        Assert.Equal(10, h.Teams.AdmissionCount(ChainServer.Url));
        Assert.Single(h.Teams.MemberJobs(ChainServer.Url, resolution.Id));

        var (lead, run) = h.StartOne();
        var head = offer.Merge(lead.Cwd!);
        Assert.True(h.Store.Complete(run, "resolved"));
        await Tick(w);
        Assert.Equal(head, h.RemoteHead(offer.Publish));

        await Tick(w);
        Assert.NotEqual("claimed", h.Teams.Get(ChainServer.Url, stopped)!.State);
        (w.Item.Id, w.Item.LeaseToken, w.Item.Continuation, w.Item.BaseSnapshot) =
            (Guid.NewGuid(), Guid.NewGuid(), new(offer.Publish, head), new("main", w.B));
        w.Item.PublishBranch = "prfactory/" + w.Item.Id;
        h.Server.Requeue();
        await Tick(w);

        Assert.Single(h.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
        Assert.Equal(3, h.Server.ClaimBodies.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_team_stopped_by_a_conflict_is_not_in_the_account_reservation(bool repositorySet)
    {
        using var w = Stopped();
        var h = w.H;
        var accounts = w.UseAccounts();
        if (repositorySet)
        {
            // The conflict stays in the primary repository; the second one only makes this a set.
            h.AddSecondary(Guid.NewGuid());
        }
        await Tick(w);
        Assert.Single(h.Server.BaseConflicts);
        Assert.Empty(h.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
        void State(string state)
        {
            if (repositorySet) { new PRFactoryRepositorySetStore(h.Database).FinishRefresh(w.Key, state); }
            else { new PRFactoryHandoverStore(h.Database).FinishRefresh(w.Key, state); }
        }
        bool Reserves()
        {
            var token = accounts.ReserveClaim(ChainServer.Url, 1, DateTimeOffset.UtcNow);
            if (token is not null) { accounts.ReleaseClaim(token); }
            return token is not null;
        }

        Assert.Equal(0, h.Teams.AdmissionCount(ChainServer.Url));
        Assert.True(Reserves());

        // The same work item ID on another server has its own count.
        Assert.True(h.Teams.CreateIfAbsent(OldB, w.Item.Id, "{}", Guid.NewGuid()));
        Assert.Equal(1, h.Teams.AdmissionCount(OldB));
        Assert.Equal(0, h.Teams.AdmissionCount(ChainServer.Url));
        h.Teams.Finish(OldB, w.Item.Id, "completed");

        State("restored");
        Assert.Equal(1, h.Teams.AdmissionCount(ChainServer.Url));
        Assert.False(Reserves());

        State("conflict");
        var job = h.Accept.Execute(new SubmitJobRequest("lead:" + w.Item.Id, "work", null, false) { Backend = "codex" });
        h.Teams.RecordMember(ChainServer.Url, w.Item.Id, "lead", 0, job.Job!.JobId);
        Assert.Equal(1, h.Teams.AdmissionCount(ChainServer.Url));
        Assert.False(Reserves());
    }

    [Fact]
    public async Task A_stopped_job_starts_above_the_limit_and_no_new_team_is_claimed()
    {
        using var w = Stopped();
        var h = w.H;
        w.UseAccounts();
        var clock = new MessageInterruptTests.TestClock();
        var active = Enumerable.Range(0, 9).Select(_ => AddItem(h.Database, ChainServer.Url, "accepted", "running")).ToList();
        h.Server.Intercept = request => AboutAny(request, [.. active]) ? new(System.Net.HttpStatusCode.ServiceUnavailable) : null;
        await Tick(w, clock);
        Assert.Equal(9, h.Teams.AdmissionCount(ChainServer.Url));

        var offered = new List<PRFactoryWorkItem>();
        var claimed = new List<Guid>();
        h.Server.Intercept = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (offered.FirstOrDefault(i => path.EndsWith($"/claim/{i.Id:D}", StringComparison.Ordinal)) is { } item)
            {
                offered.Remove(item);
                claimed.Add(item.Id);
                return Body("{\"workItem\":" + JsonSerializer.Serialize(item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem) + "}");
            }
            return path.EndsWith("/poll", StringComparison.Ordinal)
                ? Body("{\"workItems\":[" + string.Join(",", offered.Select(i => JsonSerializer.Serialize(i, PRFactoryWorkItemJson.Default.PRFactoryWorkItem))) + "]}")
                : AboutAny(request, [.. active, .. claimed]) ? new(System.Net.HttpStatusCode.ServiceUnavailable) : null;
        };
        PRFactoryWorkItem Offer()
        {
            var item = NewItem();
            item.RepositoryId = w.Item.RepositoryId;
            offered.Add(item);
            return item;
        }

        var filler = Offer();
        await Tick(w, clock);
        Assert.Equal([filler.Id], claimed);

        ChainHarness.Git(h.Repo, "push", "--force", "origin", h.BaseSha + ":main");
        clock.Advance(TimeSpan.FromSeconds(15));
        var waiting = Offer();
        await Tick(w, clock);
        await Tick(w, clock);
        Assert.Single(h.Teams.MemberJobs(ChainServer.Url, w.Item.Id));
        Assert.Equal(11, h.Teams.AdmissionCount(ChainServer.Url));
        Assert.DoesNotContain(waiting.Id, claimed);

        h.Teams.Finish(ChainServer.Url, active[0], "completed");
        await Tick(w, clock);
        Assert.DoesNotContain(waiting.Id, claimed);

        h.Teams.Finish(ChainServer.Url, active[1], "completed");
        await Tick(w, clock);
        Assert.Contains(waiting.Id, claimed);

        static HttpResponseMessage Body(string json) => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
