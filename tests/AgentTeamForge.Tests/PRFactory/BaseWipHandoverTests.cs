using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class BaseWipHandoverTests
{
    [Fact]
    public async Task Wip_cleanup_refuses_a_rewritten_push_destination()
    {
        using var h = new ChainHarness(new PRFactoryWorkItem { Id = Guid.NewGuid() });
        const string branch = "wip/machine/PRF-42";
        ChainHarness.Git(h.Repo, "push", "origin", h.BaseSha + ":refs/heads/" + branch);
        var rewritten = Path.Combine(Path.GetDirectoryName(h.Remote)!, "rewritten.git");
        ChainHarness.Git(h.Repo, "clone", "--bare", h.Remote, rewritten);
        ChainHarness.Git(h.Repo, "config", "url." + rewritten + ".pushInsteadOf", h.Remote);
        Assert.Equal(h.Remote, ChainHarness.Git(h.Repo, "remote", "get-url", "origin"));
        Assert.Equal(rewritten, ChainHarness.Git(h.Repo, "remote", "get-url", "--push", "origin"));

        var skipped = await AgentTeamForge.Business.Features.Jobs.WipPublisher.DeleteAsync(
            h.Repo, h.Remote, branch, TestContext.Current.CancellationToken);

        Assert.NotNull(skipped);
        Assert.Equal(h.BaseSha, h.RemoteHead(branch));
        Assert.Equal(h.BaseSha, ChainHarness.Git(h.Repo, "--git-dir=" + rewritten, "rev-parse", "refs/heads/" + branch));
    }

    [Fact]
    public async Task Adoption_fences_when_acceptance_release_id_differs_from_claim()
    {
        var repository = Guid.NewGuid();
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            RepositoryId = repository,
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Continue",
            HandoverReleaseId = "release-1",
            HandoverRepositoryId = repository
        };
        using var h = new ChainHarness(item);
        item.HandoverBaseCommitSha = h.BaseSha;
        item.StartFromBranch = "wip/source/PRF-42";
        item.StartCommitSha = h.BaseSha;
        h.Server.BaseWipSupported = true;
        h.Server.AcceptanceReleaseIdOverride = "release-2";

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Empty(h.Teams.MemberJobs(ChainServer.Url, item.Id));
        Assert.Equal("reconciliation_needed", h.Teams.Get(ChainServer.Url, item.Id)!.AcceptanceState);
    }

    [Fact]
    public async Task Adoption_refuses_moved_wip_tip_even_with_a_recorded_release()
    {
        var repository = Guid.NewGuid();
        var branch = "wip/source/PRF-42";
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = repository,
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Continue",
            StartFromBranch = branch,
            HandoverReleaseId = "release-1",
            HandoverRepositoryId = repository
        };
        using var h = new ChainHarness(item);
        item.StartCommitSha = h.BaseSha;
        item.HandoverBaseCommitSha = h.BaseSha;
        ChainHarness.Git(h.Repo, "push", "origin", h.BaseSha + ":refs/heads/" + branch);
        var moved = ChainHarness.Commit(h.Repo, "later.txt", "later");
        ChainHarness.Git(h.Repo, "push", "origin", moved + ":refs/heads/" + branch);
        h.Server.BaseWipSupported = true;

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Empty(h.Teams.MemberJobs(ChainServer.Url, item.Id));
        Assert.Single(h.Server.Failures);
        Assert.Equal(moved, h.RemoteHead(branch));
    }

    [Fact]
    public async Task Failed_wip_push_with_unreachable_failure_report_backs_off_instead_of_retrying_every_tick()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Work"
        };
        using var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        h.Server.WipFailureReportStatus = System.Net.HttpStatusCode.InternalServerError;
        var hook = Path.Combine(h.Remote, "hooks", "pre-receive");
        FakeExecutable.Write(hook, "#!/bin/sh\nexit 1\n");
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var (lead, _) = h.StartOne();
        ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");

        // A new head retries at once: the push fails and its failure report gets a 500.
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var reports = h.Server.WipReports.Count;
        var logged = h.Logs.Count(line => line.Contains("WIP publication failed"));
        Assert.True(logged >= 1);
        Assert.Contains(h.Logs, line => line.Contains("WIP failure report not delivered"));

        // The same head is then deferred by the backoff: no push, no report, no log per tick.
        for (var tick = 0; tick < 3; tick++)
        {
            await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        }

        Assert.Equal(reports, h.Server.WipReports.Count);
        Assert.Equal(logged, h.Logs.Count(line => line.Contains("WIP publication failed")));
    }

    [Fact]
    public async Task Stopped_base_refresh_is_checked_again_only_after_a_wait_and_the_agent_starts_when_the_conflict_is_gone()
    {
        using var h = ConflictingContinuation();
        var item = h.Server.Item;
        var clock = new MessageInterruptTests.TestClock();
        Task Tick(int times = 1) => TickBaseWip(h, clock, times);

        await Tick(4);
        Assert.Single(h.Server.BaseConflicts);
        Assert.Single(h.Server.RepositoryResults);
        clock.Advance(TimeSpan.FromSeconds(14));
        await Tick();
        Assert.Single(h.Server.BaseConflicts);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Tick(2);
        Assert.Equal(2, h.Server.BaseConflicts.Count);
        Assert.Equal(2, h.Server.RepositoryResults.Count);
        Assert.Empty(h.Teams.MemberJobs(ChainServer.Url, item.Id));

        ChainHarness.Git(h.Repo, "reset", "--hard", h.BaseSha);
        ChainHarness.Git(h.Repo, "push", "--force", "origin", "main");
        clock.Advance(TimeSpan.FromSeconds(30));
        await Tick();
        Assert.Single(h.Teams.MemberJobs(ChainServer.Url, item.Id));
        Assert.Equal(2, h.Server.BaseConflicts.Count);
    }

    [Fact]
    public async Task A_retry_of_a_cancelled_item_does_not_inherit_the_wait_of_the_stopped_base_refresh()
    {
        using var h = ConflictingContinuation();
        var item = h.Server.Item;
        var clock = new MessageInterruptTests.TestClock();

        await TickBaseWip(h, clock);
        Assert.Single(h.Server.BaseConflicts);
        h.Server.Status = 5;
        await TickBaseWip(h, clock, 3);
        Assert.Equal("failed", h.Teams.Get(ChainServer.Url, item.Id)!.State);

        ChainHarness.Git(h.Repo, "reset", "--hard", h.BaseSha);
        ChainHarness.Git(h.Repo, "push", "--force", "origin", "main");
        h.Server.Requeue();
        item.AttemptCount = 2;
        await TickBaseWip(h, clock, 2);

        Assert.Single(h.Teams.MemberJobs(ChainServer.Url, item.Id));
    }

    [Fact]
    public async Task Blocked_ticket_that_contains_the_current_base_starts_at_the_next_automatic_check()
    {
        using var h = ContinuationOnNewerBase(out var item, out var current);
        var clock = new MessageInterruptTests.TestClock();
        var moved = false;
        h.Server.Intercept = request =>
        {
            if (!moved && request.RequestUri!.AbsolutePath.EndsWith("/handover-request", StringComparison.Ordinal))
            {
                moved = true;
                ChainHarness.Commit(h.Repo, "base.txt", "remote edit");
                ChainHarness.Git(h.Repo, "push", "origin", "main");
            }
            return null;
        };
        await TickBaseWip(h, clock, 4);
        Assert.Single(h.Server.BaseConflicts);
        Assert.Empty(h.Teams.MemberJobs(ChainServer.Url, item.Id));

        ChainHarness.Git(h.Repo, "reset", "--hard", current);
        ChainHarness.Git(h.Repo, "push", "--force", "origin", "main");
        clock.Advance(TimeSpan.FromSeconds(15));
        await TickBaseWip(h, clock);

        Assert.Single(h.Teams.MemberJobs(ChainServer.Url, item.Id));
        Assert.Single(h.Server.BaseConflicts);
        Assert.Equal(0, h.Server.RepositoryResults.Last().GetProperty("refreshAction").GetInt32());
    }

    [Fact]
    public async Task Wip_report_after_a_start_without_a_rebase_counts_only_ticket_commits()
    {
        using var h = ContinuationOnNewerBase(out _, out var current);
        var clock = new MessageInterruptTests.TestClock();
        await TickBaseWip(h, clock);
        var (lead, _) = h.StartOne();
        var head = ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");

        await TickBaseWip(h, clock);

        var report = Assert.Single(h.Server.WipReports, r => r.GetProperty("headSha").GetString() == head);
        Assert.Equal(2, report.GetProperty("commitCount").GetInt32());
        Assert.Equal(current, report.GetProperty("baseCommitSha").GetString());
    }

    /// <summary>A continuation with one commit on a base two commits newer than the recorded one.</summary>
    static ChainHarness ContinuationOnNewerBase(out PRFactoryWorkItem item, out string current)
    {
        item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AttemptCount = 1,
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Continue",
            StartFromBranch = "implementation"
        };
        var h = new ChainHarness(item);
        ChainHarness.Commit(h.Repo, "base.txt", "first");
        current = ChainHarness.Commit(h.Repo, "base.txt", "second");
        ChainHarness.Git(h.Repo, "push", "origin", "main");
        ChainHarness.Git(h.Repo, "checkout", "-b", "implementation");
        item.StartCommitSha = ChainHarness.Commit(h.Repo, "base.txt", "prior edit");
        ChainHarness.Git(h.Repo, "push", "origin", "implementation");
        ChainHarness.Git(h.Repo, "checkout", "main");
        item.BaseSnapshot = new("main", h.BaseSha);
        h.Server.BaseWipSupported = true;
        return h;
    }

    /// <summary>A continuation whose base gets a conflicting commit on the first pass, so its refresh stops.</summary>
    static ChainHarness ConflictingContinuation()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AttemptCount = 1,
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Continue",
            StartFromBranch = "implementation"
        };
        var h = new ChainHarness(item);
        ChainHarness.Git(h.Repo, "checkout", "-b", "implementation");
        item.StartCommitSha = ChainHarness.Commit(h.Repo, "base.txt", "prior edit");
        ChainHarness.Git(h.Repo, "push", "origin", "implementation");
        ChainHarness.Git(h.Repo, "checkout", "main");
        h.Server.BaseWipSupported = true;
        var moved = false;
        h.Server.Intercept = request =>
        {
            // The base moves after the workspace is prepared and before it is refreshed.
            if (!moved && request.RequestUri!.AbsolutePath.EndsWith("/handover-request", StringComparison.Ordinal))
            {
                moved = true;
                ChainHarness.Commit(h.Repo, "base.txt", "remote edit");
                ChainHarness.Git(h.Repo, "push", "origin", "main");
            }
            return null;
        };
        return h;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_conflict_report_has_the_checked_head(bool continuation)
    {
        using var h = ConflictingContinuation();
        var item = h.Server.Item;
        var ticketCommit = item.StartCommitSha!;
        if (continuation)
        {
            item.Continuation = new("implementation", ticketCommit);
            item.StartFromBranch = item.StartCommitSha = null;
        }

        await TickBaseWip(h, new MessageInterruptTests.TestClock());

        var report = Assert.Single(h.Server.RepositoryResults);
        Assert.Equal(ticketCommit, report.GetProperty("headCommitSha").GetString());
        Assert.Equal(3, report.GetProperty("refreshAction").GetInt32());
        var key = $"{ChainServer.Url}|{item.Id:D}";
        Assert.Equal(ticketCommit, ChainHarness.Git(h.Workspaces.Get(key)!.LeadPath, "rev-parse", "HEAD"));
        Assert.Equal("conflict", new PRFactoryHandoverStore(h.Database).Refresh(key)!.State);
    }

    public static TheoryData<string> OtherTypes() => new(Enum.GetNames<PRFactoryWorkItemType>().Where(name => name
        is not (nameof(PRFactoryWorkItemType.ConflictResolution) or nameof(PRFactoryWorkItemType.ConflictReview)
            or nameof(PRFactoryWorkItemType.PullRequestCreate))));

    [Theory]
    [MemberData(nameof(OtherTypes))]
    public async Task Every_other_type_still_runs_the_base_check(string type)
    {
        using var h = ConflictingContinuation();
        h.Server.Item.Type = type;

        await TickBaseWip(h, new MessageInterruptTests.TestClock());

        Assert.Equal(3, Assert.Single(h.Server.RepositoryResults).GetProperty("refreshAction").GetInt32());
        Assert.Equal("conflict", new PRFactoryHandoverStore(h.Database).Refresh($"{ChainServer.Url}|{h.Server.Item.Id:D}")!.State);
        Assert.Empty(h.Teams.MemberJobs(ChainServer.Url, h.Server.Item.Id));
    }

    static async Task TickBaseWip(ChainHarness h, TimeProvider clock, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            await h.Adapter(baseWip: true, clock: clock).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Failed_wip_push_reports_the_git_error_text_and_the_agent_keeps_running()
    {
        const string sentence = "Git push failed; WIP workspace retained.";
        using var h = new ChainHarness(Work("Implementation"));
        h.Server.BaseWipSupported = true;
        var hook = Path.Combine(h.Remote, "hooks", "pre-receive");
        // The second credential starts before the 2000-character limit of the reported text and ends after it.
        FakeExecutable.Write(hook, "#!/bin/sh\ncat >&2 <<'EOT'\nATF-HOOK-REFUSAL\n"
            + "https://h.example/r.git?access_token=QUERYSECRET\n"
            + new string('a', 1500) + "\n"
            + "https://u:" + string.Concat(Enumerable.Repeat("USERSECRET", 100)) + "@h.example/r.git\n"
            + new string('b', 3000) + "\nEOT\nexit 1\n");
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var (lead, _) = h.StartOne();
        var head = ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);

        var report = Assert.Single(h.Server.WipReports, r => r.GetProperty("headSha").GetString() == head);
        Assert.False(report.GetProperty("succeeded").GetBoolean());
        var message = report.GetProperty("failureMessage").GetString()!;
        Assert.Contains(sentence + " ", message);
        var text = message[(message.IndexOf(sentence, StringComparison.Ordinal) + sentence.Length + 1)..];
        Assert.Contains("ATF-HOOK-REFUSAL", text);
        foreach (var output in h.Server.WipReports.Select(r => r.GetRawText()).Concat(h.Logs))
        {
            Assert.DoesNotContain("QUERYSECRET", output);
            Assert.DoesNotContain("USERSECRET", output);
        }
        Assert.EndsWith("...", text);
        Assert.True(text.Length <= 2003, $"{text.Length} characters");
        Assert.Equal(JobStatus.Running, h.Store.GetJob(lead.JobId)!.Status);
        Assert.Empty(h.Server.Failures);
        Assert.Empty(h.Server.Completions);
    }

    [Fact]
    public async Task A_local_pre_push_hook_that_prints_an_authorization_header_does_not_leak_it()
    {
        using var h = new ChainHarness(Work("Implementation"));
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var (lead, _) = h.StartOne();
        var head = ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");
        // Ask git where the linked lead worktree resolves its hooks.
        var hooks = ChainHarness.Git(lead.Cwd!, "rev-parse", "--path-format=absolute", "--git-path", "hooks");
        Directory.CreateDirectory(hooks);
        var hook = Path.Combine(hooks, "pre-push");
        FakeExecutable.Write(hook, "#!/bin/sh\ncat >&2 <<'EOT'\nATF-HOOK-REFUSAL\nAuthorization: Bearer SYNTHETICTOKEN\nEOT\nexit 1\n");

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);

        var report = Assert.Single(h.Server.WipReports, r => r.GetProperty("headSha").GetString() == head);
        Assert.Contains("ATF-HOOK-REFUSAL", report.GetProperty("failureMessage").GetString());
        Assert.Contains(h.Logs, line => line.Contains("ATF-HOOK-REFUSAL"));
        foreach (var output in h.Server.WipReports.Select(r => r.GetRawText()).Concat(h.Logs))
        {
            Assert.DoesNotContain("SYNTHETICTOKEN", output);
        }
        Assert.Equal(JobStatus.Running, h.Store.GetJob(lead.JobId)!.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Completion_deletes_only_the_wip_branch_the_server_names(bool wip)
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Work"
        };
        using var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var (lead, run) = h.StartOne();
        ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var branch = wip ? h.Server.WipReports.Last().GetProperty("branchName").GetString()! : "keep/PRF-42";
        if (!wip)
        {
            ChainHarness.Git(h.Repo, "push", "origin", h.BaseSha + ":refs/heads/" + branch);
        }
        Assert.NotNull(h.RemoteHead(branch));

        h.Server.CleanupWipBranch = branch;
        Assert.True(h.Store.Complete(run, "done"));
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);

        Assert.Single(h.Server.Completions);
        Assert.Equal("completed", h.Teams.Get(ChainServer.Url, item.Id)!.State);
        Assert.Equal(wip, h.RemoteHead(branch) is null);
        Assert.Contains(h.Logs, line => line.Contains(wip ? "deleted remote WIP branch" : "not a wip/ branch"));
    }

    [Fact]
    public async Task Request_waits_for_active_lead_and_dirty_files_then_releases_exact_receipt()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Work"
        };
        using var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var (lead, run) = h.StartOne();
        var head = ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");
        h.Server.HandoverRequested = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Empty(h.Server.Releases);
        Assert.Equal(JobStatus.Running, h.Store.GetJob(lead.JobId)!.Status);

        var dirty = Path.Combine(lead.Cwd!, "uncommitted.txt");
        File.WriteAllText(dirty, "keep me");
        Assert.True(h.Store.Complete(run, "done"));
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Empty(h.Server.Releases);
        Assert.Equal("keep me", File.ReadAllText(dirty));

        File.Delete(dirty);
        var workspace = h.Workspaces.Get($"{ChainServer.Url}|{item.Id:D}")!;
        var staged = Path.Combine(workspace.StagingPath, "unreceipted.txt");
        File.WriteAllText(staged, "keep this too");
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Empty(h.Server.Releases);
        Assert.Equal("keep this too", File.ReadAllText(staged));
        File.Delete(staged);
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var report = h.Server.WipReports.Last();
        Assert.True(h.Server.WipReports.Count >= 2);
        Assert.EndsWith(":request-1", report.GetProperty("publicationId").GetString());
        Assert.Equal(head, report.GetProperty("headSha").GetString());
        var release = Assert.Single(h.Server.Releases);
        Assert.Equal(head, release.GetProperty("verifiedWipSha").GetString());
        Assert.Equal(item.RepositoryId, release.GetProperty("repositoryId").GetGuid());
        Assert.True(h.Teams.Get(ChainServer.Url, item.Id)!.State == "completed", string.Join("\n", h.Logs));
        Assert.Equal(head, new PRFactoryHandoverStore(h.Database)
            .Release($"{ChainServer.Url}|{item.Id:D}")?.VerifiedWipSha);
        Assert.False(Directory.Exists(workspace.LeadPath));
        Assert.Equal(head, ChainHarness.Git(h.Repo, "rev-parse", "refs/heads/" + workspace.InternalBranch));
    }

    [Fact]
    public async Task Ticks_without_intake_skip_the_poll_but_still_hold_and_release_a_handover()
    {
        var ct = TestContext.Current.CancellationToken;
        using var h = new ChainHarness(Work("Implementation"));
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, ct);
        var (lead, run) = h.StartOne();
        var polls = h.Server.PollQueries.Count;

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, ct);
        for (var tick = 0; tick < 7; tick++)
        {
            await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, ct, intake: false);
        }
        Assert.Equal(polls + 1, h.Server.PollQueries.Count);

        ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");
        h.Server.HandoverRequested = true;
        h.Server.Commands.Add(new(Guid.NewGuid(), "SendMessage", "lead", "more work"));
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, ct, intake: false);
        Assert.Empty(h.Server.Acks); // the open request holds the command
        Assert.Empty(h.Server.Releases);

        Assert.True(h.Store.Complete(run, "done"));
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, ct, intake: false);
        Assert.Single(h.Server.Releases);
        Assert.Empty(h.Server.Completions);
    }

    [Fact]
    public async Task Request_holds_release_while_a_child_has_commits_outside_the_lead()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Work",
            TeamPlan = new PRFactoryTeamPlan
            {
                MaxConcurrentChildren = 1,
                Members = [new PRFactoryTeamMember { Name = "worker", Role = "Implementer", Order = 1 }]
            }
        };
        using var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        h.RunQueued(_ => { });
        var workspace = h.Workspaces.Get($"{ChainServer.Url}|{item.Id:D}")!;
        var child = ChainHarness.Commit(Assert.Single(workspace.Members).Path, "child.txt", "not integrated");
        h.Server.HandoverRequested = true;

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Empty(h.Server.Releases);
        Assert.Equal("claimed", h.Teams.Get(ChainServer.Url, item.Id)!.State);
        Assert.Equal(child, ChainHarness.Git(workspace.Members[0].Path, "rev-parse", "HEAD"));
        Assert.Contains(h.Logs, line => line.Contains("child commits", StringComparison.Ordinal));
        // The adapter is rebuilt every tick; the unchanged reason is still posted to the stream once.
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Single(h.Server.Lines, line => line.RecordKind == "handover-held");
        // Once the request is gone the entry is pruned, so the dedupe set stays bounded by active holds.
        Assert.True(PRFactoryWorkItems.HasHeldNotice(ChainServer.Url, item.Id));
        h.Server.HandoverRequested = false;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.False(PRFactoryWorkItems.HasHeldNotice(ChainServer.Url, item.Id));
    }

    [Fact]
    public async Task Released_workspace_is_removed_without_the_one_day_limit()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Work"
        };
        using var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var workspace = h.Workspaces.Get(key)!;
        var released = ChainHarness.Commit(workspace.LeadPath, "work.txt", "released");
        const string branch = "wip/source/PRF-42";
        ChainHarness.Git(workspace.LeadPath, "push", "origin", released + ":refs/heads/" + branch);
        var store = new PRFactoryHandoverStore(h.Database);
        store.SaveWip(new WipRecord(key, branch, released, null, "reported", "receipt-1"));
        store.RecordRelease(key, new WipReleaseRecord("release-1", released, DateTimeOffset.UtcNow));
        h.Teams.Finish(ChainServer.Url, item.Id, "completed");
        h.RunQueued(_ => { }); // The release stopped the turns of the phase.
        var results = new List<WorktreeCleanupResult>();

        await new PhaseWorkspacePrune(h.Cleanup(TimeProvider.System)).RunAsync(false, results.Add, TestContext.Current.CancellationToken);

        Assert.Equal(PhaseWorkspaceReasons.Released, Assert.Single(results).Reason);
        Assert.True(Directory.Exists(workspace.LeadPath));
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(workspace.LeadPath), string.Join('\n', h.Logs));
    }

    /// <summary>A released handover whose cleanup is due; the lead start downloaded the mockup when the claim had a version.</summary>
    static async Task<(ChainHarness H, string Root)> ReleasedAsync(int? mockupVersion)
    {
        var item = Work("Implementation");
        item.TicketArtefactFolder = "";
        var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        h.Server.ClaimMockupVersion = mockupVersion;
        h.Server.Mockup = (_, _) => Task.FromResult(ChainServer.Html("<p>approved</p>"u8.ToArray()));
        await h.TickThroughDownloadAsync(() => h.Adapter(baseWip: true));
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var workspace = h.Workspaces.Get(key)!;
        var released = ChainHarness.Commit(workspace.LeadPath, "work.txt", "released");
        const string branch = "wip/source/PRF-42";
        ChainHarness.Git(workspace.LeadPath, "push", "origin", released + ":refs/heads/" + branch);
        var store = new PRFactoryHandoverStore(h.Database);
        store.SaveWip(new WipRecord(key, branch, released, null, "reported", "receipt-1"));
        store.RecordRelease(key, new WipReleaseRecord("release-1", released, DateTimeOffset.UtcNow));
        h.Teams.Finish(ChainServer.Url, item.Id, "completed");
        h.RunQueued(_ => { });
        return (h, workspace.Root);
    }

    /// <summary>Build output in the released lead checkout, which git reports as bin/Debug/ and obj/.</summary>
    static void AddBuildOutput(ChainHarness h, string lead)
    {
        File.AppendAllText(Path.Combine(h.Repo, ".git", "info", "exclude"), "[Dd]ebug/\n**/[Bb]in/*\n[Oo]bj/\n.env\n");
        foreach (var file in new[] { "src/App/bin/Debug/app.dll", "src/App/obj/app.cache" })
        {
            var path = Path.Combine(lead, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    [Fact]
    public async Task A_released_workspace_with_only_build_output_is_removed()
    {
        var (h, root) = await ReleasedAsync(null);
        using var _ = h;
        var lead = Path.Combine(root, "lead");
        AddBuildOutput(h, lead);

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(lead), string.Join('\n', h.Logs));
        Assert.DoesNotContain(h.Logs, l => l.Contains("cleanup refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_released_workspace_with_an_ignored_file_is_refused_and_stays()
    {
        var (h, root) = await ReleasedAsync(null);
        using var _ = h;
        var lead = Path.Combine(root, "lead");
        AddBuildOutput(h, lead);
        File.WriteAllText(Path.Combine(lead, ".env"), "SECRET=1");

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);

        Assert.Contains(h.Logs, l => l.Contains("Workspace has ignored files; cleanup refused.", StringComparison.Ordinal));
        Assert.Equal("SECRET=1", File.ReadAllText(Path.Combine(lead, ".env")));
    }

    // T27
    [Fact]
    public async Task A_released_workspace_with_an_approved_mockup_is_removed()
    {
        var (h, root) = await ReleasedAsync(3);
        using var _ = h;
        Assert.True(File.Exists(Path.Combine(root, "approved-mockup.html")));

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(root), string.Join('\n', h.Logs));
        Assert.DoesNotContain(h.Logs, l => l.Contains("cleanup refused", StringComparison.Ordinal));
    }

    // T28
    [Fact]
    public async Task A_released_workspace_without_a_version_keeps_a_file_with_the_mockup_name()
    {
        var (h, root) = await ReleasedAsync(null);
        var (control, controlRoot) = await ReleasedAsync(3);
        using var _ = h;
        using var __ = control;
        Assert.True(File.Exists(Path.Combine(controlRoot, "approved-mockup.html")));
        var mine = Path.Combine(root, "approved-mockup.html");
        File.WriteAllText(mine, "mine");

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        await control.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(controlRoot), string.Join('\n', control.Logs));
        Assert.Equal("mine", File.ReadAllText(mine));
        Assert.Contains(h.Logs, l => l.Contains("cleanup refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cleanup_keeps_worktrees_when_the_lead_moved_past_the_released_receipt()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Work"
        };
        using var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var workspace = h.Workspaces.Get(key)!;
        var released = ChainHarness.Commit(workspace.LeadPath, "work.txt", "released");
        const string branch = "wip/source/PRF-42";
        ChainHarness.Git(workspace.LeadPath, "push", "origin", released + ":refs/heads/" + branch);
        var store = new PRFactoryHandoverStore(h.Database);
        store.SaveWip(new WipRecord(key, branch, released, null, "reported", "receipt-1"));
        store.RecordRelease(key, new WipReleaseRecord("release-1", released, DateTimeOffset.UtcNow));
        var later = ChainHarness.Commit(workspace.LeadPath, "later.txt", "after release");

        var handover = new PRFactoryHandover(h.Server.Client(), store, (_, _, _) => Task.FromResult(false));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handover.CleanupReleasedAsync(workspace, () => true, TimeSpan.Zero));
        Assert.Equal(later, ChainHarness.Git(workspace.LeadPath, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Released_workspace_with_ignored_env_is_retained()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Work"
        };
        using var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var workspace = h.Workspaces.Get(key)!;
        ChainHarness.Commit(workspace.LeadPath, ".gitignore", ".env\n");
        var released = ChainHarness.Commit(workspace.LeadPath, "work.txt", "released");
        File.WriteAllText(Path.Combine(workspace.LeadPath, ".env"), "SECRET=1");
        const string branch = "wip/source/PRF-42";
        ChainHarness.Git(workspace.LeadPath, "push", "origin", released + ":refs/heads/" + branch);
        var store = new PRFactoryHandoverStore(h.Database);
        store.SaveWip(new WipRecord(key, branch, released, null, "reported", "receipt-1"));
        store.RecordRelease(key, new WipReleaseRecord("release-1", released, DateTimeOffset.UtcNow));

        var handover = new PRFactoryHandover(h.Server.Client(), store, (_, _, _) => Task.FromResult(false));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handover.CleanupReleasedAsync(workspace, () => true, TimeSpan.Zero));
        Assert.Equal("SECRET=1", File.ReadAllText(Path.Combine(workspace.LeadPath, ".env")));

        h.Teams.Finish(ChainServer.Url, item.Id, "completed");
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Single(h.Logs, line => line.Contains("cleanup refused:", StringComparison.Ordinal));
        Assert.DoesNotContain(h.Logs, line => line.Contains("deferred (InvalidOperationException)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Handover_chain_releases_from_one_daemon_and_the_other_adopts_the_exact_tip_and_completes()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = Work("Implementation");
        using var a = new ChainHarness(item);
        a.Server.BaseWipSupported = true;
        a.Server.ReleaseRequeues = true;
        await a.Adapter(baseWip: true).TickAsync(a.MachineId, ct);
        var jobA = a.Server.AcceptedJobId!;
        var (lead, run) = a.StartOne();
        var head = ChainHarness.Commit(lead.Cwd!, "work.txt", "from A");
        // An untracked ticket document is not committed work: it must reach the server before release, then not block it.
        Directory.CreateDirectory(Path.Combine(lead.Cwd!, "docs/PRF-42"));
        File.WriteAllText(Path.Combine(lead.Cwd!, "docs/PRF-42/notes.md"), "# notes from A");
        Assert.True(a.Store.Complete(run, "done"));
        a.Server.HandoverRequested = true;
        for (var i = 0; i < 5 && a.Server.Releases.Count == 0; i++)
        {
            await a.Adapter(baseWip: true).TickAsync(a.MachineId, ct);
        }
        var release = Assert.Single(a.Server.Releases);
        Assert.Equal(head, release.GetProperty("verifiedWipSha").GetString());
        Assert.Equal(a.MachineId, release.GetProperty("machineId").GetGuid());
        Assert.Contains(a.Server.Artefacts, body => body.Contains("# notes from A", StringComparison.Ordinal));
        Assert.True(a.Server.UploadOrder.IndexOf("artefacts") < a.Server.UploadOrder.IndexOf("release"));
        Assert.Equal("completed", a.Teams.Get(ChainServer.Url, item.Id)!.State);
        Assert.Null(a.Server.Owner);

        using var b = new ChainHarness(a);
        Assert.NotEqual(a.MachineId, b.MachineId);
        await a.Adapter(baseWip: true).TickAsync(a.MachineId, ct); // A is no longer offered the item.
        Assert.Null(a.Server.Owner);
        for (var i = 0; i < 3 && b.Teams.Get(ChainServer.Url, item.Id) is null; i++)
        {
            await b.Adapter(baseWip: true).TickAsync(b.MachineId, ct);
        }
        Assert.Equal(b.MachineId, a.Server.Owner);
        Assert.Equal(b.MachineId, a.Server.AcceptedMachineId);
        Assert.Equal(b.MachineId, a.Server.PollMachines.Last());
        Assert.Equal(b.MachineId, a.Server.ClaimMachines.Last());
        Assert.NotEqual(jobA, a.Server.AcceptedJobId);
        var revoked = await a.Server.Client().GetAtfAcceptanceAsync(item.Id, a.MachineId, jobA, ct);
        Assert.Equal(PRFactoryClient.AcceptanceResult.NotFound, revoked.Result);
        var workspace = b.Workspaces.Get($"{ChainServer.Url}|{item.Id:D}")!;
        Assert.Equal(head, ChainHarness.Git(workspace.LeadPath, "rev-parse", "HEAD"));
        var (leadB, runB) = b.StartOne();
        ChainHarness.Commit(leadB.Cwd!, "more.txt", "from B");
        Assert.True(b.Store.Complete(runB, "done"));
        for (var i = 0; i < 5 && a.Server.Completions.Count == 0; i++)
        {
            await b.Adapter(baseWip: true).TickAsync(b.MachineId, ct);
        }
        Assert.Single(a.Server.Completions);
        Assert.Empty(a.Server.Failures);
    }

    [Fact]
    public async Task A_requested_handover_that_comes_back_from_another_machine_is_claimed_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = Work("Implementation");
        using var a = new ChainHarness(item);
        a.Server.BaseWipSupported = true;
        a.Server.ReleaseRequeues = true;
        using var b = new ChainHarness(a);
        foreach (var (machine, releases) in new[] { (a, 1), (b, 2) })
        {
            a.Server.HandoverRequested = false;
            await machine.Adapter(baseWip: true).TickAsync(machine.MachineId, ct);
            Assert.Equal(machine.MachineId, a.Server.Owner);
            var (_, run) = machine.StartOne();
            Assert.True(machine.Store.Complete(run, "done"));
            a.Server.HandoverRequested = true;
            for (var i = 0; i < 5 && a.Server.Releases.Count < releases; i++)
            {
                await machine.Adapter(baseWip: true).TickAsync(machine.MachineId, ct);
            }
            Assert.Equal(releases, a.Server.Releases.Count);
        }
        a.Server.HandoverRequested = false;

        await a.Adapter(baseWip: true).TickAsync(a.MachineId, ct);

        Assert.Equal(a.MachineId, a.Server.Owner);
    }

    [Fact]
    public async Task Release_check_exempts_only_untracked_top_level_ticket_documents()
    {
        using var root = new AgentTeamForge.Tests.Support.TempStateDir();
        var repo = Directory.CreateDirectory(root.File("repo")).FullName;
        ChainHarness.Git(repo, "init", "-b", "main");
        ChainHarness.Commit(repo, "docs/PRF-42/plan.md", "committed plan");
        ChainHarness.Commit(repo, "docs/PRF-42/gone.md", "gone");
        ChainHarness.Commit(repo, "docs/OTHER/keep.md", "other");
        const string folder = "docs/PRF-42";

        async Task<(string[] Dirty, string[] Documents)> Inspect(string? f = folder) =>
            await PRFactoryHandover.InspectAsync(repo, f);

        File.WriteAllText(Path.Combine(repo, "docs/PRF-42/new.md"), "new");
        var (cleanDirty, cleanDocuments) = await Inspect();
        Assert.Empty(cleanDirty);
        Assert.Equal(["docs/PRF-42/new.md"], cleanDocuments);

        // Tracked edit, staged new document and deleted document all stay dirty.
        File.WriteAllText(Path.Combine(repo, "docs/PRF-42/plan.md"), "edited");
        Assert.Single((await Inspect()).Dirty);
        ChainHarness.Git(repo, "checkout", "--", "docs/PRF-42/plan.md");
        ChainHarness.Git(repo, "add", "docs/PRF-42/new.md");
        var (stagedDirty, stagedDocuments) = await Inspect();
        Assert.Single(stagedDirty);
        Assert.Empty(stagedDocuments);
        ChainHarness.Git(repo, "reset", "-q");
        File.Delete(Path.Combine(repo, "docs/PRF-42/gone.md"));
        Assert.Single((await Inspect()).Dirty);
        ChainHarness.Git(repo, "checkout", "--", "docs/PRF-42/gone.md");

        // Source, nested and outside paths stay dirty.
        File.WriteAllText(Path.Combine(repo, "src.cs"), "x");
        Directory.CreateDirectory(Path.Combine(repo, "docs/PRF-42/sub"));
        File.WriteAllText(Path.Combine(repo, "docs/PRF-42/sub/n.md"), "x");
        File.WriteAllText(Path.Combine(repo, "docs/OTHER/o.md"), "x");
        File.WriteAllText(Path.Combine(repo, "docs/PRF-42/data.json"), "{}");
        var (mixedDirty, mixedDocuments) = await Inspect();
        Assert.Equal(4, mixedDirty.Length);
        Assert.Equal(["docs/PRF-42/new.md"], mixedDocuments);

        // Glob, rooted and traversing folder names exempt nothing.
        foreach (var bad in new[] { "docs/*", "docs/PRF-4?", "/docs/PRF-42", "docs/../docs/PRF-42" })
        {
            Assert.Empty((await Inspect(bad)).Documents);
        }
    }

    [Fact]
    public void Rate_limit_details_carry_the_reset_as_an_iso_utc_string()
    {
        using var details = System.Text.Json.JsonDocument.Parse(PRFactoryWorkItems.RateLimitDetails(
            "agent_rate_limited: usage limit reached; resets at 2026-10-01T14:30:00.0000000+02:00"));
        Assert.Equal("2026-10-01T12:30:00Z", details.RootElement.GetProperty("retryNotBeforeUtc").GetString());
        Assert.Contains("usage limit reached", details.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
        using var unknown = System.Text.Json.JsonDocument.Parse(PRFactoryWorkItems.RateLimitDetails("agent_rate_limited: reset time unknown"));
        Assert.False(unknown.RootElement.TryGetProperty("retryNotBeforeUtc", out _));
    }

    static PRFactoryWorkItem Work(string type) => new()
    {
        Id = Guid.NewGuid(),
        TicketKey = "PRF-42",
        Type = type,
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Work",
        TicketArtefactFolder = "docs/PRF-42",
    };

    static void WriteNote(string cwd)
    {
        Directory.CreateDirectory(Path.Combine(cwd, "docs/PRF-42"));
        File.WriteAllText(Path.Combine(cwd, "docs/PRF-42/qa.md"), "# Notes");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Wip_push_waits_while_the_lead_is_off_its_branch_and_continues_on_return(bool detached)
    {
        using var h = new ChainHarness(Work("Implementation"));
        h.Server.BaseWipSupported = true;
        Task Tick() => h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        await Tick();
        var (lead, _) = h.StartOne();
        var branch = JobWorktree.Branch(lead.Cwd!)!;
        var head = ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");
        var wip = WipPublisher.BranchName(Environment.MachineName, "PRF-42");
        ChainHarness.Git(lead.Cwd!, detached ? ["checkout", "--detach"] : ["checkout", "-b", "elsewhere"]);
        var before = h.RemoteHead(wip);
        var reports = h.Server.WipReports.Count;

        await Tick();
        await Tick();
        Assert.Equal(before, h.RemoteHead(wip));
        Assert.Equal(reports, h.Server.WipReports.Count);

        ChainHarness.Git(lead.Cwd!, "checkout", branch);
        await Tick();
        Assert.Equal(head, h.RemoteHead(wip));

        ChainHarness.Git(lead.Cwd!, "checkout", "--detach");
        var stray = ChainHarness.Commit(lead.Cwd!, "detached.txt", "not on the branch");
        await Tick();
        ChainHarness.Git(lead.Cwd!, "checkout", branch);
        await Tick();
        Assert.Equal(head, h.RemoteHead(wip));
        Assert.DoesNotContain(h.Server.WipReports, r => r.GetProperty("headSha").GetString() == stray);
        Assert.Empty(h.Server.Failures);
    }

    [Fact]
    public async Task Refinement_completes_without_any_wip_publication()
    {
        using var h = new ChainHarness(Work("TicketRefinement"));
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        h.RunQueued(job => WriteNote(job.Cwd!));
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Empty(h.Server.WipReports);
        Assert.Single(h.Server.Completions);
        Assert.Empty(h.Server.Failures);
    }

    [Fact]
    public async Task Rejected_wip_report_is_sent_once_per_head_and_does_not_block_completion()
    {
        using var h = new ChainHarness(Work("Implementation"));
        h.Server.BaseWipSupported = true;
        h.Server.WipRejection = System.Net.HttpStatusCode.BadRequest;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var (lead, run) = h.StartOne();
        ChainHarness.Commit(lead.Cwd!, "feature.txt", "work");
        for (var i = 0; i < 3; i++)
        {
            await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        }
        Assert.Equal(2, h.Server.WipReports.Count); // the base head, then the committed head: one each
        Assert.Contains(h.Logs, l => l.Contains("rejected (400", StringComparison.Ordinal));
        Assert.DoesNotContain(h.Logs, l => l.Contains("deferred (HttpRequestException", StringComparison.Ordinal));
        Assert.True(h.Store.Complete(run, "done"));
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Equal(2, h.Server.WipReports.Count);
        Assert.Single(h.Server.Completions);
    }

    [Fact]
    public async Task Unverifiable_handover_holds_once_then_the_quiescent_phase_still_completes()
    {
        using var h = new ChainHarness(Work("Implementation"));
        h.Server.BaseWipSupported = true;
        h.Server.WipRejection = System.Net.HttpStatusCode.UnprocessableEntity;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var (lead, run) = h.StartOne();
        ChainHarness.Commit(lead.Cwd!, "feature.txt", "work");
        h.Server.HandoverRequested = true;
        Assert.True(h.Store.Complete(run, "done"));
        for (var i = 0; i < 3; i++)
        {
            await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        }
        Assert.Empty(h.Server.Releases);
        Assert.Single(h.Server.Completions);
        Assert.Empty(h.Server.Failures);
        Assert.Contains("release impossible", Assert.Single(h.Server.Lines, line => line.RecordKind == "handover-held").Text, StringComparison.Ordinal);
        Assert.Single(h.Logs, l => l.Contains("handover held", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lead_instruction_states_the_primary_path_and_the_job_is_named_after_the_work()
    {
        using var h = new ChainHarness(Work("TicketRefinement"));
        await h.Adapter().TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var (lead, _) = h.StartOne();
        Assert.Contains("PRFACTORY_PRIMARY_REPO_PATH=" + lead.Cwd, lead.Instruction, StringComparison.Ordinal);
        Assert.Equal("PRF-42_refinement_lead", lead.TargetAgent);
    }

    [Fact]
    public async Task Refinement_with_a_pending_handover_request_still_completes_once_without_a_release()
    {
        using var h = new ChainHarness(Work("TicketRefinement"));
        h.Server.BaseWipSupported = true;
        h.Server.HandoverRequested = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        h.RunQueued(job => WriteNote(job.Cwd!));
        for (var i = 0; i < 3; i++)
        {
            await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        }
        Assert.Empty(h.Server.WipReports);
        Assert.Empty(h.Server.Releases);
        Assert.Single(h.Server.Completions);
        Assert.Empty(h.Server.Failures);
    }

    [Theory]
    [InlineData("-ABC-1")]
    [InlineData("_ABC-1")]
    [InlineData("A.B-1")]
    [InlineData("")]
    [InlineData("-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ-ABCDEFGHIJKLMNOPQRSTUVWXYZ-ABCDEFGHIJKLMNOPQRSTUVWXYZ-1")]
    public void Connector_job_names_are_valid_and_unique_per_member(string key)
    {
        var item = Work("TicketRefinement");
        item.TicketKey = key;
        var lead = PRFactoryWorkItems.JobName(item, "lead");
        var member = PRFactoryWorkItems.JobName(item, "reviewer");
        Assert.True(AgentTeamForge.Business.Features.Jobs.AcceptJob.ValidAgentName(lead), lead);
        Assert.True(AgentTeamForge.Business.Features.Jobs.AcceptJob.ValidAgentName(member), member);
        Assert.NotEqual(lead, member);
    }

    [Fact]
    public void Connector_job_names_keep_distinct_keys_distinct_and_clean_keys_readable()
    {
        var a = Work("TicketRefinement"); a.TicketKey = "A.B-1";
        var b = Work("TicketRefinement"); b.TicketKey = "AB-1";
        Assert.NotEqual(PRFactoryWorkItems.JobName(a, "lead"), PRFactoryWorkItems.JobName(b, "lead"));
        Assert.Equal("AB-1_refinement_lead", PRFactoryWorkItems.JobName(b, "lead"));
    }

    [Fact]
    public void Long_member_names_that_share_a_prefix_get_distinct_job_names()
    {
        var item = Work("Implementation");
        item.TicketKey = "PRF-42";
        var a = PRFactoryWorkItems.JobName(item, "implementation-reviewer-claude");
        var b = PRFactoryWorkItems.JobName(item, "implementation-reviewer-codex");
        Assert.NotEqual(a, b);
        Assert.True(AgentTeamForge.Business.Features.Jobs.AcceptJob.ValidAgentName(a), a);
        Assert.True(AgentTeamForge.Business.Features.Jobs.AcceptJob.ValidAgentName(b), b);
    }

    [Fact]
    public async Task Request_while_a_member_needs_reconciliation_posts_a_held_notice()
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-43",
            Type = "Implementation",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Work",
        };
        using var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        var (_, run) = h.StartOne();
        Assert.True(h.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "interactive_agent_exited"));
        h.Server.HandoverRequested = true;

        await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, TestContext.Current.CancellationToken);
        Assert.Contains("interactive_agent_exited", Assert.Single(h.Server.Lines, line => line.RecordKind == "handover-held").Text, StringComparison.Ordinal);
    }
}
