using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>The branch of a checkout is checked before and after a turn, not while the agent works.</summary>
public sealed class CheckoutBranchTests
{
    [Fact]
    public async Task Turn_that_detaches_and_returns_completes_and_publishes_its_commits()
    {
        using var h = Harness(Item("Implementation"));
        var (lead, run) = await StartLead(h);
        var branch = JobWorktree.Branch(lead.Cwd!)!;
        var sha = ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");
        ChainHarness.Git(lead.Cwd!, "checkout", "--detach", "HEAD~1");

        await h.TickAsync();
        Assert.Empty(h.Server.Failures);

        ChainHarness.Git(lead.Cwd!, "checkout", branch);
        h.Store.Complete(run, "done");
        for (var tick = 0; tick < 5 && h.Server.Completions.Count == 0; tick++)
        {
            await h.TickAsync();
            Assert.Empty(h.Server.Failures);
        }

        Assert.Single(h.Server.Completions);
        Assert.Equal(sha, h.RemoteHead($"prfactory/{h.Server.Item.Id}"));
    }

    [Theory]
    [InlineData("lead", true, false)]
    [InlineData("lead", true, true)]
    [InlineData("lead", false, false)]
    [InlineData("lead", false, true)]
    [InlineData("writer", true, false)]
    [InlineData("writer", true, true)]
    [InlineData("writer", false, false)]
    [InlineData("writer", false, true)]
    public async Task Step_continues_while_a_working_checkout_is_off_its_branch(string member, bool detached, bool followUp)
    {
        using var h = Harness(Item("Implementation", "writer"));
        var (job, _) = await StartLead(h);
        if (member == "writer") { (job, _) = h.StartOne(); }
        var before = ChainHarness.Git(job.Cwd!, "rev-parse", "HEAD~1");
        ChainHarness.Git(job.Cwd!, detached ? ["checkout", "--detach", before] : ["checkout", "-b", "elsewhere", before]);
        var queued = followUp ? h.FollowUp.Execute(new FollowUpRequest(job.JobId, "more", "more") { Defer = true }).Job!.JobId : null;

        for (var tick = 0; tick < 3; tick++) { await h.TickAsync(); }

        Assert.Empty(h.Server.Failures);
        Assert.Empty(h.Server.Completions);
        Assert.Equal(JobStatus.Running, h.Store.GetJob(job.JobId)!.Status);
        Assert.Equal(before, ChainHarness.Git(job.Cwd!, "rev-parse", "HEAD"));
        if (queued is not null) { Assert.Equal(JobStatus.Queued, h.Store.GetJob(queued)!.Status); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Working_turn_whose_branch_lost_the_starting_commit_fails(bool sandboxed)
    {
        using var h = Harness(Item("Implementation"));
        var (lead, _) = await StartLead(h);
        var branch = JobWorktree.Branch(lead.Cwd!)!;
        var start = ChainHarness.Git(lead.Cwd!, "rev-parse", "HEAD");
        ChainHarness.Git(lead.Cwd!, "checkout", "--detach", start);
        ChainHarness.Git(lead.Cwd!, "update-ref", "refs/heads/" + branch, ChainHarness.Git(lead.Cwd!, "rev-parse", start + "~1"));
        var live = sandboxed ? MarkLive(lead.Cwd!, h.Repo) : null;
        try
        {
            await h.TickAsync();
        }
        finally
        {
            if (live is not null) { SandboxedWorktrees.ClearLive(live); }
        }

        var error = Error(h);
        Assert.Contains(lead.Cwd!, error);
        Assert.Contains(branch, error);
        Assert.Contains(start, error);
    }

    [Theory]
    [InlineData(true, "Implementation", false)]
    [InlineData(true, "TicketRefinement", false)]
    [InlineData(false, "Implementation", false)]
    [InlineData(false, "TicketRefinement", false)]
    [InlineData(true, "Implementation", true)]
    public async Task Turn_that_ends_off_its_branch_fails_with_path_expected_branch_and_actual_state(bool detached, string type, bool memberStillWorks)
    {
        using var h = Harness(memberStillWorks ? Item(type, "writer") : Item(type));
        var (lead, run) = await StartLead(h);
        if (memberStillWorks) { h.StartOne(); }
        var branch = JobWorktree.Branch(lead.Cwd!)!;
        var sha = ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");
        ChainHarness.Git(lead.Cwd!, detached ? ["checkout", "--detach"] : ["checkout", "-b", "elsewhere"]);
        await h.TickAsync();
        Assert.Empty(h.Server.Failures);

        h.Store.Complete(run, "done");
        await h.TickAsync();
        await h.TickAsync();

        var error = Error(h);
        Assert.Contains(lead.Cwd!, error);
        Assert.Contains(branch, error);
        Assert.Contains(detached ? "detached HEAD" : "'elsewhere'", error);
        Assert.Contains(sha, error);
        Assert.Empty(h.Server.Completions);
        Assert.Null(h.RemoteHead($"prfactory/{h.Server.Item.Id}"));
    }

    [Theory]
    [InlineData("head behind the tip")]
    [InlineData("head at the tip")]
    [InlineData("no branch")]
    public async Task Failure_names_the_last_commit_and_the_kept_checkout_still_has_it(string state)
    {
        using var h = Harness(Item("Implementation"));
        var (lead, run) = await StartLead(h);
        var branch = JobWorktree.Branch(lead.Cwd!)!;
        var tip = ChainHarness.Commit(lead.Cwd!, "work.txt", "committed");
        ChainHarness.Git(lead.Cwd!, "checkout", "--detach", state == "head behind the tip" ? "HEAD~1" : "HEAD");
        if (state == "no branch") { ChainHarness.Git(lead.Cwd!, "branch", "-D", branch); }
        var head = ChainHarness.Git(lead.Cwd!, "rev-parse", "HEAD");
        h.Store.Complete(run, "done");

        await h.TickAsync();

        var error = Error(h);
        Assert.Contains(head, error);
        Assert.Equal(state == "head behind the tip", error.Contains("the tip of", StringComparison.Ordinal));
        Assert.Equal(state == "no branch", error.Contains("does not exist", StringComparison.Ordinal));
        if (state == "head behind the tip") { Assert.Contains(tip, error); }
        Assert.True(Directory.Exists(lead.Cwd));
        ChainHarness.Git(lead.Cwd!, "cat-file", "-e", head);
        ChainHarness.Git(lead.Cwd!, "cat-file", "-e", tip);
    }

    [Fact]
    public async Task Queued_follow_up_never_starts_after_a_turn_that_ended_off_its_branch()
    {
        using var h = Harness(Item("Implementation"));
        await h.TickAsync();
        using var release = new ManualResetEventSlim();
        IEnumerable<BackendEvidence> Script(BackendRequest request)
        {
            yield return new BackendEvidence.Ack(request.Correlation);
            yield return new BackendEvidence.Session(request.Correlation, "session-1");
            release.Wait(Bounded.ScenarioDeadline);
            yield return new BackendEvidence.Result(request.Correlation, "done");
        }
        var backend = new ScriptedBackend(Script);
        using var dispatcher = new DispatchJob(h.Store, new BackendCatalog().Register("codex", () => backend), new SpikeLimits(),
            DurabilityCheckpoints.None, new AdmissionGate(), h.Logs.Add)
        {
            CheckoutProblem = new CheckoutProblemOfJob(h.Authorities, h.Teams, new PRFactoryWorkspaceStore(h.Database),
                new PRFactoryRepositorySetStore(h.Database)).Find
        };
        var claim = h.Store.BeginNextAttempt()!;
        var first = Task.Run(() => dispatcher.RunAttemptAsync(claim, CancellationToken.None), TestContext.Current.CancellationToken);
        await Bounded.Until(() => h.Store.GetJob(claim.Job.JobId)!.SessionId == "session-1", "session evidence");
        var cwd = h.Store.GetJob(claim.Job.JobId)!.Cwd!;
        var tip = ChainHarness.Commit(cwd, "work.txt", "committed");
        ChainHarness.Git(cwd, "checkout", "--detach", "HEAD~1");
        var head = ChainHarness.Git(cwd, "rev-parse", "HEAD");
        var queued = h.FollowUp.Execute(new FollowUpRequest(claim.Job.JobId, "more", "more") { Defer = true }).Job!.JobId;
        await h.TickAsync();
        Assert.Empty(h.Server.Failures);

        release.Set();
        await first.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
        await dispatcher.RunAttemptAsync(h.Store.BeginNextAttempt()!, CancellationToken.None);
        await h.TickAsync();

        Assert.Single(backend.Started);
        var follow = h.Store.GetJob(queued)!;
        Assert.Equal(JobStatus.Failed, follow.Status);
        Assert.DoesNotContain("Nothing ran", follow.ResultText!);
        var error = Error(h);
        Assert.Contains(cwd, error);
        Assert.Contains(head, error);
        Assert.Contains(tip, error);
        Assert.DoesNotContain("Nothing ran", error);
    }

    [Fact]
    public async Task Turn_that_ends_during_a_tick_is_checked_before_its_result_is_used()
    {
        using var h = Harness(Item("TicketRefinement"));
        var (lead, run) = await StartLead(h);
        ChainHarness.Git(lead.Cwd!, "checkout", "--detach");
        var completed = false;
        h.Server.OnRequest = path =>
        {
            if (completed || !path.EndsWith("/agent-commands", StringComparison.Ordinal)) { return; }
            completed = true;
            h.Store.Complete(run, "done");
        };

        await h.TickAsync();
        Assert.True(completed);
        await h.TickAsync();

        Assert.Empty(h.Server.Completions);
        Assert.Contains("detached HEAD", Error(h));
    }

    [Theory]
    [InlineData("Implementation")]
    [InlineData("TicketRefinement")]
    public async Task Sandboxed_turn_that_ends_detached_fails_after_the_sandbox_is_released(string type)
    {
        using var h = Harness(Item(type));
        var (lead, run) = await StartLead(h);
        ChainHarness.Git(lead.Cwd!, "checkout", "--detach");
        var live = MarkLive(lead.Cwd!, h.Repo);
        try
        {
            h.Store.Complete(run, "done");
            await h.TickAsync();
            Assert.Empty(h.Server.Failures);
            Assert.Empty(h.Server.Completions);
        }
        finally { SandboxedWorktrees.ClearLive(live); }

        await h.TickAsync();

        Assert.Contains("detached HEAD", Error(h));
        Assert.Empty(h.Server.Completions);
    }

    /// <summary>The starting commit has a parent, so HEAD can go before it.</summary>
    static ChainHarness Harness(PRFactoryWorkItem item)
    {
        var h = new ChainHarness(item);
        ChainHarness.Commit(h.Repo, "second.txt", "second");
        ChainHarness.Git(h.Repo, "push", "origin", "main");
        return h;
    }

    static string MarkLive(string cwd, string origin)
    {
        SandboxedWorktrees.RegisterCreated(cwd, origin);
        return SandboxedWorktrees.MarkLive(cwd) ?? throw new InvalidOperationException("Not registered.");
    }

    static async Task<(JobRecord Job, RunRef Run)> StartLead(ChainHarness h)
    {
        await h.TickAsync();
        return h.StartOne();
    }

    static string Error(ChainHarness h) => JsonElement.Parse(Assert.Single(h.Server.Failures)).GetProperty("errorMessage").GetString()!;

    static PRFactoryWorkItem Item(string type, params string[] members)
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            TicketKey = "PRF-42",
            Type = type,
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Work"
        };
        if (members.Length > 0)
        {
            item.TeamPlan = new PRFactoryTeamPlan
            {
                RecipeName = "team",
                MaxConcurrentChildren = members.Length,
                Members = [new PRFactoryTeamMember { Name = "lead", IsLead = true },
                    .. members.Select((name, order) => new PRFactoryTeamMember { Name = name, Role = "Write", Order = order + 1 })]
            };
        }
        return item;
    }
}
