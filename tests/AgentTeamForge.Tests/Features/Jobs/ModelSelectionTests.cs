using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Host.Features.Jobs;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;
using System.Text.Json;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class ModelSelectionTests
{
    static IReadOnlyCollection<string> AllModels(string _) => ["gpt-6-luna", "gpt-6.1-terra", "gpt-6.2-sol", "gpt-6.2-astra", "gpt-6.3-astra"];

    [Fact]
    public void Console_choices_match_resolved_tiers_and_backend_effort_rules()
    {
        foreach (var backend in new[] { "codex", "pi" })
        {
            var options = ModelSelection.ConsoleOptions[backend];
            Assert.Empty(options.Efforts);
            foreach (var tier in options.Models)
            {
                Assert.True(ModelSelection.ValidConsoleSelection(backend, tier, null));
                Assert.NotNull(ModelSelection.Resolve(backend, tier, null, AllModels).Model);
            }
        }
        Assert.DoesNotContain("high-fast", ModelSelection.ConsoleOptions["pi"].Models);
        Assert.DoesNotContain("medium-fast", ModelSelection.ConsoleOptions["codex"].Models);
        Assert.False(ModelSelection.ValidConsoleSelection("codex", "high", "low"));
        Assert.True(ModelSelection.ValidConsoleSelection("claude", "opus", "medium"));
    }

    [Theory]
    [InlineData("cheapest", "gpt-6-luna", "medium", "gpt-6-luna", "low")]
    [InlineData("low", "gpt-6.1-terra", "medium", "gpt-6-luna", "medium")]
    [InlineData("medium", "gpt-6.3-astra", "low", "gpt-6.2-sol", "low")]
    [InlineData("high", "gpt-6.3-astra", "low", "gpt-6.2-astra", "low")]
    [InlineData("xhigh", "gpt-6.3-astra", "medium", "gpt-6.2-astra", "medium")]
    [InlineData("max", "gpt-6.3-astra", "medium", "gpt-6.2-astra", "high")]
    public void Shared_tiers_resolve_to_exact_backend_arguments(string tier, string codexModel, string codexEffort, string piModel, string piEffort)
    {
        foreach (var backend in new[] { "codex", "pi" })
        {
            var (model, effort) = backend == "codex" ? (codexModel, codexEffort) : (piModel, piEffort);
            var selected = ModelSelection.Resolve(backend, tier, "ultra", AllModels);
            Assert.Equal((model, effort), selected);
            var request = new BackendRequest("job", "corr", "task", $"model={selected.Model};effort={selected.Effort}");
            var args = backend == "codex" ? CodexExecBackend.BuildArguments(request) : PiBackend.BuildArguments(request);
            if (backend == "codex")
            {
                Assert.Equal(["-m", model], args.SkipWhile(arg => arg != "-m").Take(2));
                Assert.Equal(["-c", $"model_reasoning_effort=\"{effort}\""], args.SkipWhile(arg => arg != "-c").Take(2));
            }
            else
            {
                Assert.Equal(["--model", "openai-codex/" + model], args.SkipWhile(arg => arg != "--model").Take(2));
                Assert.Equal(["--thinking", effort], args.SkipWhile(arg => arg != "--thinking").Take(2));
            }
        }
    }

    [Fact]
    public void Pi_medium_fast_and_raw_slug()
    {
        Assert.Equal(("gpt-6.2-astra", "minimal"), ModelSelection.Resolve("pi", "medium-fast", "low", AllModels));
        Assert.Equal(("vendor/custom", "high"), ModelSelection.Resolve("pi", "vendor/custom", "high", _ => []));
        Assert.Equal(("vendor/custom", "high"), ModelSelection.Resolve("codex", "vendor/custom", "high", _ => []));
    }

    [Fact]
    public void Pi_launches_claude_and_gpt_models_with_their_listed_provider()
    {
        static IReadOnlyCollection<string> Listed(string _) =>
            ["anthropic/claude-opus-5-6", "anthropic/claude-haiku-5-5", "openai-codex/gpt-6-luna", "openai-codex/gpt-6.2-sol", "openai-codex/gpt-6.2-astra", "openai-codex/gpt-6.3-astra"];
        static string ModelFlag(string? model) =>
            PiBackend.BuildArguments(new BackendRequest("job", "corr", "task", $"model={model}")).SkipWhile(arg => arg != "--model").Skip(1).First();

        Assert.Equal(("anthropic/claude-opus-5-6", "high"), ModelSelection.Resolve("pi", "claude-opus-5-6", "high", Listed));
        Assert.Equal(("anthropic/claude-haiku-5-5", null), ModelSelection.Resolve("pi", "anthropic/claude-haiku-5-5", null, Listed));
        Assert.Equal(("openai-codex/gpt-6.2-astra", "low"), ModelSelection.Resolve("pi", "high", null, Listed));
        Assert.Equal(("openai-codex/gpt-6.2-astra", "high"), ModelSelection.Resolve("pi", "max", null, Listed));
        Assert.Equal((null, null), ModelSelection.Resolve("pi", "openai-codex/claude-opus-5-6", null, Listed));

        using var state = new TempStateDir();
        var map = new TierMap(state.Path, Listed);
        map.Change("pi", "max", "claude-opus-5-6", "xhigh");
        var row = map.Settings().Single(item => item.Backend == "pi" && item.Tier == "max");
        Assert.Equal(("anthropic/claude-opus-5-6", true), (row.Model, row.Custom));
        var selected = ModelSelection.Resolve("pi", "max", null, Listed, map);
        Assert.Equal(("anthropic/claude-opus-5-6", "xhigh"), selected);
        Assert.Equal("anthropic/claude-opus-5-6", ModelFlag(selected.Model));
        Assert.Throws<TierSettingException>(() => map.Change("pi", "low", "openai-codex/claude-haiku-5-5", "low"));

        // An unknown catalog keeps a bare name: Claude models still launch on anthropic.
        Assert.Equal("anthropic/claude-sonnet-5-5", ModelFlag("claude-sonnet-5-5"));
        Assert.Equal("openai-codex/gpt-6-luna", ModelFlag("gpt-6-luna"));
    }

    [Fact]
    public void Retired_tier_and_unavailable_model_fail_with_guidance()
    {
        Assert.Contains("use 'high'", Assert.Throws<ArgumentException>(() => ModelSelection.Resolve("pi", "high-fast", null, AllModels)).Message);
        Assert.Contains("not available", Assert.Throws<ArgumentException>(() =>
            ModelSelection.Resolve("codex", "medium-fast", null, AllModels)).Message);
        Assert.Contains("npm install -g @openai/codex@latest", Assert.Throws<ArgumentException>(() =>
            ModelSelection.Resolve("codex", "max", null, _ => ["gpt-6-luna"])).Message);
        Assert.Contains("npm install -g @earendil-works/pi-coding-agent@latest", Assert.Throws<ArgumentException>(() =>
            ModelSelection.Resolve("pi", "high", null, _ => ["gpt-6-luna"])).Message);
    }

    [Theory]
    [InlineData("codex", "max", "gpt-6-luna")]
    [InlineData("pi", "medium-fast", "gpt-6-luna")]
    public void Known_missing_tier_is_rejected_before_a_job_exists(string backend, string tier, string available)
    {
        using var fixture = new JobFixture();
        var accept = new AcceptJob(fixture.Store, JobFixture.Operator, fixture.Limits, fixture.TestProfile,
            fixture.Admission, [backend], _ => [available]);

        var refused = accept.Execute(new SubmitJobRequest("missing", "task", null, false)
        {
            Backend = backend,
            Model = tier,
        });

        Assert.Contains("npm install -g", refused.Error);
        Assert.Empty(fixture.List().Execute(new ListJobsRequest()).Page!.Jobs);
    }

    [Fact]
    public void Unknown_catalog_allows_tier_and_keeps_its_effort()
    {
        using var fixture = new JobFixture();
        var accept = new AcceptJob(fixture.Store, JobFixture.Operator, fixture.Limits, fixture.TestProfile,
            fixture.Admission, ["codex"], _ => []);

        var accepted = accept.Execute(new SubmitJobRequest("unknown", "task", null, false)
        {
            Backend = "codex",
            Model = "max",
            Effort = "low",
        });

        Assert.Equal("accepted", accepted.Outcome);
        Assert.Equal(("gpt-6.3-astra", "medium"), (accepted.Job!.Model, accepted.Job.Effort));
    }

    [Fact]
    public async Task Discovery_parses_live_shapes_caches_results_and_times_out()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        using var dir = new TempStateDir();
        var script = dir.File("models");
        var calls = dir.File("calls");
        File.WriteAllText(script, $"#!/bin/sh\nprintf x >> '{calls}'\nif [ \"$1\" = debug ]; then\n  echo '{{\"models\":[{{\"slug\":\"gpt-6-sol\",\"supported_in_api\":true,\"visibility\":\"list\"}},{{\"slug\":\"hidden\",\"supported_in_api\":true,\"visibility\":\"hide\"}}]}}'\nelse\n  printf 'provider model context\\nopenai-codex gpt-6-luna 1M\\n'\nfi\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var discovery = new BackendModelDiscovery(TimeSpan.FromSeconds(2), _ => script);

        Assert.Equal(["gpt-6-sol"], discovery.GetModels("codex"));
        await discovery.Warm(["pi"]);
        Assert.Equal(["openai-codex/gpt-6-luna"], discovery.GetModels("pi"));
        Assert.Equal(["gpt-6-sol"], discovery.GetModels("codex"));
        Assert.Equal("xx", File.ReadAllText(calls));

        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var completed = dir.File("completed");
        File.WriteAllText(script, $"#!/bin/sh\nprintf x >> '{calls}'\nsleep 5\nprintf done >> '{completed}'\n");
        var hung = new BackendModelDiscovery(TimeSpan.FromMilliseconds(100), _ => script);
        Assert.Empty(hung.GetModels("codex"));
        Assert.Empty(hung.GetModels("codex"));
        Assert.Equal("xxx", File.ReadAllText(calls));

        // An unknown catalog is not cached for the daemon lifetime.
        var retried = new BackendModelDiscovery(TimeSpan.FromMilliseconds(100), _ => script, unknownTtl: TimeSpan.Zero);
        Assert.Empty(retried.GetModels("codex"));
        Assert.Empty(retried.GetModels("codex"));
        Assert.Equal("xxxxx", File.ReadAllText(calls));
        Assert.False(File.Exists(completed));
    }

    [Fact]
    public async Task Warm_fills_the_cached_catalog_in_the_background()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        using var dir = new TempStateDir();
        var script = dir.File("models");
        File.WriteAllText(script, "#!/bin/sh\nsleep 0.3\necho '{\"models\":[{\"slug\":\"gpt-6.1-sol\",\"supported_in_api\":true,\"visibility\":\"list\"}]}'\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var discovery = new BackendModelDiscovery(TimeSpan.FromSeconds(5), _ => script);

        var warming = discovery.Warm(["codex", "claude"]);
        Assert.Empty(discovery.CachedModels("codex"));
        await warming.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(["gpt-6.1-sol"], discovery.CachedModels("codex"));
        var row = new TierMap(dir.Path, discovery.CachedModels).Settings().Single(item => item.Backend == "codex" && item.Tier == "high");
        Assert.Equal("gpt-6.1-sol", row.Model);
        Assert.False(row.Custom);

        var missing = new BackendModelDiscovery(TimeSpan.FromSeconds(2), _ => dir.File("missing"));
        await missing.Warm(["codex"]);
        Assert.Empty(missing.CachedModels("codex"));
    }

    [Theory]
    [InlineData(null, "opus")]
    [InlineData("fast", "haiku")]
    [InlineData("balanced", "sonnet")]
    [InlineData("powerful", "opus")]
    [InlineData("sonnet", "sonnet")]
    [InlineData("fable", "fable")]
    public void Claude_aliases_and_effort(string? input, string model)
    {
        Assert.Equal((model, "xhigh"), ModelSelection.Resolve("claude", input, "xhigh"));
    }

    [Fact]
    public void Default_sol_tiers_fall_back_to_listed_candidate_but_overrides_stay_strict()
    {
        static IReadOnlyCollection<string> OldOnly(string _) => ["gpt-6-sol"];
        Assert.Equal(("gpt-6-sol", "low"), ModelSelection.Resolve("codex", "medium", null, OldOnly));
        Assert.Equal(("gpt-6-sol", "low"), ModelSelection.Resolve("pi", "medium", null, OldOnly));
        Assert.Equal(("gpt-6-sol", "medium"), ModelSelection.Resolve("codex", "high", null, OldOnly));
        Assert.Equal(("gpt-6-sol", "high"), ModelSelection.Resolve("codex", "xhigh", null, OldOnly));
        Assert.Equal(("gpt-6-sol", "high"), ModelSelection.Resolve("pi", "xhigh", null, OldOnly));
        Assert.Equal(("gpt-6-sol", "medium"), ModelSelection.Resolve("pi", "medium-fast", null, OldOnly));
        Assert.Equal(("gpt-6.3-astra", "low"), ModelSelection.Resolve("codex", "high", null, AllModels));
        Assert.Equal(("gpt-6.3-astra", "low"), ModelSelection.Resolve("codex", "high", null, _ => []));
        Assert.Equal(("gpt-6.3-astra", "medium"), ModelSelection.Resolve("codex", "xhigh", null, _ => []));
        Assert.Equal(("gpt-6.3-astra", "medium"), ModelSelection.Resolve("codex", "max", null, _ => []));

        using var state = new TempStateDir();
        File.WriteAllText(Path.Combine(state.Path, "tier-map.json"),
            "[{\"backend\":\"codex\",\"tier\":\"high\",\"model\":\"gpt-6.1-sol\",\"effort\":\"high\"}]");
        var map = new TierMap(state.Path, OldOnly);
        Assert.Throws<ArgumentException>(() => ModelSelection.Resolve("codex", "high", null, OldOnly, map));
        Assert.Equal("gpt-6-sol", map.Settings().Single(row => row.Backend == "pi" && row.Tier == "medium-fast").Model);
    }

    [Fact]
    public void Bare_family_resolves_to_the_listed_catalog_model_and_unknown_family_is_refused_readably()
    {
        Assert.Equal(("gpt-6.2-sol", "high"), ModelSelection.Resolve("codex", "sol", "high", AllModels));
        Assert.Equal(("gpt-6.1-sol", null), ModelSelection.Resolve("codex", "Sol", null, _ => ["gpt-6.1-sol"]));
        Assert.Equal(("gpt-6.3-astra", null), ModelSelection.Resolve("codex", "astra", null, AllModels));
        Assert.Equal(("sol", null), ModelSelection.Resolve("codex", "sol", null, _ => ["sol"]));

        var error = Assert.Throws<ArgumentException>(() => ModelSelection.Resolve("codex", "nova", null, AllModels));
        Assert.Contains("Model 'nova' is not available for codex", error.Message);
        Assert.Contains("gpt-6.2-sol", error.Message);
    }

    [Theory]
    [InlineData("codex", "gpt-6.2-sol", "gpt-6.2-sol")]
    [InlineData("codex", "gpt-6.1-sol", "gpt-6.1-sol")]
    [InlineData("pi", "openai-codex/gpt-6.2-sol", "openai-codex/gpt-6.2-sol")]
    [InlineData("pi", "openai-codex/gpt-6.1-sol", "openai-codex/gpt-6.1-sol")]
    public void Sol_default_prefers_6_2_and_falls_back_to_the_older_listed_slug(string backend, string listed, string expected)
    {
        IReadOnlyCollection<string> Catalog(string _) => ["gpt-6-luna", listed];
        Assert.Equal((expected, "medium"), ModelSelection.Resolve(backend, "high", null, Catalog));
    }

    [Theory]
    [InlineData("codex", "gpt-6.2-astra", "gpt-6.2-astra", "low")]
    [InlineData("codex", "gpt-6-astra", "gpt-6-astra", "low")]
    [InlineData("pi", "openai-codex/gpt-6.2-astra", "openai-codex/gpt-6.2-astra", "high")]
    [InlineData("pi", "openai-codex/gpt-6-astra", "openai-codex/gpt-6-astra", "low")]
    public void Astra_falls_back_to_the_listed_older_model(string backend, string listed, string expected, string effort)
    {
        IReadOnlyCollection<string> Catalog(string _) => ["gpt-6-luna", listed];
        Assert.Equal((expected, effort), ModelSelection.Resolve(backend, "max", null, Catalog));
    }

    [Fact]
    public void Tiers_fall_back_to_the_previous_defaults_without_the_new_astra_in_the_catalog()
    {
        static IReadOnlyCollection<string> WithoutAstra63(string _) => ["gpt-6-luna", "gpt-6.1-terra", "gpt-6.2-sol", "gpt-6.2-astra"];
        Assert.Equal(("gpt-6.1-terra", "high"), ModelSelection.Resolve("codex", "medium", null, WithoutAstra63));
        Assert.Equal(("gpt-6.2-sol", "medium"), ModelSelection.Resolve("codex", "high", null, WithoutAstra63));
        Assert.Equal(("gpt-6.2-sol", "medium"), ModelSelection.Resolve("codex", "xhigh", null, WithoutAstra63));
        static IReadOnlyCollection<string> Sol61Only(string _) => ["gpt-6-luna", "gpt-6.1-sol"];
        Assert.Equal(("gpt-6.1-sol", "high"), ModelSelection.Resolve("codex", "xhigh", null, Sol61Only));
        Assert.Equal(("gpt-6.2-astra", "low"), ModelSelection.Resolve("codex", "max", null, WithoutAstra63));
        static IReadOnlyCollection<string> WithAstra63Only(string _) => ["gpt-6-luna", "gpt-6.3-astra"];
        Assert.Equal(("gpt-6.3-astra", "medium"), ModelSelection.Resolve("codex", "xhigh", null, WithAstra63Only));

        static IReadOnlyCollection<string> PiWithoutAstra62(string _) =>
            ["anthropic/claude-opus-5-6", "openai-codex/gpt-6-luna", "openai-codex/gpt-6.2-sol", "openai-codex/gpt-6.3-astra"];
        Assert.Equal(("openai-codex/gpt-6.2-sol", "low"), ModelSelection.Resolve("pi", "medium", null, PiWithoutAstra62));
        Assert.Equal(("openai-codex/gpt-6.2-sol", "medium"), ModelSelection.Resolve("pi", "medium-fast", null, PiWithoutAstra62));
        Assert.Equal(("openai-codex/gpt-6.2-sol", "medium"), ModelSelection.Resolve("pi", "high", null, PiWithoutAstra62));
        Assert.Equal(("openai-codex/gpt-6.3-astra", "low"), ModelSelection.Resolve("pi", "xhigh", null, PiWithoutAstra62));
        Assert.Equal(("openai-codex/gpt-6.3-astra", "medium"), ModelSelection.Resolve("pi", "max", null, PiWithoutAstra62));

        // A catalog that lists the model under another provider launches it there.
        static IReadOnlyCollection<string> OtherProvider(string _) => ["azure/gpt-6.2-astra"];
        Assert.Equal(("azure/gpt-6.2-astra", "low"), ModelSelection.Resolve("pi", "high", null, OtherProvider));

        // An unknown catalog keeps the preferred bare name and its effort.
        foreach (var (tier, model, effort) in new[]
        {
            ("medium", "gpt-6.2-sol", "low"), ("medium-fast", "gpt-6.2-astra", "minimal"), ("high", "gpt-6.2-astra", "low"),
            ("xhigh", "gpt-6.2-astra", "medium"), ("max", "gpt-6.2-astra", "high"),
        })
        {
            Assert.Equal((model, effort), ModelSelection.Resolve("pi", tier, null, _ => []));
        }
    }

    [Fact]
    public void Codex_terra_tiers_fall_back_to_the_previous_defaults_without_terra_in_the_catalog()
    {
        static IReadOnlyCollection<string> WithTerra(string _) => ["gpt-6-luna", "gpt-6.1-terra", "gpt-6.1-sol"];
        static IReadOnlyCollection<string> WithoutTerra(string _) => ["gpt-6-luna", "gpt-6.1-sol"];
        Assert.Equal(("gpt-6.1-terra", "medium"), ModelSelection.Resolve("codex", "low", null, WithTerra));
        Assert.Equal(("gpt-6.1-terra", "high"), ModelSelection.Resolve("codex", "medium", null, WithTerra));
        Assert.Equal(("gpt-6-luna", "medium"), ModelSelection.Resolve("codex", "low", null, WithoutTerra));
        Assert.Equal(("gpt-6.1-sol", "low"), ModelSelection.Resolve("codex", "medium", null, WithoutTerra));
        Assert.Equal(("gpt-6.3-astra", "low"), ModelSelection.Resolve("codex", "medium", null, _ => []));
        Assert.Equal(("gpt-6.1-sol", "low"), ModelSelection.Resolve("pi", "medium", null, WithTerra));
    }

    [Fact]
    public void Saving_a_tier_compares_with_the_shown_default()
    {
        using var state = new TempStateDir();
        var map = new TierMap(state.Path, _ => []); // unknown catalog: the row shows the current default
        TierSetting row() => map.Settings().Single(item => item.Backend == "codex" && item.Tier == "high");
        Assert.Equal("gpt-6.3-astra", row().Model);

        map.Change("codex", "high", "gpt-6-sol", "medium");
        Assert.True(row().Custom);

        map.Change("codex", "high", "gpt-6.3-astra", "low");
        Assert.False(row().Custom);
        Assert.Equal("gpt-6.3-astra", row().Model);

        map.Change("codex", "high", "gpt-6.3-astra", "low");
        Assert.False(row().Custom);
        Assert.Equal("gpt-6.3-astra", row().Model);

        map.Change("codex", "high", "gpt-6-sol", "medium");
        Assert.True(row().Custom);
        Assert.Equal("gpt-6-sol", row().Model);
    }

    [Fact]
    public void Acceptance_persists_concrete_model_and_effort_for_job_views()
    {
        using var fixture = new JobFixture();
        var accept = new AcceptJob(fixture.Store, JobFixture.Operator, fixture.Limits, fixture.TestProfile,
            fixture.Admission, ["fake", "codex"], AllModels);
        var result = accept.Execute(new SubmitJobRequest("tier", "task", null, false)
        {
            Backend = "codex",
            Model = "high",
            Effort = "low",
        });

        Assert.Equal("accepted", result.Outcome);
        Assert.Equal(("gpt-6.3-astra", "low"), (result.Job!.Model, result.Job.Effort));
        Assert.Equal(("gpt-6.3-astra", "low"), (fixture.Get().Execute(result.Job.JobId).Job!.Model,
            fixture.Get().Execute(result.Job.JobId).Job!.Effort));
        Assert.Equal(("gpt-6.3-astra", "low"), (fixture.List().Execute(new ListJobsRequest()).Page!.Jobs.Single().Model,
            fixture.List().Execute(new ListJobsRequest()).Page!.Jobs.Single().Effort));
    }

    [Fact]
    public async Task Follow_up_inherits_resolved_selection_and_resolves_overrides()
    {
        using var fixture = new JobFixture();
        using var state = new TempStateDir();
        var tierMap = new TierMap(state.Path, AllModels);
        var accept = new AcceptJob(fixture.Store, JobFixture.Operator, fixture.Limits, fixture.TestProfile,
            fixture.Admission, ["fake", "codex"], AllModels, tierMap);
        var parent = accept.Execute(new SubmitJobRequest("parent", "task", null, false)
        { Backend = "codex", Model = "cheapest", TargetAgent = "codex-named" }).Job!;
        var backend = new ScriptedBackend(r =>
        [
            new BackendEvidence.Ack(r.Correlation),
            new BackendEvidence.Session(r.Correlation, "session-1"),
            new BackendEvidence.Result(r.Correlation, "done"),
            new BackendEvidence.EndOfOutput(),
        ]);
        using var dispatcher = new DispatchJob(fixture.Store, new BackendCatalog().Register("codex", () => backend), fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, fixture.Store.GetJob(parent.JobId)!.Status);
        tierMap.Change("codex", "cheapest", "gpt-6.2-sol", "xhigh");

        var followUp = new FollowUpJob(fixture.Store, JobFixture.Operator, accept);
        var inherited = followUp.Execute(new FollowUpRequest(parent.JobId, "again", "f1")).Job!;
        var effortOnly = followUp.Execute(new FollowUpRequest(parent.JobId, "again", "f2") { Effort = "low" }).Job!;
        var tier = followUp.Execute(new FollowUpRequest(parent.JobId, "again", "f3") { Model = "max", Effort = "low" }).Job!;
        var unavailable = followUp.Execute(new FollowUpRequest(parent.JobId, "again", "f4") { Model = "gpt-7" });
        var changedTier = followUp.Execute(new FollowUpRequest(parent.JobId, "again", "f5") { Model = "cheapest" }).Job!;

        Assert.Equal(("gpt-6-luna", "medium"), (inherited.Model, inherited.Effort));
        Assert.Equal("codex-named", fixture.Store.GetJob(inherited.JobId)!.TargetAgent);
        Assert.Equal(("gpt-6-luna", "low"), (effortOnly.Model, effortOnly.Effort));
        Assert.Equal(("gpt-6.3-astra", "medium"), (tier.Model, tier.Effort));
        Assert.Equal(("gpt-6.2-sol", "xhigh"), (changedTier.Model, changedTier.Effort));
        Assert.Contains("not available", unavailable.Error);
    }

    static IReadOnlyCollection<string> Antigravity(string _) =>
        ["gemini-4-hydrogen-high", "gemini-4-hydrogen-xhigh", "gemini-10-helium-high", "gemini-9.5-helium-high", "gemini-helium-high"];

    [Theory]
    [InlineData("hydrogen", "high", "gemini-4-hydrogen-high", "high")]
    [InlineData("hydrogen", "xhigh", "gemini-4-hydrogen-xhigh", "xhigh")]
    [InlineData("hydrogen", null, "gemini-4-hydrogen-high", "high")]
    [InlineData("helium", "high", "gemini-10-helium-high", "high")] // The highest version, by number.
    public void Antigravity_family_and_effort_start_one_slug(string family, string? effort, string slug, string resolved)
    {
        Assert.Equal((slug, resolved), ModelSelection.Resolve("antigravity", family, effort, Antigravity));

        var args = AntigravityBackend.BuildArguments(new BackendRequest("job", "corr", "task", $"model={slug};effort={resolved}"));
        Assert.Equal(slug, args[args.IndexOf("--model") + 1]);
        Assert.DoesNotContain("--effort", args);
    }

    [Theory]
    [InlineData(null, "high", "model")]
    [InlineData("hydrogen", "low", "hydrogen", "low", "gemini-4-hydrogen-high", "gemini-10-helium-high")]
    [InlineData("argon", null, "argon", "high", "gemini-4-hydrogen-high", "gemini-10-helium-high")]
    public void Antigravity_pair_without_a_slug_is_refused_before_a_job_exists(string? family, string? effort, params string[] named)
    {
        using var fixture = new JobFixture();
        var accept = new AcceptJob(fixture.Store, JobFixture.Operator, fixture.Limits, fixture.TestProfile,
            fixture.Admission, [BackendCatalog.Antigravity], Antigravity);

        var refused = accept.Execute(new SubmitJobRequest("k", "task", null, false) { Backend = BackendCatalog.Antigravity, Model = family, Effort = effort });

        Assert.All(named, text => Assert.Contains(text, refused.Error, StringComparison.Ordinal));
        Assert.Null(fixture.Store.BeginNextAttempt());
    }

    [Fact]
    public void Antigravity_lookup_lists_slugs_and_names_its_failure_each_time()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var dir = new TempStateDir();
        var script = dir.File("agy");
        void Agy(string body)
        {
            File.WriteAllText(script, "#!/bin/sh\n[ \"$*\" = models ] || exit 9\n" + body + "\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var discovery = new BackendModelDiscovery(TimeSpan.FromSeconds(5), _ => script);
        string Refusal() => Assert.Throws<ArgumentException>(() => ModelSelection.Resolve("antigravity", "hydrogen", "high", discovery.GetModels)).Message;

        Agy("echo 'authentication required' >&2; exit 1");
        Assert.Contains("authentication required", Refusal(), StringComparison.Ordinal);
        Agy("echo 'Available models:'");
        Assert.Contains("`agy models` returned no models", Refusal(), StringComparison.Ordinal);
        // A failure is never cached.
        Agy("echo 'Available models:'; echo 'gemini-4-hydrogen-high  Gemini 4 Hydrogen (High)'");
        Assert.Equal(["gemini-4-hydrogen-high"], discovery.GetModels("antigravity"));
        File.Delete(script);
        Assert.Contains("agy", Refusal(), StringComparison.Ordinal);
    }

    [Fact]
    public void Antigravity_is_accepted_in_herdr_mode()
    {
        using var fixture = new JobFixture();
        var accept = new AcceptJob(fixture.Store, JobFixture.Operator, fixture.Limits, fixture.TestProfile,
            fixture.Admission, [BackendCatalog.Antigravity], Antigravity, launchMode: "herdr");

        var result = accept.Execute(new SubmitJobRequest("k", "task", null, false) { Backend = BackendCatalog.Antigravity, Model = "hydrogen" });

        Assert.Equal("accepted", result.Outcome);
        Assert.Equal("gemini-4-hydrogen-high", result.Job!.Model);
    }

    const string SolList = """{"models":[{"slug":"gpt-6.2-sol","supported_in_api":true,"visibility":"list"}]}""";
    const string NoCodexModels = """{"models":[]}""";
    const string PiList = "provider model context\nopenai-codex gpt-6-luna 1M\n";

    /// <summary>A CLI that prints the texts and exits: a <c>.cmd</c> file on Windows, a <c>sh</c> script elsewhere.</summary>
    static string FakeCli(TempStateDir dir, string name, string stdout = "", string stderr = "", int exit = 0, int delaySeconds = 0)
    {
        var output = dir.File(name + ".out");
        var error = dir.File(name + ".err");
        File.WriteAllText(output, stdout);
        File.WriteAllText(error, stderr);
        if (OperatingSystem.IsWindows())
        {
            var batch = dir.File(name + ".cmd");
            var wait = delaySeconds > 0 ? $"\"%SystemRoot%\\System32\\ping.exe\" -n {delaySeconds + 1} 127.0.0.1 >nul\r\n" : "";
            File.WriteAllText(batch, $"@echo off\r\n{wait}type \"{output}\"\r\ntype \"{error}\" 1>&2\r\nexit /b {exit}\r\n");
            return batch;
        }
        var script = dir.File(name);
        var sleep = delaySeconds > 0 ? $"sleep {delaySeconds}\n" : "";
        WriteScript(script, $"{sleep}cat '{output}'\ncat '{error}' >&2\nexit {exit}\n");
        return script;
    }

    static void WriteScript(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    static AcceptJob CodexAccept(JobFixture fixture, Func<string, IReadOnlyCollection<string>> discover) =>
        new(fixture.Store, JobFixture.Operator, fixture.Limits, fixture.TestProfile, fixture.Admission, ["codex"], discover);

    static JobResult SubmitCodex(AcceptJob accept, string key, string? model) =>
        accept.Execute(new SubmitJobRequest(key, "task", null, false) { Backend = "codex", Model = model });

    /// <summary>A real-agents headless daemon whose PATH holds the fake CLIs and then only the system folders.</summary>
    static async Task<SpikeRig> StartDaemonWithFakeClis(TempStateDir clis)
    {
        var rig = new SpikeRig();
        await rig.InitAsync();
        var profile = Path.Combine(rig.StateDir, "profile.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(profile))!;
        json["backend"] = "agents";
        json["test_profile"] = false;
        File.WriteAllText(profile, json.ToJsonString());
        using var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        port.Start();
        var webPort = ((System.Net.IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var mode = Path.Combine(rig.StateDir, "launch-mode.json");
        File.WriteAllText(mode, $$"""{"mode":"headless","web_port":{{webPort}}}""");
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(mode, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var path = OperatingSystem.IsWindows()
            ? string.Join(';', clis.Path, system, Path.GetDirectoryName(system), Path.Combine(system, "WindowsPowerShell", "v1.0"))
            : clis.Path + ":/usr/bin:/bin";
        await rig.StartDaemonWithEnvironmentAsync(new Dictionary<string, string> { ["PATH"] = path });
        return rig;
    }

    [Fact]
    public async Task Daemon_finds_cli_model_lists_from_its_path()
    {
        using var clis = new TempStateDir();
        FakeCli(clis, "codex", SolList);
        FakeCli(clis, "pi", PiList);
        using var rig = await StartDaemonWithFakeClis(clis);

        string? Catalog() => rig.DaemonLog.FirstOrDefault(line => line.Contains("model catalog: codex=", StringComparison.Ordinal));
        await Bounded.Until(() => Catalog() is not null, "model catalog line");

        var counts = Catalog()!.Split(' ');
        Assert.Contains("codex=1", counts);
        Assert.Contains("pi=1", counts);
    }

    [Fact]
    public async Task Sol_from_a_step_starts_codex_with_a_model_from_the_discovered_list()
    {
        using var clis = new TempStateDir();
        var list = clis.File("list.json");
        var args = clis.File("args");
        File.WriteAllText(list, SolList);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(clis.File("codex.cmd"), $"@echo off\r\nif \"%~1\"==\"debug\" goto list\r\nif not \"%~1\"==\"exec\" exit /b 0\r\n>\"{args}.tmp\" echo %*\r\n"
                + $"move /y \"{args}.tmp\" \"{args}\" >nul\r\nexit /b 0\r\n:list\r\ntype \"{list}\"\r\n");
        }
        else
        {
            WriteScript(clis.File("codex"), $"if [ \"$1\" = debug ]; then cat '{list}'; exit 0; fi\n[ \"$1\" = exec ] || exit 0\ncat >/dev/null\nprintf '%s\\n' \"$@\" > '{args}.tmp'\nmv '{args}.tmp' '{args}'\n");
        }
        using var rig = await StartDaemonWithFakeClis(clis);

        var accepted = await rig.ClientAsync("submit", "--key", "sol", "--instruction", "review", "--backend", "codex", "--model", "sol");

        Assert.True(accepted.Ok, accepted.Error);
        // On Windows the file can still be held for a moment after it appears.
        var written = await Bounded.Until<string>(() =>
        {
            try { return Task.FromResult<string?>(File.ReadAllText(args)); }
            catch (IOException) { return Task.FromResult<string?>(null); }
        }, "codex arguments");
        var words = written.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(word => word.Trim('"')).ToList();
        Assert.Equal("gpt-6.2-sol", words[Assert.Single(Enumerable.Range(0, words.Count), i => words[i] == "-m") + 1]);
        Assert.Equal("gpt-6.2-sol", accepted.Job!.Model);
    }

    [Theory]
    [InlineData("codex", "missing", UnreadableModelCollection.NotStarted)]
    [InlineData("pi", "missing", UnreadableModelCollection.NotStarted)]
    [InlineData("codex", "error", UnreadableModelCollection.ExitedWithError)]
    [InlineData("pi", "error", UnreadableModelCollection.ExitedWithError)]
    [InlineData("cursor", "error", UnreadableModelCollection.ExitedWithError)]
    [InlineData("codex", "error-on-stdout", UnreadableModelCollection.ExitedWithError)]
    [InlineData("codex", "slow", UnreadableModelCollection.NoAnswer)]
    [InlineData("pi", "slow", UnreadableModelCollection.NoAnswer)]
    [InlineData("codex", "empty", UnreadableModelCollection.NoModels)]
    [InlineData("pi", "empty", UnreadableModelCollection.NoModels)]
    [InlineData("pi", "no-models-message", UnreadableModelCollection.NoModels)]
    [InlineData("codex", "garbage", UnreadableModelCollection.Unreadable)]
    [InlineData("pi", "garbage", UnreadableModelCollection.Unreadable)]
    public async Task Unreadable_list_is_logged_with_backend_and_reason(string backend, string fault, string reason)
    {
        using var dir = new TempStateDir();
        var cli = fault switch
        {
            "missing" => dir.File("missing"),
            "error" => FakeCli(dir, "cli", "STDOUT-MARK", "STDERR-MARK token=SENTINEL-SECRET", exit: 3),
            "error-on-stdout" => FakeCli(dir, "cli",
                "HEAD-MARK " + string.Concat(Enumerable.Repeat("filler ", 430)) + "\ntoken=SENTINEL-SECRET TAIL-MARK", "  \n \n", exit: 3),
            "slow" => FakeCli(dir, "cli", delaySeconds: 30),
            "empty" => FakeCli(dir, "cli", backend == "pi" ? "provider model context\n" : NoCodexModels),
            "no-models-message" => FakeCli(dir, "cli", "No models available. Use /login to log into a provider.\n"),
            _ => FakeCli(dir, "cli", backend == "pi" ? "Please sign in\n" : "not json"),
        };
        var log = new List<string>();
        var limit = fault == "slow" ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(20);
        var discovery = new BackendModelDiscovery(limit, _ => cli, log: log.Add, piTimeout: limit);

        await discovery.Warm([backend]);
        var models = discovery.GetModels(backend);
        discovery.GetModels(backend);

        Assert.Empty(models);
        Assert.Equal(reason, Assert.IsType<UnreadableModelCollection>(models).Reason);
        var line = Assert.Single(log);
        Assert.Contains(backend, line, StringComparison.Ordinal);
        Assert.Contains(reason, line, StringComparison.Ordinal);
        if (fault.StartsWith("error", StringComparison.Ordinal))
        {
            Assert.Contains("exit code 3", line, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", line, StringComparison.Ordinal);
            Assert.DoesNotContain("SENTINEL-SECRET", line, StringComparison.Ordinal);
        }
        if (fault == "error")
        {
            Assert.Contains("STDERR-MARK", line, StringComparison.Ordinal);
            Assert.DoesNotContain("STDOUT-MARK", line, StringComparison.Ordinal);
        }
        if (fault == "error-on-stdout")
        {
            Assert.Contains("TAIL-MARK", line, StringComparison.Ordinal);
            Assert.DoesNotContain("HEAD-MARK", line, StringComparison.Ordinal);
            Assert.DoesNotContain('\n', line);
        }
    }

    [Fact]
    public void Lookup_survives_a_logger_that_throws()
    {
        using var dir = new TempStateDir();
        var cli = FakeCli(dir, "cli", exit: 1);
        var discovery = new BackendModelDiscovery(TimeSpan.FromSeconds(20), _ => cli, unknownTtl: TimeSpan.Zero,
            log: _ => throw new IOException("log is gone"));

        var failed = Assert.IsType<UnreadableModelCollection>(discovery.GetModels("codex"));
        FakeCli(dir, "cli", SolList);

        Assert.Equal(UnreadableModelCollection.ExitedWithError, failed.Reason);
        Assert.Equal(["gpt-6.2-sol"], discovery.GetModels("codex"));
    }

    [Theory]
    [InlineData("sol")]
    [InlineData("LUNA")]
    [InlineData("Terra")]
    [InlineData(" astra ")]
    public void Codex_short_name_with_an_empty_list_is_refused_before_a_job_exists(string model)
    {
        using var dir = new TempStateDir();
        using var fixture = new JobFixture();
        var cli = FakeCli(dir, "cli", "STDOUT-MARK", "STDERR-MARK", exit: 1);
        var accept = CodexAccept(fixture, new BackendModelDiscovery(TimeSpan.FromSeconds(20), _ => cli).GetModels);

        var refused = SubmitCodex(accept, "short", model);

        Assert.NotNull(refused.Error);
        Assert.Contains($"'{model.Trim()}'", refused.Error, StringComparison.Ordinal);
        Assert.Contains(UnreadableModelCollection.ExitedWithError, refused.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("STDERR-MARK", refused.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("STDOUT-MARK", refused.Error, StringComparison.Ordinal);
        Assert.Empty(fixture.List().Execute(new ListJobsRequest()).Page!.Jobs);
    }

    [Theory]
    [InlineData("gpt-6.2-sol", "gpt-6.2-sol", null)]
    [InlineData("high", "gpt-6.3-astra", "low")]
    [InlineData(null, null, null)]
    [InlineData("vendor/custom", "vendor/custom", null)]
    [InlineData("nova", "nova", null)]
    public void Codex_full_name_tier_and_blank_model_are_accepted_with_an_empty_list(string? requested, string? model, string? effort)
    {
        using var fixture = new JobFixture();
        var accept = CodexAccept(fixture, _ => new UnreadableModelCollection(UnreadableModelCollection.ExitedWithError));

        var accepted = SubmitCodex(accept, "full", requested);

        Assert.Null(accepted.Error);
        Assert.Equal((model, effort), (accepted.Job!.Model, accepted.Job.Effort));
        Assert.Single(fixture.List().Execute(new ListJobsRequest()).Page!.Jobs);
    }

    [Fact]
    public void Refused_short_name_is_accepted_after_the_list_can_be_read()
    {
        using var dir = new TempStateDir();
        using var fixture = new JobFixture();
        var cli = FakeCli(dir, "cli", exit: 1);
        var discovery = new BackendModelDiscovery(TimeSpan.FromSeconds(20), _ => cli, unknownTtl: TimeSpan.Zero);
        var accept = CodexAccept(fixture, discovery.GetModels);

        var refused = SubmitCodex(accept, "first", "sol");
        FakeCli(dir, "cli", SolList);
        var accepted = SubmitCodex(accept, "second", "sol");

        Assert.NotNull(refused.Error);
        Assert.Equal("gpt-6.2-sol", accepted.Job!.Model);
        Assert.Single(fixture.List().Execute(new ListJobsRequest()).Page!.Jobs);
    }

    [Fact]
    public async Task Submit_and_follow_up_tools_return_the_refusal()
    {
        using var fixture = new JobFixture();
        IReadOnlyCollection<string> catalog = ["sol"];
        var accept = CodexAccept(fixture, _ => catalog);
        var endpoint = new JobsEndpoint(accept, fixture.Get(), new FollowUpJob(fixture.Store, JobFixture.Operator, accept), fixture.List(),
            new StopJob(fixture.Store, JobFixture.Operator, _ => { }), DurabilityCheckpoints.None, () => { });
        IpcRequest Submit(string key) => new() { Op = IpcProtocol.JobSubmit, IdempotencyKey = key, Instruction = "task", Backend = "codex", Model = "sol" };

        var parent = endpoint.Handle(Submit("parent")).Job!;
        var backend = new ScriptedBackend(r =>
        [
            new BackendEvidence.Ack(r.Correlation),
            new BackendEvidence.Session(r.Correlation, "session-1"),
            new BackendEvidence.Result(r.Correlation, "done"),
            new BackendEvidence.EndOfOutput(),
        ]);
        using var dispatcher = new DispatchJob(fixture.Store, new BackendCatalog().Register("codex", () => backend), fixture.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        await dispatcher.RunAttemptAsync(fixture.Store.BeginNextAttempt()!, CancellationToken.None);
        var before = fixture.Store.GetJob(parent.JobId)!;
        Assert.Equal((JobStatus.Completed, "sol"), (before.Status, parent.Model));
        catalog = new UnreadableModelCollection(UnreadableModelCollection.NoAnswer);

        IpcRequest FollowUp(string key) => new() { Op = IpcProtocol.JobFollowUp, JobId = parent.JobId, Instruction = "again", IdempotencyKey = key };
        foreach (var request in new[]
        {
            Submit("new"), Submit("parent"), FollowUp("named") with { Model = "sol" }, FollowUp("effort") with { Effort = "low" },
        })
        {
            var result = JobsMcpBridge.ToolResult(endpoint.Handle(request));
            using var json = JsonDocument.Parse(((ModelContextProtocol.Protocol.TextContentBlock)Assert.Single(result.Content)).Text);

            Assert.True(result.IsError);
            Assert.False(json.RootElement.GetProperty("ok").GetBoolean());
            var error = json.RootElement.GetProperty("error").GetString()!;
            Assert.Contains("'sol'", error, StringComparison.Ordinal);
            Assert.Contains(UnreadableModelCollection.NoAnswer, error, StringComparison.Ordinal);
        }
        Assert.Single(fixture.List().Execute(new ListJobsRequest()).Page!.Jobs);
        Assert.Equal(before.Status, fixture.Store.GetJob(parent.JobId)!.Status);
        Assert.Equal("sol", fixture.Get().Execute(parent.JobId).Job!.Model);

        var inherited = endpoint.Handle(FollowUp("plain"));
        Assert.True(inherited.Ok, inherited.Error);
        Assert.Equal("sol", inherited.Job!.Model);
        Assert.Equal(2, fixture.List().Execute(new ListJobsRequest()).Page!.Jobs.Count);
    }
}
