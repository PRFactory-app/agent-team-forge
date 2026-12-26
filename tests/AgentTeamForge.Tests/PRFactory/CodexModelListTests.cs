using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>A Codex work item through the real connector while the Codex model list cannot be read.</summary>
public sealed class CodexModelListTests
{
    [Fact]
    public async Task Codex_short_name_with_an_empty_list_fails_the_step_before_a_turn()
    {
        using var h = new ChainHarness(new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "CodeReview",
            TicketKey = "PRF-1",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            ReadOnly = true,
            TicketArtefactFolder = "docs/tickets/PRF-1",
            AgentType = PRFactoryAgentType.Codex,
            Model = "sol",
            Effort = PRFactoryEffort.XHigh,
            Prompt = "Review it",
        });
        var accept = new AcceptJob(h.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), new SpikeLimits(), true,
            new AdmissionGate(), ["codex"], _ => new UnreadableModelCollection(UnreadableModelCollection.ExitedWithError));
        var adapter = h.Adapter(submit: accept.Execute);

        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);
        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);

        var failure = System.Text.Json.JsonElement.Parse(Assert.Single(h.Server.Failures)).GetProperty("errorMessage").GetString()!;
        Assert.Contains("sol", failure, StringComparison.Ordinal);
        Assert.Contains(UnreadableModelCollection.ExitedWithError, failure, StringComparison.Ordinal);
        Assert.Empty(h.Server.Completions);
        Assert.Empty(h.Store.ListJobs("prfactory", "connector", 10));
        Assert.Null(h.Store.BeginNextAttempt());
    }
}
