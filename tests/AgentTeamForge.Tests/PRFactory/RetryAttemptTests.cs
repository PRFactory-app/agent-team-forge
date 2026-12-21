using AgentTeamForge.Host.Features.PRFactory;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class RetryAttemptTests
{
    static PRFactoryWorkItem Item() => new()
    {
        Id = Guid.NewGuid(),
        TicketKey = "PRF-77",
        Type = "Planning",
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        AttemptCount = 1,
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Plan"
    };

    [Fact]
    public async Task Same_daemon_claims_a_higher_attempt_after_the_team_failed()
    {
        using var h = new ChainHarness(Item());
        var id = h.Server.Item.Id;
        await h.TickAsync();
        var oldLead = h.Teams.MemberJob(ChainServer.Url, id, "lead", 0);
        Assert.NotNull(oldLead);

        h.Server.Status = 5; // Cancelled in PRFactory; the daemon stops the team and acknowledges.
        for (var i = 0; i < 3; i++) { await h.TickAsync(); }
        Assert.Equal("failed", h.Teams.Get(ChainServer.Url, id)!.State);

        h.Server.Requeue();
        h.Server.Item.AttemptCount = 2;
        await h.TickAsync();
        await h.TickAsync();

        Assert.Equal(2, h.Server.ClaimBodies.Count);
        var team = h.Teams.Get(ChainServer.Url, id)!;
        Assert.Equal("claimed", team.State);
        var newLead = h.Teams.MemberJob(ChainServer.Url, id, "lead", 0);
        Assert.NotNull(newLead);
        Assert.NotEqual(oldLead, newLead);
        Assert.Equal(team.AtfJobId, h.Server.AcceptedJobId);
        Assert.NotNull(h.Store.GetJob(oldLead)); // The failed attempt's job stays as history.
    }

    [Fact]
    public async Task A_live_team_blocks_a_duplicate_claim_of_a_higher_attempt()
    {
        using var h = new ChainHarness(Item());
        var id = h.Server.Item.Id;
        await h.TickAsync();
        var lead = h.Teams.MemberJob(ChainServer.Url, id, "lead", 0);
        Assert.NotNull(lead);

        h.Server.Offered = true;
        h.Server.Item.AttemptCount = 2;
        await h.TickAsync();

        Assert.Single(h.Server.ClaimBodies);
        Assert.Equal("claimed", h.Teams.Get(ChainServer.Url, id)!.State);
        Assert.Equal(lead, h.Teams.MemberJob(ChainServer.Url, id, "lead", 0));
    }
}
