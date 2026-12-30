using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class MultiRepositoryTests
{
    [Theory]
    [InlineData("https://github.com/o/r.git", "ssh://git@github.com/o/r.git")]
    [InlineData("https://x-access-token:SECRET@github.com/o/r.git", "https://user:SECRET@github.com/o/other.git")]
    [InlineData("ssh://user:SECRET@github.com/o/r.git", "ssh://user:SECRET@github.com/o/other.git")]
    [InlineData("http://user:SECRET@github.com/o/r.git", "http://user:SECRET@github.com/o/other.git")]
    public async Task Mapping_remote_refusal_names_both_remotes_and_remedy(string expected, string actual)
    {
        var item = new PRFactoryWorkItem { Id = Guid.NewGuid(), RepositoryId = Guid.NewGuid() };
        using var h = new ChainHarness(item);
        var secondaryId = Guid.NewGuid();
        h.AddSecondary(secondaryId);
        ChainHarness.Git(h.Repo, "remote", "set-url", "origin", actual);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PRFactoryRepositorySet.ParseAsync(item,
            [new RepositoryMapping(item.RepositoryId!.Value, h.Repo, Remote: expected),
                new RepositoryMapping(secondaryId, h.SecondaryRepo!)], "key"));
        Assert.Contains(item.RepositoryId.Value.ToString("D"), error.Message);
        Assert.Contains(expected.Replace("x-access-token:SECRET@", "").Replace("user:SECRET@", ""), error.Message);
        Assert.Contains(actual.Replace("git@", "").Replace("user:SECRET@", ""), error.Message);
        Assert.Contains("git remote set-url origin <url>", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.DoesNotContain("x-access-token", error.Message);
    }

    [Theory]
    [InlineData("https://github.com/o/r.git", "https://github.com/o/r")]
    [InlineData("https://x-access-token:SECRET@github.com/o/r.git", "https://user:SECRET@github.com/o/other.git")]
    [InlineData("ssh://user:SECRET@github.com/o/r.git", "ssh://user:SECRET@github.com/o/other.git")]
    [InlineData("http://user:SECRET@github.com/o/r.git", "http://user:SECRET@github.com/o/other.git")]
    public async Task Secondary_clone_refusal_names_both_remotes_and_remedy(string expected, string actual)
    {
        var item = new PRFactoryWorkItem { Id = Guid.NewGuid(), RepositoryId = Guid.NewGuid() };
        using var h = new ChainHarness(item);
        var secondaryId = Guid.NewGuid();
        h.AddSecondary(secondaryId);
        item.ContextJson = item.ContextJson!.Replace(h.SecondaryRemote!, expected, StringComparison.Ordinal);
        ChainHarness.Git(h.SecondaryRepo!, "remote", "set-url", "origin", actual);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PRFactoryRepositorySet.ParseAsync(item,
            [new RepositoryMapping(item.RepositoryId!.Value, h.Repo),
                new RepositoryMapping(secondaryId, h.SecondaryRepo!, Remote: actual)], "key"));
        Assert.Contains(secondaryId.ToString("D"), error.Message);
        Assert.Contains(expected.Replace("x-access-token:SECRET@", "").Replace("user:SECRET@", ""), error.Message);
        Assert.Contains(actual.Replace("user:SECRET@", ""), error.Message);
        Assert.Contains("Set origin and the mapping to exactly the PRFactory clone URL", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.DoesNotContain("x-access-token", error.Message);
    }

    [Theory]
    [InlineData("https::https://oauth2:SECRET@gitlab.example.com/team/repo.git", "https::https://gitlab.example.com/team/repo.git")]
    [InlineData("https::https://oauth2:%53%45%43%52%45%54@gitlab.example.com/team/repo.git", "https::https://gitlab.example.com/team/repo.git")]
    [InlineData("git+ssh://u:SECRET@h/r.git", "git+ssh://h/r.git")]
    [InlineData("ssh+git://u:SECRET@h/r.git", "ssh+git://h/r.git")]
    [InlineData("git+ssh://u:prefix@SECRET:tail@h/r.git", "git+ssh://h/r.git")]
    public async Task Secondary_clone_refusal_and_failure_payload_redact_transport_userinfo(string remote, string display)
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both"
        };
        using var h = new ChainHarness(item);
        var secondaryId = Guid.NewGuid();
        h.AddSecondary(secondaryId);
        item.ContextJson = item.ContextJson!.Replace(h.SecondaryRemote!, remote, StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PRFactoryRepositorySet.ParseAsync(item,
            [new RepositoryMapping(item.RepositoryId!.Value, h.Repo),
                new RepositoryMapping(secondaryId, h.SecondaryRepo!)], "key"));
        await h.TickAsync();
        var payload = Assert.Single(h.Server.Failures);
        var failure = System.Text.Json.JsonElement.Parse(payload).GetProperty("errorMessage").GetString()!;
        Assert.Contains("workspace preparation failed:", failure);
        Assert.Contains($"expected '{display}'", failure);
        Assert.DoesNotContain("SECRET", payload);
        Assert.DoesNotContain("%53%45%43%52%45%54", payload, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"expected '{display}'", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.DoesNotContain("%53%45%43%52%45%54", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.All(h.Logs, line =>
        {
            Assert.DoesNotContain("SECRET", line);
            Assert.DoesNotContain("%53%45%43%52%45%54", line, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_refusal_detail_reaches_PRFactory_failure_report_without_credentials(bool credentials)
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both"
        };
        using var h = new ChainHarness(item);
        var secondaryId = Guid.NewGuid();
        h.AddSecondary(secondaryId);
        var cloneUrl = credentials ? "https://x-access-token:SECRET@github.com/o/r.git" : "file://" + h.SecondaryRemote;
        item.ContextJson = item.ContextJson!.Replace(h.SecondaryRemote!, cloneUrl, StringComparison.Ordinal);
        await h.TickAsync();
        var payload = Assert.Single(h.Server.Failures);
        var failure = System.Text.Json.JsonElement.Parse(payload).GetProperty("errorMessage").GetString()!;
        Assert.Contains("workspace preparation failed:", failure);
        Assert.Contains(secondaryId.ToString("D"), failure);
        Assert.Contains($"expected '{cloneUrl.Replace("x-access-token:SECRET@", "")}'", failure);
        Assert.Contains($"actual '{h.SecondaryRemote}'", failure);
        Assert.Contains("Set origin and the mapping to exactly the PRFactory clone URL", failure);
        Assert.DoesNotContain("SECRET", failure);
        Assert.DoesNotContain("SECRET", payload);
        Assert.All(h.Logs, line => Assert.DoesNotContain("SECRET", line));
    }

    [Fact]
    public async Task Repository_set_refuses_missing_mapping_and_aliases_before_checkout_mutation()
    {
        var item = new PRFactoryWorkItem { Id = Guid.NewGuid(), RepositoryId = Guid.NewGuid() };
        using var h = new ChainHarness(item);
        var secondaryId = Guid.NewGuid();
        h.AddSecondary(secondaryId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => PRFactoryRepositorySet.ParseAsync(item,
            [new RepositoryMapping(item.RepositoryId!.Value, h.Repo)], "key"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PRFactoryRepositorySet.ParseAsync(item,
            [new RepositoryMapping(item.RepositoryId!.Value, h.Repo), new RepositoryMapping(secondaryId, h.Repo)], "key"));
        var entries = await PRFactoryRepositorySet.ParseAsync(item,
            [new RepositoryMapping(item.RepositoryId!.Value, h.Repo), new RepositoryMapping(secondaryId, h.SecondaryRepo!)], "key");
        Assert.Equal(2, entries.Length);
        // The item's base branch applies to the primary repository only.
        item.BaseBranch = "m5-mcp";
        var based = await PRFactoryRepositorySet.ParseAsync(item,
            [new RepositoryMapping(item.RepositoryId!.Value, h.Repo), new RepositoryMapping(secondaryId, h.SecondaryRepo!)], "key");
        Assert.Equal(["m5-mcp", "main"], based.Select(e => e.BaseBranch));
    }

    [Fact]
    public async Task Server_without_multi_repo_capability_keeps_old_version_and_refusal()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both"
        };
        using var h = new ChainHarness(item);
        h.AddSecondary(Guid.NewGuid());
        h.Server.MultiRepoSupported = false;
        await h.TickAsync();
        Assert.All(h.Server.PollQueries, q => Assert.Contains("workerVersion=1.0.0", q));
        Assert.Contains("multi-repository work items are unsupported", Assert.Single(h.Server.Failures));
        Assert.Null(new PRFactoryRepositorySetStore(h.Database).Get($"{ChainServer.Url}|{item.Id:D}"));
        Assert.Empty(h.Server.RepositoryResults);
    }

    [Fact]
    public async Task Conflict_in_second_repository_restores_first_local_base_refresh()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both"
        };
        using var h = new ChainHarness(item);
        h.AddSecondary(Guid.NewGuid());
        await h.TickAsync();
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var sets = new PRFactoryRepositorySet(new PRFactoryRepositorySetStore(h.Database), new PRFactoryWorkspace(h.Workspaces),
            new PRFactoryWorkspaceStore(h.Database), new PRFactoryHandoverStore(h.Database));
        var set = sets.Get(key)!;
        var second = new PRFactoryWorkspaceStore(h.Database).Get(set.Members[1].WorkspaceKey)!;
        var originalPrimary = JobWorktree.Head(new PRFactoryWorkspaceStore(h.Database).Get(key)!.LeadPath);
        var localSecondary = ChainHarness.Commit(second.LeadPath, "base.txt", "local edit");
        ChainHarness.Commit(h.Repo, "later.txt", "moved primary");
        ChainHarness.Git(h.Repo, "push", "origin", "main");
        ChainHarness.Commit(h.SecondaryRepo!, "base.txt", "remote edit");
        ChainHarness.Git(h.SecondaryRepo!, "push", "origin", "main");
        new PRFactoryRepositorySetStore(h.Database).FinishRefresh(key, "restored");
        foreach (var entry in set.Members) { new PRFactoryHandoverStore(h.Database).FinishRefresh(entry.WorkspaceKey, "restored"); }
        var results = await sets.RefreshAsync(set, null);
        Assert.False(results[^1].Result.AgentMayRun);
        Assert.Contains("base.txt", results[^1].Result.ConflictingPaths);
        Assert.Equal(originalPrimary, JobWorktree.Head(new PRFactoryWorkspaceStore(h.Database).Get(key)!.LeadPath));
        Assert.Equal(localSecondary, JobWorktree.Head(second.LeadPath));
        // The rolled-back primary must not be reported as refreshed.
        Assert.False(results[0].Result.AgentMayRun);
        Assert.Equal("None", results[0].Result.Action);
        Assert.Equal(originalPrimary, results[0].Result.HeadSha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_repository_uses_its_own_shared_commit_and_a_real_conflict_restores_all(bool conflict)
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both"
        };
        using var h = new ChainHarness(item);
        h.AddSecondary(Guid.NewGuid());
        await h.TickAsync();
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var workspaces = new PRFactoryWorkspaceStore(h.Database);
        var sets = new PRFactoryRepositorySet(new PRFactoryRepositorySetStore(h.Database), new PRFactoryWorkspace(h.Workspaces),
            workspaces, new PRFactoryHandoverStore(h.Database));
        var set = sets.Get(key)!;
        var first = workspaces.Get(key)!;
        var second = workspaces.Get(set.Members[1].WorkspaceKey)!;
        // Each lead takes a newer base of two commits on one line, then adds its ticket commit.
        string MoveAndContinue(string repo, string lead)
        {
            ChainHarness.Commit(repo, "base.txt", "first");
            var newer = ChainHarness.Commit(repo, "base.txt", "second");
            ChainHarness.Git(repo, "push", "origin", "main");
            ChainHarness.Git(lead, "fetch", "origin", "main");
            ChainHarness.Git(lead, "reset", "--hard", newer);
            return ChainHarness.Commit(lead, "base.txt", "ticket edit");
        }
        var firstHead = MoveAndContinue(h.Repo, first.LeadPath);
        var secondHead = MoveAndContinue(h.SecondaryRepo!, second.LeadPath);
        ChainHarness.Commit(h.SecondaryRepo!, conflict ? "base.txt" : "later.txt", "remote edit");
        ChainHarness.Git(h.SecondaryRepo!, "push", "origin", "main");
        new PRFactoryRepositorySetStore(h.Database).FinishRefresh(key, "restored");
        foreach (var entry in set.Members) { new PRFactoryHandoverStore(h.Database).FinishRefresh(entry.WorkspaceKey, "restored"); }

        var results = await sets.RefreshAsync(set, null);

        Assert.Equal(firstHead, JobWorktree.Head(first.LeadPath));
        if (conflict)
        {
            Assert.All(results, r => Assert.False(r.Result.AgentMayRun));
            Assert.Contains("base.txt", results[^1].Result.ConflictingPaths);
            Assert.Equal(secondHead, JobWorktree.Head(second.LeadPath));
            Assert.Equal(first.BaseSha, workspaces.Get(key)!.BaseSha);
            Assert.Equal(second.BaseSha, workspaces.Get(second.Key)!.BaseSha);
        }
        else
        {
            Assert.All(results, r => Assert.True(r.Result.AgentMayRun));
            Assert.Equal(["None", "Rebased"], results.Select(r => r.Result.Action));
        }
    }

    [Fact]
    public async Task Interrupted_refresh_recovery_never_resets_a_switched_lead_branch()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both"
        };
        using var h = new ChainHarness(item);
        h.AddSecondary(Guid.NewGuid());
        await h.TickAsync();
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var store = new PRFactoryRepositorySetStore(h.Database);
        var sets = new PRFactoryRepositorySet(store, new PRFactoryWorkspace(h.Workspaces),
            new PRFactoryWorkspaceStore(h.Database), new PRFactoryHandoverStore(h.Database));
        var lead = new PRFactoryWorkspaceStore(h.Database).Get(key)!;
        store.BeginRefresh(key, [new(key, lead.BaseSha!, lead.StartingSha!, lead.StartingSha!, lead.BaseSha)]);
        ChainHarness.Git(lead.LeadPath, "checkout", "-b", "someone-else");
        var foreign = ChainHarness.Commit(lead.LeadPath, "foreign.txt", "not ATF's");
        await Assert.ThrowsAsync<InvalidOperationException>(() => sets.RecoverRefreshAsync(key));
        Assert.Equal(foreign, ChainHarness.Git(lead.LeadPath, "rev-parse", "refs/heads/someone-else"));
        Assert.Equal("pending", store.Refresh(key)!.State);
    }

    [Fact]
    public async Task Working_turn_off_its_branch_in_a_secondary_repository_continues()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both"
        };
        using var h = new ChainHarness(item);
        h.AddSecondary(Guid.NewGuid());
        await h.TickAsync();
        var (lead, run) = h.StartOne();
        var manifest = lead.Instruction.Split("PRFACTORY_WORKSPACE_MANIFEST=")[1].Split('\n')[0].Trim();
        var checkouts = System.Text.Json.JsonElement.Parse(File.ReadAllText(manifest)).EnumerateArray()
            .Select(e => e.GetProperty("LeadPath").GetString()!).ToArray();
        var secondary = checkouts.Single(p => p != lead.Cwd);
        ChainHarness.Git(secondary, "checkout", "--detach");

        await h.TickAsync();
        Assert.Empty(h.Server.Failures);

        h.Store.Complete(run, "done");
        await h.TickAsync();

        var error = System.Text.Json.JsonElement.Parse(Assert.Single(h.Server.Failures)).GetProperty("errorMessage").GetString()!;
        Assert.Contains(secondary, error);
        Assert.DoesNotContain($"The existing lead workspace {lead.Cwd} cannot", error);
    }

    [Fact]
    public async Task Read_only_secondary_started_from_continuation_is_skipped_not_refused()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit primary, read secondary"
        };
        using var h = new ChainHarness(item);
        var secondaryId = Guid.NewGuid();
        h.AddSecondary(secondaryId);
        ChainHarness.Git(h.SecondaryRepo!, "checkout", "-b", "prior");
        var prior = ChainHarness.Commit(h.SecondaryRepo!, "prior.txt", "earlier phase");
        ChainHarness.Git(h.SecondaryRepo!, "push", "origin", "prior");
        ChainHarness.Git(h.SecondaryRepo!, "checkout", "main");
        h.Server.Item.ContextJson = "{\"repositories\":{\"secondary\":[{\"id\":\"" + secondaryId.ToString("D")
            + "\",\"cloneUrl\":\"" + h.SecondaryRemote + "\",\"defaultBranch\":\"main\",\"readOnly\":true,"
            + "\"startFromBranch\":\"prior\",\"startCommitSha\":\"" + prior + "\"}]}}";
        await h.TickAsync();
        h.RunQueued(job => ChainHarness.Commit(job.Cwd!, "primary.txt", "changed"));
        await h.TickAsync();
        var outcomes = Assert.Single(h.Server.Completions).GetProperty("repositoryResults");
        var secondary = outcomes.EnumerateArray().Single(r => r.GetProperty("repositoryId").GetGuid() == secondaryId);
        Assert.Equal(1, secondary.GetProperty("pushState").GetInt32());
        Assert.Equal("read-only repository", secondary.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Single_repository_planning_without_committed_basis_still_completes()
    {
        using var dir = new AgentTeamForge.Tests.Support.TempStateDir();
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Planning",
            RepositoryId = Guid.NewGuid(),
            TicketArtefactFolder = "docs/PRF-8"
        };
        Directory.CreateDirectory(Path.Combine(dir.Path, "docs/PRF-8"));
        File.WriteAllText(Path.Combine(dir.Path, "docs/PRF-8/plan.md"), "Plan");
        var files = await PRFactoryArtefacts.CollectAsync(item, dir.Path, null, CancellationToken.None);
        Assert.Contains(files, f => f.FileName == "plan.md");
        Assert.DoesNotContain(files, f => f.Kind == "plan-basis");
        await Assert.ThrowsAsync<InvalidDataException>(() => PRFactoryArtefacts.CollectAsync(item, dir.Path, null,
            CancellationToken.None, [(item.RepositoryId!.Value, "primary", dir.Path, null, null)]));
    }

    [Fact]
    public async Task Planning_basis_is_the_workspace_base_not_the_head_after_plan_docs_were_committed()
    {
        using var dir = new AgentTeamForge.Tests.Support.TempStateDir();
        ChainHarness.Git(dir.Path, "init", "-b", "main");
        File.WriteAllText(Path.Combine(dir.Path, "base.txt"), "base");
        ChainHarness.Git(dir.Path, "add", "--", "base.txt");
        ChainHarness.Git(dir.Path, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-m", "base");
        var baseSha = ChainHarness.Git(dir.Path, "rev-parse", "HEAD").Trim();
        var item = new PRFactoryWorkItem { Id = Guid.NewGuid(), Type = "Planning", RepositoryId = Guid.NewGuid(), TicketArtefactFolder = "docs/PRF-9" };
        Directory.CreateDirectory(Path.Combine(dir.Path, "docs/PRF-9"));
        File.WriteAllText(Path.Combine(dir.Path, "docs/PRF-9/plan.md"), "Plan");
        ChainHarness.Git(dir.Path, "add", "--", "docs/PRF-9/plan.md");
        ChainHarness.Git(dir.Path, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-m", "plan");
        Assert.NotEqual(baseSha, ChainHarness.Git(dir.Path, "rev-parse", "HEAD").Trim());

        var files = await PRFactoryArtefacts.CollectAsync(item, dir.Path, null, CancellationToken.None, null, baseSha, "main");
        using var basis = System.Text.Json.JsonDocument.Parse(files.Single(f => f.Kind == "plan-basis").Content);
        var repository = basis.RootElement.GetProperty("repositories")[0];
        Assert.Equal(baseSha, repository.GetProperty("headSha").GetString());
        Assert.Equal<string>(["base.txt"], [.. repository.GetProperty("paths").EnumerateArray().Select(p => p.GetString()!)]);
    }

    [Fact]
    public async Task Second_push_denied_then_restart_retries_only_unresolved_repository_and_completes_once()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both repositories",
            TicketArtefactFolder = "docs/PRF-8"
        };
        using var h = new ChainHarness(item);
        h.AddSecondary(Guid.NewGuid());
        await h.TickAsync();
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var set = new PRFactoryRepositorySetStore(h.Database).Get(key)!;
        Assert.Equal(2, set.Members.Length);
        Assert.True(File.Exists(set.ManifestPath));
        var secondary = new PRFactoryWorkspaceStore(h.Database).Get(set.Members[1].WorkspaceKey)!;
        h.RunQueued(job =>
        {
            ChainHarness.Commit(job.Cwd!, "primary.txt", "primary work");
            ChainHarness.Commit(secondary.LeadPath, "secondary.txt", "secondary work");
        });
        var deny = Path.Combine(h.SecondaryRemote!, "hooks", "pre-receive");
        FakeExecutable.Write(deny, "#!/bin/sh\nexit 1\n");
        await h.TickAsync();
        var branch = $"prfactory/{item.Id:D}";
        var firstHead = h.RemoteHead(branch);
        Assert.NotNull(firstHead);
        Assert.Null(ChainHarness.Git(h.SecondaryRepo!, "ls-remote", h.SecondaryRemote!, "refs/heads/" + branch)
            .NullIfEmpty());
        Assert.Empty(h.Server.Completions);
        Assert.Contains(h.Server.RepositoryResults, r => r.GetProperty("repositoryId").GetGuid() == h.SecondaryId
            && r.GetProperty("pushState").GetInt32() == 3);
        File.Delete(deny);
        // Tick constructs fresh connector/store objects over the same database, as a daemon restart does.
        await h.TickAsync();
        Assert.Equal(firstHead, h.RemoteHead(branch));
        Assert.Equal(ChainHarness.Git(secondary.LeadPath, "rev-parse", "HEAD"),
            ChainHarness.Git(h.SecondaryRepo!, "ls-remote", h.SecondaryRemote!, "refs/heads/" + branch).Split('\t')[0]);
        var completion = Assert.Single(h.Server.Completions);
        Assert.Equal(2, completion.GetProperty("repositoryResults").GetArrayLength());
        Assert.Equal("completed", h.Teams.Get(ChainServer.Url, item.Id)!.State);
    }

    [Fact]
    public async Task Changed_remote_invalidates_prior_pushed_result_without_force_rollback()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both repositories"
        };
        using var h = new ChainHarness(item);
        h.AddSecondary(Guid.NewGuid());
        await h.TickAsync();
        var set = new PRFactoryRepositorySetStore(h.Database).Get($"{ChainServer.Url}|{item.Id:D}")!;
        var secondary = new PRFactoryWorkspaceStore(h.Database).Get(set.Members[1].WorkspaceKey)!;
        h.RunQueued(job =>
        {
            ChainHarness.Commit(job.Cwd!, "primary.txt", "primary work");
            ChainHarness.Commit(secondary.LeadPath, "secondary.txt", "secondary work");
        });
        var deny = Path.Combine(h.SecondaryRemote!, "hooks", "pre-receive");
        FakeExecutable.Write(deny, "#!/bin/sh\nexit 1\n");
        await h.TickAsync();
        var branch = $"prfactory/{item.Id:D}";
        Assert.NotNull(h.RemoteHead(branch));
        File.Delete(deny);
        // Another actor replaces the primary remote branch. ATF must retain it and stop.
        ChainHarness.Git(h.Repo, "push", "--force", "origin", "main:refs/heads/" + branch);
        var changedRemote = h.RemoteHead(branch);
        await h.TickAsync();
        Assert.Equal(changedRemote, h.RemoteHead(branch));
        Assert.Empty(h.Server.Completions);
        Assert.Contains(h.Server.RepositoryResults, r => r.GetProperty("repositoryId").GetGuid() == item.RepositoryId
            && r.GetProperty("pushState").GetInt32() == 3);
    }

    [Fact]
    public async Task Unchanged_secondary_is_skipped_with_reason()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit primary"
        };
        using var h = new ChainHarness(item);
        h.AddSecondary(Guid.NewGuid());
        await h.TickAsync();
        h.RunQueued(job => ChainHarness.Commit(job.Cwd!, "primary.txt", "changed"));
        await h.TickAsync();
        var outcomes = Assert.Single(h.Server.Completions).GetProperty("repositoryResults");
        var secondary = outcomes.EnumerateArray().Single(r => r.GetProperty("repositoryId").GetGuid() == h.SecondaryId);
        Assert.Equal(1, secondary.GetProperty("pushState").GetInt32());
        Assert.Equal("unchanged repository", secondary.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_conflict_in_one_repository_reports_its_files_and_its_checked_head()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Edit both",
        };
        using var h = new ChainHarness(item);
        var secondaryId = Guid.NewGuid();
        h.AddSecondary(secondaryId);
        var secondaryBase = ChainHarness.Git(h.SecondaryRepo!, "rev-parse", "HEAD");
        ChainHarness.Git(h.Repo, "checkout", "-b", "ticket");
        var primaryTicket = ChainHarness.Commit(h.Repo, "work.txt", "primary ticket");
        ChainHarness.Git(h.Repo, "push", "origin", "ticket");
        ChainHarness.Git(h.Repo, "checkout", "main");
        ChainHarness.Git(h.SecondaryRepo!, "checkout", "-b", "ticket");
        var secondaryTicket = ChainHarness.Commit(h.SecondaryRepo!, "base.txt", "secondary ticket");
        ChainHarness.Git(h.SecondaryRepo!, "push", "origin", "ticket");
        ChainHarness.Git(h.SecondaryRepo!, "checkout", "main");
        ChainHarness.Commit(h.SecondaryRepo!, "base.txt", "remote edit");
        ChainHarness.Git(h.SecondaryRepo!, "push", "origin", "main");
        item.Continuation = new("ticket", primaryTicket);
        item.BaseSnapshot = new("main", h.BaseSha);
        item.ContextJson = item.ContextJson!.Replace("\"defaultBranch\":\"main\"", "\"defaultBranch\":\"main\",\"baseCommitSha\":\""
            + secondaryBase + "\",\"startFromBranch\":\"ticket\",\"startCommitSha\":\"" + secondaryTicket + "\"", StringComparison.Ordinal);

        await h.TickAsync();

        var report = Assert.Single(h.Server.RepositoryResults, r => r.GetProperty("repositoryId").GetGuid() == secondaryId);
        Assert.Equal(secondaryTicket, report.GetProperty("headCommitSha").GetString());
        Assert.Equal(3, report.GetProperty("refreshAction").GetInt32());
        var conflict = Assert.Single(h.Server.BaseConflicts);
        Assert.Equal(secondaryId, Assert.Single(conflict.GetProperty("repositoryIds").EnumerateArray()).GetGuid());
        Assert.Equal("base.txt", Assert.Single(conflict.GetProperty("conflictingPaths").EnumerateArray()).GetString());
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var store = new PRFactoryRepositorySetStore(h.Database);
        Assert.Equal("conflict", store.Refresh(key)!.State);

        var sets = new PRFactoryRepositorySet(store, new PRFactoryWorkspace(h.Workspaces), new PRFactoryWorkspaceStore(h.Database),
            new PRFactoryHandoverStore(h.Database));
        var moved = await sets.RefreshAsync(sets.Get(key)!, new string('1', 40));
        Assert.All(moved, result => Assert.False(result.Result.AgentMayRun));
        Assert.Equal("restored", store.Refresh(key)!.State);
    }
}

static class MultiRepositoryTestText
{
    public static string? NullIfEmpty(this string value) => value.Length == 0 ? null : value;
}
