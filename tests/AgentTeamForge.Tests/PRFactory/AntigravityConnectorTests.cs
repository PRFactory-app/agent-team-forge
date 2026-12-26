using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>An Antigravity work item through the real connector and dispatcher, with a fake <c>agy</c>.</summary>
public sealed class AntigravityConnectorTests : IDisposable
{
    const string Success = """{"event":"result","result":{"status":"SUCCESS","response":"reviewed"}}""";

    readonly TempStateDir _state = new();

    public void Dispose() => _state.Dispose();

    static PRFactoryWorkItem Item(PRFactoryEffort effort = PRFactoryEffort.XHigh) => new()
    {
        Id = Guid.NewGuid(),
        Type = "CodeReview",
        TicketKey = "PRF-1",
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        ReadOnly = true,
        TicketArtefactFolder = "docs/tickets/PRF-1",
        AgentType = PRFactoryAgentType.Antigravity,
        Model = "hydrogen",
        Effort = effort,
        Prompt = "Review it",
    };

    /// <summary>Accepts the item, runs its job on a fake agy when one was admitted, and reports the end.</summary>
    async Task RunItem(ChainHarness h, string agy, string? lookupError = null)
    {
        var script = _state.File("agy");
        File.WriteAllText(script, "#!/bin/sh\n" + agy + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var accept = new AcceptJob(h.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), new SpikeLimits(), true,
            new AdmissionGate(), [BackendCatalog.Antigravity], _ => lookupError is null ? ["gemini-4-hydrogen-high", "gemini-4-hydrogen-xhigh"] : throw new ArgumentException(lookupError));
        var adapter = h.Adapter(submit: accept.Execute);
        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);
        if (h.Store.BeginNextAttempt() is { } claim)
        {
            using var dispatcher = new DispatchJob(h.Store, new BackendCatalog().Register(BackendCatalog.Antigravity, () => new AntigravityBackend(script)),
                new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), h.Logs.Add);
            await dispatcher.RunAttemptAsync(claim, CancellationToken.None);
        }
        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);
    }

    [Fact]
    public async Task Item_starts_agy_with_its_slug_and_returns_the_phase_file()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var h = new ChainHarness(Item());

        await RunItem(h, $$"""
            printf '%s\n' "$@" > '{{_state.File("args")}}'
            cat > /dev/null
            mkdir -p docs/tickets/PRF-1
            echo 'Verdict: approved' > docs/tickets/PRF-1/code-review-1.md
            echo '{{Success}}'
            """);

        Assert.Empty(h.Server.Failures);
        Assert.Single(h.Server.Completions);
        Assert.Contains("Verdict: approved", Assert.Single(h.Server.Artefacts), StringComparison.Ordinal);
        Assert.Equal("reviewed", Assert.Single(h.Store.ListJobs("prfactory", "connector", 10)).ResultText);
        var args = File.ReadAllLines(_state.File("args"));
        Assert.Equal("gemini-4-hydrogen-xhigh", args[Array.IndexOf(args, "--model") + 1]);
        Assert.DoesNotContain("--effort", args);
    }

    [Theory]
    [InlineData("echo 'authentication required: sign in first' >&2; exit 1", "agent_login_required", "authentication required: sign in first")]
    [InlineData("""cat > /dev/null; echo '{"event":"result","result":{"status":"ERROR","error":"weekly quota used"}}'""", "antigravity_error", "weekly quota used")]
    public async Task Failed_turn_shows_its_code_and_the_cli_text_on_the_step(string agy, string code, string text)
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var h = new ChainHarness(Item());

        await RunItem(h, agy);

        var failure = Assert.Single(h.Server.Failures);
        Assert.Contains(code, failure, StringComparison.Ordinal);
        Assert.Contains(text, failure, StringComparison.Ordinal);
        Assert.Empty(h.Server.Completions);
    }

    // T20
    [Theory]
    [InlineData("pi", PRFactoryAgentType.PiAgent, true)]
    [InlineData("claude", PRFactoryAgentType.ClaudeCode, false)]
    public async Task Agent_api_error_text_is_shown_on_the_step_for_pi_only(string backend, PRFactoryAgentType agent, bool shown)
    {
        if (OperatingSystem.IsWindows()) { return; }
        var item = Item(PRFactoryEffort.High);
        item.AgentType = agent;
        item.Model = backend == "pi" ? "openai-codex/no-such-model" : "opus";
        using var h = new ChainHarness(item);
        var accept = new AcceptJob(h.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), new SpikeLimits(), true,
            new AdmissionGate(), [backend], _ => []);
        var adapter = h.Adapter(submit: accept.Execute);
        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);
        using var dispatcher = new DispatchJob(h.Store, new BackendCatalog().Register(backend, () => new ScriptedBackend(r =>
            [
                new BackendEvidence.Ack(r.Correlation),
                new BackendEvidence.AgentError("agent_api_error", "model rejected for fake-token", TurnEnded: true),
                new BackendEvidence.EndOfOutput(),
            ])), new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), h.Logs.Add);
        await dispatcher.RunAttemptAsync(h.Store.BeginNextAttempt()!, CancellationToken.None);

        await adapter.TickAsync(ChainHarness.Machine, CancellationToken.None);

        var error = System.Text.Json.JsonElement.Parse(Assert.Single(h.Server.Failures)).GetProperty("errorMessage").GetString()!;
        Assert.Contains("agent_api_error", error, StringComparison.Ordinal);
        Assert.Equal(shown, error.Contains("model rejected", StringComparison.Ordinal));
        Assert.DoesNotContain("fake-token", error, StringComparison.Ordinal);
        Assert.Empty(h.Server.Completions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Known_tokens_and_url_queries_are_masked_in_the_text_for_the_step(bool lookup)
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var h = new ChainHarness(Item());
        var lease = h.Server.Item.LeaseToken!.Value.ToString("D");
        var text = $"quota used, see https://example.test/help?sig=SENTINEL with fake-token and {lease}";

        await RunItem(h, $"echo '{text}' >&2; exit 1", lookup ? text : null);

        var error = System.Text.Json.JsonElement.Parse(Assert.Single(h.Server.Failures)).GetProperty("errorMessage").GetString()!;
        foreach (var shown in new[] { error, h.Teams.ArtefactDelivery(ChainServer.Url, h.Server.Item.Id)!.Failure! })
        {
            Assert.Contains("quota used, see https://example.test/help", shown, StringComparison.Ordinal);
            Assert.All(new[] { "SENTINEL", "fake-token", lease }, secret => Assert.DoesNotContain(secret, shown, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Pair_without_a_slug_fails_the_step_with_the_available_slugs_and_starts_no_turn()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var h = new ChainHarness(Item(PRFactoryEffort.Low));

        await RunItem(h, $"touch '{_state.File("started")}'");

        var failure = Assert.Single(h.Server.Failures);
        Assert.Contains("hydrogen", failure, StringComparison.Ordinal);
        Assert.Contains("gemini-4-hydrogen-high, gemini-4-hydrogen-xhigh", failure, StringComparison.Ordinal);
        Assert.False(File.Exists(_state.File("started")));
        Assert.Empty(h.Store.ListJobs("prfactory", "connector", 10));
    }

    [Fact]
    public async Task Both_polls_carry_the_capability()
    {
        using var h = new ChainHarness(Item()) { AllowRepoLess = true };
        h.Server.Offered = false;

        await h.TickAsync();

        Assert.Equal(2, h.Server.PollQueries.Count);
        Assert.Contains(h.Server.PollQueries, q => q.Contains("repositoryIds=", StringComparison.Ordinal));
        Assert.Contains(h.Server.PollQueries, q => !q.Contains("repositoryIds=", StringComparison.Ordinal));
        Assert.All(h.Server.PollQueries, q => Assert.Contains("capabilities=antigravity-v1", q, StringComparison.Ordinal));
        Assert.All(h.Server.PollQueries, q => Assert.Contains("capabilities=base-branch-v1", q, StringComparison.Ordinal));
    }
}
