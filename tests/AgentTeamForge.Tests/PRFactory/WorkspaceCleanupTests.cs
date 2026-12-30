using System.Text;
using System.Text.Json;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;
using static AgentTeamForge.Tests.PRFactory.ChainHarness;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>The cleanup of finished phase checkouts, with real stores, real git and a local bare remote.</summary>
public sealed class WorkspaceCleanupTests
{
    const string Ticket = "docs/tickets/PRF-42";
    const string Reported = "reported";

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static PRFactoryWorkItem Item(string type = "Implementation") => new()
    {
        Id = Guid.NewGuid(),
        TicketKey = "PRF-42",
        Type = type,
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Work",
        TicketArtefactFolder = Ticket,
        TeamPlan = new PRFactoryTeamPlan
        {
            RecipeName = "pair",
            MaxConcurrentChildren = 1,
            Members =
            [
                new PRFactoryTeamMember { Name = "lead", IsLead = true },
                new PRFactoryTeamMember { Name = "writer", Role = "Write", Order = 1 }
            ]
        }
    };

    /// <summary>Setup F: a finished phase with a lead and one child, whose commits are on the publish branch.</summary>
    sealed class Phase : IDisposable
    {
        public required ChainHarness H { get; init; }
        public required Guid Id { get; set; }
        public Clock Clock { get; } = new();
        public string Key => $"{ChainServer.Url}|{Id:D}";
        public WorkspaceSnapshot Workspace => H.Workspaces.Get(Key)!;
        public string Root => Workspace.Root;
        public string Lead => Workspace.LeadPath;
        public string Child => Workspace.Members[0].Path;
        public PRFactoryWorkspaceStore Rows => new(H.Database);

        public static async Task<Phase> Finish(Action<bool, string>? agent = null, Action<PRFactoryWorkItem>? edit = null,
            bool blobs = false, Action<ChainHarness>? prepare = null)
        {
            var item = Item();
            edit?.Invoke(item);
            var h = new ChainHarness(item);
            h.Server.BlobsSupported = blobs;
            prepare?.Invoke(h);
            var phase = new Phase { H = h, Id = item.Id };
            await phase.Run(agent);
            return phase;
        }

        /// <summary>Runs the offered item to its completion; the agent action receives (isLead, checkout).</summary>
        public async Task Run(Action<bool, string>? agent = null)
        {
            Id = H.Server.Item.Id;
            var completions = H.Server.Completions.Count;
            if (H.Server.ClaimMockupVersion is null) { await H.TickAsync(); }
            else { await H.TickThroughDownloadAsync(); }
            H.RunQueued(job =>
            {
                var lead = job.Cwd == Workspace.LeadPath;
                Commit(job.Cwd!, lead ? $"lead-{Id:N}.txt" : $"child-{Id:N}.txt", "work");
                agent?.Invoke(lead, job.Cwd!);
            });
            await H.TickAsync();
            H.RunQueued(job => Commit(job.Cwd!, $"final-{Id:N}.txt", "reviewed"));
            await H.TickAsync();
            Assert.Equal(completions + 1, H.Server.Completions.Count);
            Assert.Equal("completed", H.Teams.Get(ChainServer.Url, Id)!.State);
            var finished = DateTimeOffset.Parse(Rows.List().Single(row => row.Key == Key).Team.UpdatedAt!);
            Clock.Now = finished.AddHours(24).AddSeconds(1);
        }

        public PhaseWorkspaceCleanup Cleanup(Func<string, Guid, PhaseUploads>? uploads = null, IJobBackend? backend = null) =>
            H.Cleanup(Clock, uploads, backend);

        /// <summary>One pass, the same as the daily prune (dryRun false) or a dry run.</summary>
        public async Task<List<WorktreeCleanupResult>> Pass(bool dryRun = false, Func<string, Guid, PhaseUploads>? uploads = null,
            IJobBackend? backend = null)
        {
            var results = new List<WorktreeCleanupResult>();
            await new PhaseWorkspacePrune(Cleanup(uploads, backend)).RunAsync(dryRun, results.Add, TestContext.Current.CancellationToken);
            return results;
        }

        public async Task<WorktreeCleanupResult> One(bool dryRun = false) =>
            Assert.Single(await Pass(dryRun), r => r.Path == Root);

        /// <summary>Check K compares this text before and after.</summary>
        public string Snapshot()
        {
            var text = new StringBuilder(Git(H.Repo, "worktree", "list", "--porcelain"));
            foreach (var path in Directory.EnumerateFiles(H.WorkspaceRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                text.Append('\n').Append(path).Append(' ').Append(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
            }
            return text.ToString();
        }

        public void Unchanged(string before)
        {
            Assert.Equal(before, Snapshot());
            Assert.True(Directory.Exists(Lead));
            Assert.True(Directory.Exists(Child));
            Assert.Empty(Directory.EnumerateDirectories(Root, ".removing-*"));
            Assert.Null(Rows.Removal(Key));
        }

        public void Sql(string sql, params (string Name, object Value)[] parameters)
        {
            using var connection = H.Database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) { command.Parameters.AddWithValue(name, value); }
            command.ExecuteNonQuery();
        }

        /// <summary>Removes the records that prove a delivery: the verified publications and the WIP row.</summary>
        public void ForgetRecords() => Sql("DELETE FROM prfactory_publications; DELETE FROM prfactory_wip;");

        /// <summary>A squash commit on the default branch, and no remote work branch.</summary>
        public void SquashAndDeleteBranch()
        {
            var tree = Git(Lead, "rev-parse", "HEAD^{tree}");
            var squash = Git(H.Repo, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit-tree", tree, "-p", H.BaseSha, "-m", "squash");
            Git(H.Repo, "push", "origin", squash + ":refs/heads/main");
            Git(H.Repo, "push", "origin", ":refs/heads/" + Workspace.PublishBranch);
        }

        public void Dispose() => H.Dispose();
    }

    static void Write(string directory, string relative, string content)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    static byte[] WithBom(string text) => [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)];

    static void Kept(WorktreeCleanupResult result, string reason)
    {
        Assert.Equal(("kept", reason), (result.Outcome, result.Reason));
    }

    static void Removed(Phase phase, WorktreeCleanupResult result)
    {
        Assert.Equal("removed", result.Outcome);
        Assert.False(Directory.Exists(phase.Lead));
        Assert.False(Directory.Exists(phase.Child));
    }

    const string BuildRules = "[Dd]ebug/\n**/[Bb]in/*\n[Oo]bj/\n";

    static Task<Phase> FinishWithBuildOutput(string rules = "") => Phase.Finish((lead, path) =>
    {
        if (!lead) { return; }
        Write(path, "src/App/bin/Debug/app.dll", "x");
        Write(path, "src/App/obj/app.cache", "x");
    }, prepare: h => File.AppendAllText(Path.Combine(h.Repo, ".git/info/exclude"), BuildRules + rules));

    [Fact]
    public async Task Build_output_that_git_reports_below_bin_does_not_stop_the_removal()
    {
        using var f = await FinishWithBuildOutput();
        Assert.Contains("!! src/App/bin/Debug/", Git(f.Lead, "status", "--porcelain", "--ignored=matching"));

        Assert.Equal("would_remove", (await f.One(dryRun: true)).Outcome);
        Removed(f, await f.One());
    }

    [Theory]
    [InlineData("src/App/appsettings.Local.json", "appsettings.Local.json\n", "src/App/appsettings.Local.json")]
    [InlineData("src/Debug/out.txt", "", "src/Debug/")]
    [InlineData("src/App/bin/.env", ".env\n", "src/App/bin/.env")]
    [InlineData("src/Web/logs/server.log", "logs/\n", "src/Web/logs/")]
    public async Task Ignored_content_that_is_not_build_output_stops_the_removal_and_is_named(string file, string rule, string detail)
    {
        using var f = await FinishWithBuildOutput(rule);
        Write(f.Lead, file, "keep");
        var before = f.Snapshot();

        var result = await f.One();

        Kept(result, PhaseWorkspaceReasons.IgnoredFiles);
        Assert.Equal([detail], result.Details!);
        f.Unchanged(before);
    }

    [Fact]
    public async Task Build_output_below_bin_in_a_submodule_still_stops_the_removal()
    {
        using var f = await Phase.Finish();
        var module = AddSubmodule(f);
        // The module of the fixture ignores bin/ itself, so git would report bin/. Deliver the rules that make it report bin/Debug/.
        Write(module, ".gitignore", BuildRules);
        Git(module, "add", ".gitignore");
        Git(module, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-m", "rules");
        Git(module, "push", "origin", "HEAD:refs/heads/main");
        Git(f.Lead, "add", "libs/module");
        Git(f.Lead, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-m", "rules");
        Git(f.Lead, "push", "origin", "HEAD:refs/heads/" + f.Workspace.PublishBranch);
        Write(module, "bin/Debug/app.dll", "x");
        Assert.Equal("!! bin/Debug/", Git(module, "status", "--porcelain", "--ignored=matching"));

        var result = await f.One();

        Kept(result, PhaseWorkspaceReasons.IgnoredFiles);
        Assert.StartsWith("libs/module", Assert.Single(result.Details!), StringComparison.Ordinal);
    }

    // T01
    [Fact]
    public async Task Finished_delivered_workspace_is_removed_and_its_branches_stay()
    {
        using var outside = new TempStateDir();
        File.WriteAllText(outside.File("precious.txt"), "keep");
        using var f = await Phase.Finish((lead, path) =>
        {
            if (lead) { Directory.CreateSymbolicLink(Path.Combine(path, "node_modules"), outside.Path); }
        }, prepare: h => File.AppendAllText(Path.Combine(h.Repo, ".git/info/exclude"), "node_modules\n"));
        var (workspace, lead, child) = (f.Workspace, Git(f.Lead, "rev-parse", "HEAD"), Git(f.Child, "rev-parse", "HEAD"));
        var requests = 0;
        f.H.Server.Intercept = _ => { requests++; return null; };
        var publications = new PRFactoryPublicationStore(f.H.Database).VerifiedFor(ChainServer.Url, f.Id, f.H.Server.Item.RepositoryId!.Value);

        var result = Assert.Single(await f.Pass());

        Assert.Equal((workspace.Root, "removed", null), (result.Path, result.Outcome, result.JobId));
        Assert.False(Directory.Exists(workspace.Root));
        Assert.DoesNotContain(workspace.Root, Git(f.H.Repo, "worktree", "list"));
        Assert.Equal(lead, Git(f.H.Repo, "rev-parse", workspace.InternalBranch!));
        Assert.Equal(child, Git(f.H.Repo, "rev-parse", workspace.Members[0].Branch!));
        Assert.Equal(0, requests);
        Assert.Equal("completed", f.H.Teams.Get(ChainServer.Url, f.Id)!.State);
        Assert.Equal(publications, new PRFactoryPublicationStore(f.H.Database).VerifiedFor(ChainServer.Url, f.Id, f.H.Server.Item.RepositoryId!.Value));
        Assert.Null(f.Rows.Removal(f.Key));
        Assert.Equal("keep", File.ReadAllText(outside.File("precious.txt")));
    }

    // T03
    [Fact]
    public async Task A_phase_that_finished_less_than_one_day_ago_stays()
    {
        using var f = await Phase.Finish();
        var limit = f.Clock.Now.AddSeconds(-1);
        f.Clock.Now = limit.AddSeconds(-1);
        var before = f.Snapshot();

        foreach (var dryRun in new[] { true, false })
        {
            var result = await f.One(dryRun);
            Kept(result, PhaseWorkspaceReasons.FinishedLessThanOneDay);
            Assert.Equal(limit, DateTimeOffset.Parse(Assert.Single(result.Details!)));
        }
        f.Unchanged(before);

        f.Sql("UPDATE prfactory_teams SET updated_at='not a time'");
        Kept(await f.One(), PhaseWorkspaceReasons.FinishTimeUnknown);

        f.Sql("UPDATE prfactory_teams SET updated_at=$at", ("$at", limit.AddDays(-1).ToString("O")));
        f.Clock.Now = limit.AddSeconds(1);
        Assert.Equal("removed", (await f.One()).Outcome);
    }

    // T04
    [Fact]
    public async Task A_finished_planning_phase_that_waits_for_approval_is_removed()
    {
        var item = Item("Planning");
        item.TeamPlan = null;
        using var h = new ChainHarness(item);
        await h.TickAsync();
        h.RunQueued(job => Write(job.Cwd!, $"{Ticket}/plan.md", "# Plan"));
        await h.TickAsync();
        Assert.Single(h.Server.Completions);
        var requests = 0;
        h.Server.Intercept = _ => { requests++; return null; };
        var clock = new Clock { Now = DateTimeOffset.UtcNow.AddDays(2) };

        var results = new List<WorktreeCleanupResult>();
        await new PhaseWorkspacePrune(h.Cleanup(clock)).RunAsync(false, results.Add, TestContext.Current.CancellationToken);

        Assert.Equal("removed", Assert.Single(results).Outcome);
        Assert.False(Directory.Exists(results[0].Path));
        Assert.Equal(0, requests);
    }

    // T05
    [Theory]
    [InlineData("claimed")]
    [InlineData("failed")]
    [InlineData("refused")]
    public async Task An_unfinished_or_failed_phase_stays_at_any_age(string state)
    {
        using var f = await Phase.Finish();
        f.Sql("UPDATE prfactory_teams SET state=$state", ("$state", state));
        f.Clock.Now = f.Clock.Now.AddYears(1);
        var before = f.Snapshot();

        foreach (var dryRun in new[] { true, false })
        {
            var result = await f.One(dryRun);
            Kept(result, PhaseWorkspaceReasons.PhaseNotFinished);
            Assert.Equal([state], result.Details!);
        }
        f.Unchanged(before);
    }

    [Fact]
    public async Task A_phase_without_a_repository_keeps_its_directory()
    {
        var item = Item();
        (item.RepositoryId, item.TeamPlan, item.Type, item.TicketArtefactFolder, item.ExpectedOutput) = (null, null, "CustomStep", "", "out.md");
        using var h = new ChainHarness(item) { AllowRepoLess = true };
        await h.TickAsync();
        var workspace = h.Workspaces.Get($"{ChainServer.Url}|{item.Id:D}")!;
        h.Teams.Finish(ChainServer.Url, item.Id, "completed");

        var results = new List<WorktreeCleanupResult>();
        await new PhaseWorkspacePrune(h.Cleanup(new Clock { Now = DateTimeOffset.UtcNow.AddDays(2) }))
            .RunAsync(false, results.Add, TestContext.Current.CancellationToken);

        Kept(Assert.Single(results), PhaseWorkspaceReasons.NoRepository);
        Assert.True(Directory.Exists(workspace.LeadPath));
    }

    sealed class IdleBackend : IJobBackend, IInteractiveSessionStop
    {
        public IBackendRun Start(BackendRequest request) => throw new NotSupportedException();
        public bool HasIdleSession(string sessionId) => true;
        public bool StopIdleSession(string sessionId) => false;
        public void StopAllIdleSessions() { }
    }

    // T06
    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    [InlineData("needs_reconciliation")]
    [InlineData("agent")]
    [InlineData("external")]
    public async Task A_workspace_in_use_stays(string use)
    {
        using var f = await Phase.Finish();
        // A job that an agent submitted itself: it has a cwd in the lead and no member row.
        string? job = null;
        if (use is "queued" or "running" or "needs_reconciliation")
        {
            job = f.H.Accept.Execute(new SubmitJobRequest("agent-job", "x", null, false) { Backend = "codex", Cwd = f.Lead }).Job!.JobId;
            if (use != "queued") { f.H.StartOne(); }
            if (use == "needs_reconciliation") { f.Sql("UPDATE jobs SET status='needs_reconciliation' WHERE job_id=$id", ("$id", job)); }
        }
        else
        {
            f.H.Accept.Execute(new SubmitJobRequest("sibling", "x", null, false) { Backend = "codex", Cwd = f.Root + "x" });
        }
        if (use == "external")
        {
            f.H.Teams.RecordExternal(ChainServer.Url, f.Id, "outsider", "outsider", "team", "token", DateTimeOffset.UtcNow.AddHours(1));
        }
        var before = f.Snapshot();

        var result = Assert.Single(await f.Pass(backend: use == "agent" ? new IdleBackend() : null));

        switch (use)
        {
            case "agent": Kept(result, PhaseWorkspaceReasons.AgentLive); break;
            case "external":
                Kept(result, PhaseWorkspaceReasons.ExternalMemberOpen);
                Assert.Equal(["outsider"], result.Details!);
                break;
            default:
                Kept(result, PhaseWorkspaceReasons.JobActive);
                Assert.Equal([job!], result.Details!);
                break;
        }
        f.Unchanged(before);
    }

    // T34
    [Fact]
    public async Task A_job_that_starts_during_the_examination_keeps_the_workspace()
    {
        using var f = await Phase.Finish();
        var before = f.Snapshot();
        string? job = null;

        var result = Assert.Single(await f.Pass(uploads: (server, id) =>
        {
            job = f.H.Accept.Execute(new SubmitJobRequest("late", "x", null, false) { Backend = "codex", Cwd = f.Lead }).Job!.JobId;
            return PRFactoryUploads.Read(f.H.Teams, server, id);
        }));

        Kept(result, PhaseWorkspaceReasons.JobActive);
        Assert.Equal([job!], result.Details!);
        f.Unchanged(before);
    }

    // T07
    [Theory]
    [InlineData("lead")]
    [InlineData("child")]
    [InlineData("detached")]
    [InlineData("switched")]
    public async Task A_commit_that_is_only_on_a_local_branch_stops_the_removal(string where)
    {
        using var f = await Phase.Finish();
        var path = where == "child" ? f.Child : f.Lead;
        if (where == "detached") { Git(path, "checkout", "--detach"); }
        var local = Commit(path, "local.txt", "local");
        if (where == "switched") { Git(path, "checkout", "-b", "elsewhere", "HEAD~1"); }
        var before = f.Snapshot();

        var result = await f.One();

        Kept(result, PhaseWorkspaceReasons.NotDelivered);
        Assert.Equal([local], result.Details!);
        f.Unchanged(before);
    }

    // T08
    [Theory]
    [InlineData("wip")]
    [InlineData("publication")]
    public async Task A_squash_merged_phase_with_a_verified_record_is_removed(string record)
    {
        using var f = await Phase.Finish();
        var (workspace, lead, child) = (f.Workspace, Git(f.Lead, "rev-parse", "HEAD"), Git(f.Child, "rev-parse", "HEAD"));
        f.SquashAndDeleteBranch();
        if (record == "wip")
        {
            f.ForgetRecords();
            new PRFactoryHandoverStore(f.H.Database).SaveWip(new WipRecord(f.Key, "wip/source/PRF-42", lead, null, Reported, "receipt-1"));
        }

        var result = await f.One();

        Assert.Equal("removed", result.Outcome);
        Assert.Equal(lead, Git(f.H.Repo, "rev-parse", workspace.InternalBranch!));
        Assert.Equal(child, Git(f.H.Repo, "rev-parse", workspace.Members[0].Branch!));
    }

    // T09
    [Theory]
    [InlineData("none")]
    [InlineData("pending")]
    [InlineData("rejected")]
    [InlineData("unverified")]
    public async Task A_squash_merged_phase_without_a_record_stays(string record)
    {
        using var f = await Phase.Finish();
        var lead = Git(f.Lead, "rev-parse", "HEAD");
        f.SquashAndDeleteBranch();
        if (record == "unverified") { f.Sql("UPDATE prfactory_publications SET verified_at=NULL"); }
        else { f.ForgetRecords(); }
        if (record is "pending" or "rejected")
        {
            new PRFactoryHandoverStore(f.H.Database).SaveWip(new WipRecord(f.Key, "wip/source/PRF-42", lead, null, record, null));
        }
        var before = f.Snapshot();

        foreach (var dryRun in new[] { true, false })
        {
            var result = await f.One(dryRun);
            Kept(result, PhaseWorkspaceReasons.NotDelivered);
            Assert.Contains(lead, result.Details!);
        }
        f.Unchanged(before);
    }

    // T33
    [Theory]
    [InlineData("wip/source/PRF-42", true)]
    [InlineData("publish", true)]
    [InlineData("main", true)]
    [InlineData("feature/other", false)]
    public async Task Only_accepted_remote_branches_prove_a_delivery(string branch, bool delivered)
    {
        using var f = await Phase.Finish();
        var head = Git(f.Lead, "rev-parse", "HEAD");
        var publish = f.Workspace.PublishBranch!;
        f.ForgetRecords();
        Git(f.H.Repo, "push", "origin", ":refs/heads/" + publish);
        Git(f.H.Repo, "push", "origin", head + ":refs/heads/" + (branch == "publish" ? publish : branch));

        var result = await f.One();

        if (delivered) { Removed(f, result); }
        else { Kept(result, PhaseWorkspaceReasons.NotDelivered); }
    }

    // T33
    [Theory]
    [InlineData("wip/source/PRF-42", true)]
    [InlineData("main", true)]
    [InlineData("wip/source/PRF-42", false)]
    public async Task A_branch_that_moved_on_in_another_clone_proves_only_its_ancestors(string branch, bool descendant)
    {
        using var f = await Phase.Finish();
        using var other = new TempStateDir();
        var head = Git(f.Lead, "rev-parse", "HEAD");
        f.ForgetRecords();
        Git(f.H.Repo, "push", "origin", ":refs/heads/" + f.Workspace.PublishBranch);
        Git(f.H.Repo, "push", "--force", "origin", head + ":refs/heads/" + branch);
        var clone = other.File("clone");
        Git(other.Path, "clone", "--quiet", "--no-local", f.H.Remote, clone);
        Git(clone, "checkout", "--quiet", "--detach", descendant ? "origin/" + branch : f.H.BaseSha);
        var tip = Commit(clone, "elsewhere.txt", "elsewhere");
        Git(clone, "push", "--force", "origin", "HEAD:refs/heads/" + branch);
        var refs = Git(f.H.Repo, "for-each-ref");
        var objects = Git(f.H.Repo, "count-objects", "-v");
        var before = f.Snapshot();

        var dry = await f.One(dryRun: true);

        f.Unchanged(before);
        Assert.Equal(refs, Git(f.H.Repo, "for-each-ref"));
        Assert.Equal(objects, Git(f.H.Repo, "count-objects", "-v"));
        var result = await f.One();
        if (descendant)
        {
            Assert.Equal("would_remove", dry.Outcome);
            Removed(f, result);
        }
        else
        {
            Kept(dry, PhaseWorkspaceReasons.NotDelivered);
            Kept(result, PhaseWorkspaceReasons.NotDelivered);
            Assert.Contains(head, result.Details!);
        }
        Assert.DoesNotContain(tip, Git(f.H.Repo, "for-each-ref"));
    }

    static Action<bool, string> LeadWrites(string relative, byte[] content) => (lead, path) =>
    {
        if (!lead) { return; }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(path, relative))!);
        File.WriteAllBytes(Path.Combine(path, relative), content);
    };

    // T10
    [Theory]
    [InlineData("report.md", false, false)]
    [InlineData("report.md", true, false)]
    [InlineData("attachments/log.txt", false, false)]
    [InlineData("attachments/log.txt", true, false)]
    [InlineData("report.md", false, true)]
    public async Task Uploaded_unchanged_ticket_files_do_not_stop_the_removal(string name, bool bom, bool ignored)
    {
        using var f = await Phase.Finish(LeadWrites($"{Ticket}/{name}", bom ? WithBom("text") : "text"u8.ToArray()), blobs: true,
            prepare: h => { if (ignored) { File.AppendAllText(Path.Combine(h.Repo, ".git/info/exclude"), Ticket + "/\n"); } });
        var server = ChainServer.Url;

        var result = await f.One();

        Removed(f, result);
        Assert.False(Directory.Exists(result.Path));
        var uploads = PRFactoryUploads.Read(f.H.Teams, server, f.Id);
        Assert.NotEmpty(name.StartsWith("attachments/", StringComparison.Ordinal) ? uploads.Attachments : uploads.Documents);
    }

    // T10
    [Theory]
    [InlineData("report.md", "docs/tickets/PRF-42/report.md")]
    [InlineData("attachments/log.txt", "attachments/")]
    public async Task Individually_ignored_uploads_are_decided_by_their_content(string name, string pattern)
    {
        var relative = $"{Ticket}/{name}";
        Action<ChainHarness> ignore = h => File.AppendAllText(Path.Combine(h.Repo, ".git/info/exclude"), pattern + "\n");

        using (var unchanged = await Phase.Finish(LeadWrites(relative, "text"u8.ToArray()), blobs: true, prepare: ignore))
        {
            Removed(unchanged, await unchanged.One());
        }

        using var f = await Phase.Finish(LeadWrites(relative, "text"u8.ToArray()), blobs: true, prepare: ignore);
        Write(f.Lead, relative, "changed");
        var before = f.Snapshot();

        var result = await f.One();

        Kept(result, PhaseWorkspaceReasons.IgnoredFiles);
        Assert.Equal([relative], result.Details!);
        f.Unchanged(before);
    }

    // T11
    [Theory]
    [InlineData("new", "dirty")]
    [InlineData("changed", "dirty")]
    [InlineData("bom", "dirty")]
    [InlineData("folder", "dirty")]
    [InlineData("coverage", "dirty")]
    [InlineData("coverage-ignored", "ignored_files")]
    [InlineData("not-uploaded", "dirty")]
    public async Task A_ticket_file_that_is_not_the_uploaded_one_stays_and_is_shown(string change, string reason)
    {
        using var f = await Phase.Finish((lead, path) =>
        {
            if (!lead) { return; }
            Write(path, $"{Ticket}/report.md", "# Report");
            Write(path, $"{Ticket}/attachments/log.txt", "log");
        }, blobs: true, prepare: h =>
        {
            if (change == "coverage-ignored") { File.AppendAllText(Path.Combine(h.Repo, ".git/info/exclude"), "coverage.xml\n"); }
        });
        var relative = change switch
        {
            "new" => $"{Ticket}/later.md",
            "changed" => $"{Ticket}/report.md",
            "bom" or "not-uploaded" => $"{Ticket}/attachments/log.txt",
            "folder" => $"{Ticket}/sub/report.md",
            _ => $"{Ticket}/attachments/coverage.xml",
        };
        if (change == "bom") { File.WriteAllBytes(Path.Combine(f.Lead, relative), WithBom("log")); }
        else if (change == "not-uploaded") { f.Sql("UPDATE prfactory_attachments SET uploaded=0"); }
        else { Write(f.Lead, relative, change == "folder" ? "# Report" : "changed"); }
        var before = f.Snapshot();

        var result = await f.One();

        Kept(result, reason);
        Assert.Contains(relative, result.Details!);
        f.Unchanged(before);
    }

    // T12
    [Theory]
    [InlineData("changed", true, "dirty")]
    [InlineData("deleted", false, "dirty")]
    [InlineData("untracked", true, "dirty")]
    [InlineData("name with space å.txt", false, "dirty")]
    [InlineData(".env", true, "ignored_files")]
    [InlineData("bin", false, "ignored_files")]
    [InlineData("bin/out.dll", true, null)]
    [InlineData("bin/untracked.cs", false, "dirty")]
    public async Task Other_files_stop_the_removal_but_build_output_does_not(string file, bool inLead, string? reason)
    {
        using var f = await Phase.Finish(prepare: h => File.AppendAllText(Path.Combine(h.Repo, ".git/info/exclude"),
            file == "bin/untracked.cs" ? "" : ".env\nbin\n"));
        var path = inLead ? f.Lead : f.Child;
        var expected = file;
        if (file == "changed") { expected = "base.txt"; File.WriteAllText(Path.Combine(path, expected), "changed"); }
        else if (file == "deleted") { expected = "base.txt"; File.Delete(Path.Combine(path, expected)); }
        else { Write(path, file, "x"); }
        var before = f.Snapshot();

        var result = await f.One();

        if (reason is null) { Removed(f, result); return; }
        Kept(result, reason);
        Assert.Contains(expected, result.Details!);
        f.Unchanged(before);
    }

    // T12
    [Theory]
    [InlineData("--assume-unchanged", true)]
    [InlineData("--assume-unchanged", false)]
    [InlineData("--skip-worktree", true)]
    [InlineData("--skip-worktree", false)]
    public async Task A_tracked_edit_that_git_status_hides_stops_the_removal(string flag, bool inLead)
    {
        using var f = await Phase.Finish();
        var checkout = inLead ? f.Lead : f.Child;
        Git(checkout, "update-index", flag, "base.txt");
        File.WriteAllText(Path.Combine(checkout, "base.txt"), "local setting");
        Assert.Empty(Git(checkout, "status", "--porcelain", "--untracked-files=no"));
        var index = Git(checkout, "ls-files", "-v", "--stage");
        var before = f.Snapshot();

        foreach (var dryRun in new[] { true, false })
        {
            var result = await f.One(dryRun);
            Kept(result, PhaseWorkspaceReasons.Dirty);
            Assert.Equal(["base.txt"], result.Details!);
        }
        f.Unchanged(before);
        Assert.Equal(index, Git(checkout, "ls-files", "-v", "--stage"));
    }

    // T12
    [Theory]
    [InlineData("--assume-unchanged")]
    [InlineData("--skip-worktree")]
    public async Task A_flagged_file_without_an_edit_does_not_stop_the_removal(string flag)
    {
        using var f = await Phase.Finish();
        Git(f.Lead, "update-index", flag, "base.txt");
        // A sparse checkout leaves a skipped file absent: nothing is lost.
        if (flag == "--skip-worktree") { File.Delete(Path.Combine(f.Child, "base.txt")); Git(f.Child, "update-index", flag, "base.txt"); }

        Removed(f, await f.One());
    }

    // T32
    [Fact]
    public async Task Evidence_of_one_phase_does_not_release_another_phase()
    {
        var document = (bool lead, string path) => { if (lead) { Write(path, $"{Ticket}/report.md", "# Report"); } };
        using var f = await Phase.Finish(document);
        var a = (f.Id, f.Workspace);

        Task Next()
        {
            var item = f.H.Server.Item;
            (item.Id, item.LeaseToken, item.TeamPlan) = (Guid.NewGuid(), Guid.NewGuid(), null);
            f.H.Server.Requeue();
            return f.Run(document);
        }

        await Next();
        var b = f.Workspace;
        var local = Commit(f.Lead, "local.txt", "local");
        await Next();
        var (c, otherKey) = (f.Workspace, $"https://other.test|{a.Id:D}");
        f.Sql("""
            DELETE FROM prfactory_artefact_delivery WHERE work_item_id=$c;
            INSERT INTO prfactory_teams(server,work_item_id,claimed_json,state,created_at,updated_at,uploaded)
                SELECT 'https://other.test',$a,claimed_json,state,created_at,updated_at,uploaded FROM prfactory_teams WHERE work_item_id=$c;
            UPDATE prfactory_workspaces SET workspace_key=$key, snapshot=replace(snapshot,$old,$key) WHERE workspace_key=$old;
            """, ("$a", a.Id.ToString("D")), ("$c", f.Id.ToString("D")), ("$key", otherKey), ("$old", f.Key));
        f.Clock.Now = f.Clock.Now.AddHours(1);

        var results = await f.Pass();

        Assert.Equal("removed", Assert.Single(results, r => r.Path == a.Workspace.Root).Outcome);
        var second = Assert.Single(results, r => r.Path == b.Root);
        Kept(second, PhaseWorkspaceReasons.NotDelivered);
        Assert.Equal([local], second.Details!);
        var third = Assert.Single(results, r => r.Path == c.Root);
        Kept(third, PhaseWorkspaceReasons.Dirty);
        Assert.Contains($"{Ticket}/report.md", third.Details!);
        Assert.True(Directory.Exists(b.LeadPath) && Directory.Exists(c.LeadPath));
    }

    // T15
    [Fact]
    public async Task An_unreadable_remote_keeps_the_workspace_without_credentials()
    {
        using var f = await Phase.Finish();
        var head = Git(f.Lead, "rev-parse", "HEAD");
        f.ForgetRecords();
        var url = "https://user:MARKER-secret@127.0.0.1:1/repo.git";
        Git(f.H.Repo, "remote", "set-url", "origin", url);
        f.Sql("UPDATE prfactory_workspaces SET snapshot=replace(snapshot,$old,$new)", ("$old", JsonEncodedText.Encode(f.H.Remote).ToString()), ("$new", url));
        var before = f.Snapshot();

        foreach (var dryRun in new[] { true, false })
        {
            var result = await f.One(dryRun);
            Kept(result, PhaseWorkspaceReasons.RemoteUnreadable);
            Assert.Contains("ls-remote", Assert.Single(result.Details!));
            Assert.DoesNotContain("MARKER", string.Join('\n', result.Details!));
        }
        f.Unchanged(before);
        Assert.DoesNotContain(f.H.Logs, line => line.Contains("MARKER", StringComparison.Ordinal));

        Git(f.H.Repo, "remote", "set-url", "origin", f.H.Remote);
        var other = await f.One();
        Kept(other, PhaseWorkspaceReasons.RemoteUnreadable); // origin is not the recorded remote
        Git(f.H.Repo, "remote", "set-url", "origin", url);

        new PRFactoryHandoverStore(f.H.Database).SaveWip(new WipRecord(f.Key, "wip/source/PRF-42", head, null, Reported, "receipt-1"));
        Removed(f, await f.One());
    }

    // T16
    [Theory]
    [InlineData("locked")]
    [InlineData("file")]
    public async Task A_failed_removal_is_shown_as_kept_with_its_reason(string failure)
    {
        if (failure == "file" && (OperatingSystem.IsWindows() || Environment.UserName == "root")) { return; }
        using var f = await Phase.Finish();
        if (failure == "locked") { Git(f.H.Repo, "worktree", "lock", f.Lead); }
        var held = failure == "file" ? Directory.CreateDirectory(Path.Combine(f.Child, "bin")).FullName : null;
        if (held is not null)
        {
            File.AppendAllText(Path.Combine(f.H.Repo, ".git/info/exclude"), "bin/\n");
            File.WriteAllText(Path.Combine(held, "out.dll"), "x");
            File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        var before = failure == "locked" ? f.Snapshot() : "";
        var removing = Path.Combine(f.Root, ".removing-child-" + f.Workspace.Members[0].Order);
        try
        {
            var result = await f.One();

            switch (failure)
            {
                case "locked":
                    Kept(result, PhaseWorkspaceReasons.WorktreeLocked);
                    f.Unchanged(before);
                    break;
                default:
                    Kept(result, PhaseWorkspaceReasons.RemoveFailed);
                    Assert.Contains(result.Details!, line => line.Contains(removing, StringComparison.Ordinal));
                    var link = Path.Combine(removing, ".git");
                    if (File.Exists(link)) { File.Delete(link); }
                    var kept = f.Snapshot();
                    var later = await f.One(dryRun: true);
                    Kept(later, PhaseWorkspaceReasons.RemoveFailed);
                    Assert.Equal(f.Rows.Removal(f.Key)!.Error, later.Details![0]);
                    Assert.Equal(kept, f.Snapshot());
                    break;
            }
        }
        finally
        {
            foreach (var directory in new[] { held, Path.Combine(removing, "bin") })
            {
                if (directory is not null && Directory.Exists(directory) && !OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
        }
    }

    const string Module = "libs/module";

    static readonly string[] Identity = ["-c", "user.name=Test", "-c", "user.email=test@localhost"];

    /// <summary>A new submodule remote with one commit; it ignores build output and .env.</summary>
    static string ModuleRemote(string remotes, string name, string? child)
    {
        var remote = Path.Combine(remotes, name + ".git");
        var seed = Path.Combine(remotes, name + "-seed");
        Git(remotes, "init", "--bare", "-b", "main", remote);
        Git(remotes, "init", "-b", "main", seed);
        File.WriteAllText(Path.Combine(seed, ".gitignore"), "bin/\nobj/\n.env\n");
        Git(seed, "add", ".gitignore");
        if (child is not null) { Git(seed, "-c", "protocol.file.allow=always", "submodule", "add", child, "inner"); }
        Git(seed, [.. Identity, "commit", "-m", name]);
        Git(seed, "push", remote, "main");
        return remote;
    }

    /// <summary>Commits an initialized submodule without local work in a checkout and returns its directory.</summary>
    internal static string AddSubmodule(string checkout, string remotes, bool nested = false, string? name = null)
    {
        var remote = ModuleRemote(remotes, "module", nested ? ModuleRemote(remotes, "inner", null) : null);
        Git(checkout, ["-c", "protocol.file.allow=always", "submodule", "add", .. name is null ? Array.Empty<string>() : ["--name", name], remote, Module]);
        Git(checkout, "-c", "protocol.file.allow=always", "submodule", "update", "--init", "--recursive");
        Git(checkout, [.. Identity, "commit", "-m", "submodule"]);
        return Path.Combine(checkout, "libs", "module");
    }

    /// <summary>One kind of local work, or damage, in a submodule.</summary>
    internal static void Work(string module, string kind)
    {
        void CommitFile() { Write(module, "local.txt", "x"); Git(module, "add", "local.txt"); Git(module, [.. Identity, "commit", "-m", "local"]); }
        switch (kind)
        {
            case "changed": File.AppendAllText(Path.Combine(module, ".gitignore"), "more\n"); break;
            case "new": Write(module, "new.txt", "x"); break;
            case "ignored": Write(module, ".env", "SECRET"); break;
            case "commit": CommitFile(); break;
            case "stash":
                File.AppendAllText(Path.Combine(module, ".gitignore"), "more\n");
                Git(module, [.. Identity, "stash"]);
                break;
            case "branch":
                var start = Git(module, "rev-parse", "HEAD");
                Git(module, "switch", "-c", "side");
                CommitFile();
                Git(module, "switch", "--detach", start);
                break;
            default: File.WriteAllText(Path.Combine(module, ".git"), "broken"); break;
        }
    }

    /// <summary>A clean, delivered submodule in the lead.</summary>
    static string AddSubmodule(Phase f, bool nested = false, string? name = null)
    {
        var remotes = Directory.CreateDirectory(Path.Combine(f.H.WorkspaceRoot + "-modules", Guid.NewGuid().ToString("N"))).FullName;
        var module = AddSubmodule(f.Lead, remotes, nested, name);
        Git(f.Lead, "push", "-f", "origin", "HEAD:refs/heads/" + f.Workspace.PublishBranch);
        return module;
    }

    [Fact]
    public async Task A_checkout_with_a_clean_submodule_is_removed()
    {
        using var f = await Phase.Finish();
        AddSubmodule(f);
        var lead = f.Lead;

        Removed(f, await f.One());

        Assert.DoesNotContain(lead, Git(f.H.Repo, "worktree", "list"));
        Assert.Null(f.Rows.Removal(f.Key));
    }

    [Theory]
    [InlineData("changed", "dirty")]
    [InlineData("new", "dirty")]
    [InlineData("commit", "not_delivered")]
    [InlineData("stash", "not_delivered")]
    [InlineData("branch", "not_delivered")]
    [InlineData("ignored", "ignored_files")]
    [InlineData("broken", "git_unknown")]
    public async Task Local_work_in_a_submodule_keeps_the_checkout_and_names_it(string work, string reason)
    {
        using var f = await Phase.Finish();
        Work(AddSubmodule(f), work);
        var before = f.Snapshot();

        foreach (var dryRun in new[] { true, false })
        {
            var result = await f.One(dryRun);
            Kept(result, reason);
            Assert.All(result.Details!, line => Assert.StartsWith(Module + ": ", line));
        }
        f.Unchanged(before);
    }

    [Theory]
    [InlineData("nested")]
    [InlineData("absent")]
    [InlineData("absent-named")]
    public async Task Work_in_a_nested_or_absent_submodule_keeps_the_checkout(string place)
    {
        using var f = await Phase.Finish();
        // A submodule name can be different from its path. The result must give the path.
        var module = AddSubmodule(f, nested: place == "nested", name: place == "absent-named" ? "engine" : null);
        if (place == "nested") { Work(Path.Combine(module, "inner"), "new"); }
        else
        {
            var start = Git(module, "rev-parse", "HEAD");
            Work(module, "branch");
            Git(f.Lead, "submodule", "deinit", "-f", Module);
            Assert.False(File.Exists(Path.Combine(module, ".git")));
        }

        foreach (var dryRun in new[] { true, false })
        {
            var result = await f.One(dryRun);
            Kept(result, place == "nested" ? PhaseWorkspaceReasons.Dirty : PhaseWorkspaceReasons.NotDelivered);
            Assert.NotEmpty(result.Details!);
            Assert.All(result.Details!, line => Assert.StartsWith(place == "nested" ? Module + "/inner: " : Module + ": commit ", line));
        }
        Assert.True(Directory.Exists(f.Lead));
        Assert.True(Directory.Exists(f.Child));
    }

    [Fact]
    public async Task Build_output_in_a_submodule_does_not_stop_the_removal()
    {
        using var f = await Phase.Finish();
        var module = AddSubmodule(f);
        Write(module, "bin/out.dll", "x");
        Write(module, "obj/out.dll", "x");

        Removed(f, await f.One());
    }

    [Fact]
    public async Task Local_work_in_one_submodule_keeps_all_checkouts()
    {
        using var f = await Phase.Finish();
        // Git status does not show a stash, so only the submodule check stops the removal of the child.
        Work(AddSubmodule(f), "stash");
        var before = f.Snapshot();

        Kept(await f.One(), PhaseWorkspaceReasons.NotDelivered);

        f.Unchanged(before);
    }

    static void OldRefusal(Phase f)
    {
        f.Rows.BeginRemoval(f.Key, f.H.Repo, DateTimeOffset.UtcNow);
        f.Rows.FailRemoval(f.Key, "fatal: working trees containing submodules cannot be moved or removed");
    }

    [Fact]
    public async Task A_checkout_that_an_earlier_version_refused_is_removed()
    {
        using var f = await Phase.Finish();
        AddSubmodule(f);
        OldRefusal(f);

        Assert.Equal("would_remove", (await f.One(dryRun: true)).Outcome);
        Removed(f, await f.One());
        Assert.Null(f.Rows.Removal(f.Key));
    }

    /// <summary>The state that a daemon leaves when it stops after it renamed the lead checkout.</summary>
    static string InterruptRenamed(Phase f, bool recorded)
    {
        var removing = Path.Combine(f.Root, ".removing-lead");
        Directory.Move(f.Lead, removing);
        f.Rows.BeginRemoval(f.Key, f.H.Repo, DateTimeOffset.UtcNow);
        if (recorded) { f.Rows.BeginDelete(f.Key, removing, PhaseWorkspaceCleanup.Serialize(PhaseWorkspaceCleanup.Entries(removing, []))); }
        return removing;
    }

    [Theory]
    [InlineData("renamed-only")]
    [InlineData("files-gone")]
    [InlineData("directory-gone")]
    public async Task An_interrupted_removal_with_a_submodule_completes(string interruption)
    {
        using var f = await Phase.Finish();
        AddSubmodule(f);
        var lead = f.Lead;
        var removing = InterruptRenamed(f, recorded: interruption != "renamed-only");
        if (interruption == "files-gone")
        {
            File.Delete(Path.Combine(removing, "base.txt"));
            File.Delete(Path.Combine(removing, "libs", "module", ".git"));
        }
        if (interruption == "directory-gone") { Directory.Delete(removing, recursive: true); }

        Removed(f, await f.One());

        Assert.False(Directory.Exists(removing));
        Assert.DoesNotContain(lead, Git(f.H.Repo, "worktree", "list"));
        Assert.Null(f.Rows.Removal(f.Key));
    }

    [Theory]
    [InlineData("added.txt")]
    [InlineData(".gitignore")]
    public async Task A_new_file_in_an_interrupted_submodule_stays(string file)
    {
        using var f = await Phase.Finish();
        AddSubmodule(f);
        var removing = InterruptRenamed(f, recorded: true);
        var path = Path.Combine(removing, "libs", "module", file);
        File.WriteAllText(path, "the user's bytes");

        var result = await f.One();

        Kept(result, PhaseWorkspaceReasons.Dirty);
        Assert.Contains($"{Module}/{file}", result.Details!);
        Assert.Equal("the user's bytes", File.ReadAllText(path));
    }

    [Fact]
    public async Task A_failed_removal_with_a_submodule_shows_the_error()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") { return; }
        using var f = await Phase.Finish();
        var module = AddSubmodule(f);
        Write(module, "bin/out.dll", "x");
        File.SetUnixFileMode(Path.Combine(module, "bin"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var removing = Path.Combine(f.Root, ".removing-lead");
        try
        {
            var result = await f.One();

            Kept(result, PhaseWorkspaceReasons.RemoveFailed);
            Assert.Equal(f.Rows.Removal(f.Key)!.Error, result.Details![0]);
            Assert.Contains(removing, result.Details!);
        }
        finally
        {
            var held = Path.Combine(removing, "libs", "module", "bin");
            if (Directory.Exists(held)) { File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }
    }

    [Fact]
    public async Task A_locked_checkout_with_a_submodule_stays()
    {
        using var f = await Phase.Finish();
        AddSubmodule(f);
        Git(f.H.Repo, "worktree", "lock", f.Lead);
        var before = f.Snapshot();

        Kept(await f.One(), PhaseWorkspaceReasons.WorktreeLocked);

        f.Unchanged(before);
    }

    /// <summary>The state that a daemon leaves when it stops during the deletion of the lead checkout.</summary>
    static string Interrupt(Phase f, bool recorded, bool moved = true)
    {
        var workspace = f.Workspace;
        var removing = Path.Combine(workspace.Root, ".removing-lead");
        if (moved) { Git(f.H.Repo, "worktree", "move", workspace.LeadPath, removing); }
        var entries = PhaseWorkspaceCleanup.Entries(removing, []);
        f.Rows.BeginRemoval(f.Key, f.H.Repo, DateTimeOffset.UtcNow);
        if (recorded) { f.Rows.BeginDelete(f.Key, removing, PhaseWorkspaceCleanup.Serialize(entries)); }
        return removing;
    }

    // T17
    [Theory]
    [InlineData("files-gone")]
    [InlineData("directory-gone")]
    [InlineData("moved-only")]
    public async Task The_pass_continues_and_a_later_run_completes_an_interrupted_removal(string interruption)
    {
        using var f = await Phase.Finish();
        var removing = Interrupt(f, recorded: interruption != "moved-only");
        if (interruption == "files-gone")
        {
            var admin = File.ReadAllText(Path.Combine(removing, ".git"))["gitdir: ".Length..].Trim();
            File.Delete(Path.Combine(removing, ".git"));
            Directory.Delete(admin, recursive: true);
            File.Delete(Path.Combine(removing, "base.txt"));
        }
        if (interruption == "directory-gone") { Directory.Delete(removing, recursive: true); }

        // A second workspace whose mapped repository is gone, examined before the first.
        var broken = f.Workspace with { Key = $"{ChainServer.Url}|{Guid.Empty:D}", RepositoryPath = f.H.Repo + "-gone" };
        var root = Path.Combine(f.H.WorkspaceRoot, "broken");
        broken = broken with { Root = root, LeadPath = Path.Combine(root, "lead"), StagingPath = Path.Combine(root, "documents"), Members = [] };
        Directory.CreateDirectory(broken.LeadPath);
        f.Rows.Save(broken);
        f.Sql("""
            INSERT INTO prfactory_teams(server,work_item_id,claimed_json,state,created_at,updated_at,uploaded)
                SELECT server,$id,claimed_json,state,created_at,updated_at,uploaded FROM prfactory_teams
            """, ("$id", Guid.Empty.ToString("D")));

        var before = f.Snapshot();
        var dry = await f.Pass(dryRun: true);
        Assert.Equal(2, dry.Count);
        Kept(Assert.Single(dry, r => r.Path == f.Root), PhaseWorkspaceReasons.RemoveFailed);
        Assert.Equal(before, f.Snapshot());

        var results = await f.Pass();

        Assert.Equal(2, results.Count);
        Kept(Assert.Single(results, r => r.Path == root), PhaseWorkspaceReasons.GitUnknown);
        var done = Assert.Single(results, r => r.Path != root);
        Assert.Equal("removed", done.Outcome);
        Assert.False(Directory.Exists(done.Path));
        Assert.Null(f.Rows.Removal(f.Key));
        Assert.Equal("", Git(f.H.Repo, "worktree", "prune", "--dry-run"));
    }

    [Fact]
    public async Task Both_the_original_and_the_private_path_keep_the_workspace()
    {
        using var f = await Phase.Finish();
        var removing = Interrupt(f, recorded: false);
        Directory.CreateDirectory(f.Lead);

        var result = await f.One();

        Kept(result, PhaseWorkspaceReasons.RemoveFailed);
        Assert.Contains(removing, result.Details!);
        Assert.Contains(f.Lead, result.Details!);
    }

    [Fact]
    public async Task A_checkout_that_a_user_deleted_is_removed_after_its_branch_check()
    {
        using var f = await Phase.Finish();
        Directory.Delete(f.Child, recursive: true);

        Removed(f, await f.One());

        Assert.False(Directory.Exists(f.Root));
        Assert.Equal("", Git(f.H.Repo, "worktree", "prune", "--dry-run"));
    }

    // T29
    [Theory]
    [InlineData("refused")]
    [InlineData("interrupted-sibling")]
    public async Task A_file_deleted_by_a_user_after_a_refusal_keeps_the_remaining_checkouts(string setup)
    {
        using var f = await Phase.Finish();
        string path;
        if (setup == "refused")
        {
            // An earlier version removed the child and then got a refusal for the lead.
            AddSubmodule(f);
            OldRefusal(f);
            Git(f.H.Repo, "worktree", "remove", f.Child);
            path = f.Lead;
        }
        else
        {
            var removing = Interrupt(f, recorded: true);
            Assert.True(Directory.Exists(removing));
            path = f.Child;
        }
        File.Delete(Path.Combine(path, "base.txt"));

        var result = await f.One();

        Kept(result, PhaseWorkspaceReasons.Dirty);
        Assert.Contains("base.txt", result.Details!);
        Assert.True(Directory.Exists(path));
        if (setup != "refused") { Assert.True(Directory.Exists(Path.Combine(f.Root, ".removing-lead"))); }
    }

    // T30
    [Theory]
    [InlineData("added", "dirty")]
    [InlineData("changed", "dirty")]
    [InlineData("list", "remove_failed")]
    public async Task A_new_file_in_an_interrupted_checkout_stays(string change, string reason)
    {
        using var f = await Phase.Finish();
        var removing = Interrupt(f, recorded: true);
        var file = change == "added" ? "added.txt" : "base.txt";
        if (change == "list") { f.Sql("UPDATE prfactory_workspace_removals SET deleting_entries='{'"); }
        else { File.WriteAllText(Path.Combine(removing, file), "the user's bytes"); }

        var result = await f.One();

        Kept(result, reason);
        if (change != "list")
        {
            Assert.Contains(file, result.Details!);
            Assert.Equal("the user's bytes", File.ReadAllText(Path.Combine(removing, file)));
        }
        Assert.True(Directory.Exists(removing));
        Assert.True(Directory.Exists(f.Child));
    }

    // T18
    [Fact]
    public async Task A_directory_without_a_phase_record_stays()
    {
        using var f = await Phase.Finish();
        var forgotten = f.Root;
        f.Sql("DELETE FROM prfactory_workspace_integrations; DELETE FROM prfactory_workspaces");
        var stray = Path.Combine(f.H.WorkspaceRoot, "stray");
        var publish = Path.Combine(f.H.WorkspaceRoot, $"publish-{Guid.NewGuid():D}");
        Write(stray, "file.txt", "x");
        Write(publish, "lead/file.txt", "x");
        var before = f.Snapshot();

        var results = await f.Pass();

        Assert.Equal(3, results.Count);
        foreach (var path in new[] { forgotten, stray, publish })
        {
            Kept(Assert.Single(results, r => r.Path == path), PhaseWorkspaceReasons.PhaseUnknown);
        }
        Assert.Equal(before, f.Snapshot());
    }

    [Fact]
    public async Task A_checkout_path_that_is_a_link_stays_and_its_target_too()
    {
        using var outside = new TempStateDir();
        File.WriteAllText(outside.File("precious.txt"), "keep");
        using var f = await Phase.Finish();
        Directory.Delete(f.Child, recursive: true);
        Directory.CreateSymbolicLink(f.Child, outside.Path);

        var result = await f.One();

        Kept(result, PhaseWorkspaceReasons.NotOwnedPath);
        Assert.Equal("keep", File.ReadAllText(outside.File("precious.txt")));
        Assert.True(Directory.Exists(f.Lead));
    }

    // T25
    [Fact]
    public async Task Staged_documents_that_were_not_uploaded_stay_and_their_folder_is_shown()
    {
        using var f = await Phase.Finish((lead, path) => Write(path, $"{Ticket}/{(lead ? "report.md" : "notes.md")}", "# Text"));
        var workspace = f.Workspace;
        var staged = Path.Combine(workspace.StagingPath, "child-" + workspace.Members[0].Order, Ticket, "notes.md");
        var bytes = File.ReadAllBytes(staged);

        var first = Assert.Single(await f.Pass());
        var second = Assert.Single(await f.Pass());

        Removed(f, first);
        Assert.Equal(bytes, File.ReadAllBytes(staged));
        Kept(second, PhaseWorkspaceReasons.StagedDocuments);
        foreach (var result in new[] { first, second })
        {
            Assert.Equal(PhaseWorkspaceReasons.StagedDocuments, result.Reason);
            Assert.Equal([workspace.StagingPath], result.Details!);
        }

        using var control = await Phase.Finish((_, path) => Write(path, $"{Ticket}/report.md", "# Report"));
        var all = await control.One();
        Removed(control, all);
        Assert.False(Directory.Exists(all.Path));
    }

    // T31
    [Fact]
    public async Task A_secondary_workspace_that_stays_keeps_the_primary_root_and_the_manifest()
    {
        var secondary = Guid.NewGuid();
        var item = Item();
        item.TeamPlan = null;
        using var h = new ChainHarness(item);
        h.AddSecondary(secondary);
        await h.TickAsync();
        var key = $"{ChainServer.Url}|{item.Id:D}";
        var primary = h.Workspaces.Get(key)!;
        var other = h.Workspaces.Get($"{key}|{secondary:D}")!;
        h.RunQueued(job => Commit(job.Cwd!, "lead.txt", "work"));
        await h.TickAsync();
        Assert.Single(h.Server.Completions);
        var untracked = Path.Combine(other.LeadPath, "untracked.txt");
        File.WriteAllText(untracked, "x");
        var cleanup = h.Cleanup(new Clock { Now = DateTimeOffset.UtcNow.AddDays(2) });
        async Task<List<WorktreeCleanupResult>> Pass()
        {
            var results = new List<WorktreeCleanupResult>();
            await new PhaseWorkspacePrune(cleanup).RunAsync(false, results.Add, TestContext.Current.CancellationToken);
            return results;
        }

        var first = await Pass();

        Assert.Equal([other.Root, primary.Root], first.Select(r => r.Path));
        Kept(first[0], PhaseWorkspaceReasons.Dirty);
        Assert.Equal("removed", first[1].Outcome);
        Assert.False(Directory.Exists(primary.LeadPath));
        Assert.True(Directory.Exists(other.LeadPath));
        Assert.True(File.Exists(Path.Combine(primary.Root, "repositories.json")));

        File.Delete(untracked);
        var second = await Pass();

        Assert.All(second, r => Assert.Equal("removed", r.Outcome));
        Assert.False(Directory.Exists(primary.Root));
    }

    // T20
    [Fact]
    public async Task The_next_phase_starts_from_the_delivered_work_after_the_removal()
    {
        using var f = await Phase.Finish();
        var (head, branch) = (Git(f.Lead, "rev-parse", "HEAD"), f.Workspace.PublishBranch!);
        Removed(f, await f.One());
        var item = f.H.Server.Item;
        (item.Id, item.LeaseToken, item.TeamPlan, item.StartFromBranch, item.StartCommitSha) = (Guid.NewGuid(), Guid.NewGuid(), null, branch, head);
        f.H.Server.Requeue();

        await f.H.TickAsync();
        f.H.RunQueued(job =>
        {
            Assert.Equal(head, Git(job.Cwd!, "rev-parse", "HEAD"));
            Commit(job.Cwd!, "next.txt", "next");
        });
        await f.H.TickAsync();

        Assert.Equal(2, f.H.Server.Completions.Count);
        Assert.Empty(f.H.Server.Failures);
    }

    // T36
    [Theory]
    [InlineData(5)]
    [InlineData(4)]
    public async Task A_failure_that_only_the_server_recorded_keeps_the_workspace(int status)
    {
        var item = Item();
        item.TeamPlan = null;
        using var h = new ChainHarness(item);
        await h.TickAsync();
        var workspace = h.Workspaces.Get($"{ChainServer.Url}|{item.Id:D}")!;
        h.Server.Status = status;
        h.Server.Offered = false;
        for (var tick = 0; tick < 3; tick++) { await h.TickAsync(); }
        Assert.Equal("failed", h.Teams.Get(ChainServer.Url, item.Id)!.State);

        var results = new List<WorktreeCleanupResult>();
        await new PhaseWorkspacePrune(h.Cleanup(new Clock { Now = DateTimeOffset.UtcNow.AddYears(1) }))
            .RunAsync(false, results.Add, TestContext.Current.CancellationToken);

        Kept(Assert.Single(results), PhaseWorkspaceReasons.PhaseNotFinished);
        Assert.True(Directory.Exists(workspace.LeadPath));
    }

    // T26
    [Fact]
    public void Each_cleanup_reason_is_in_the_user_documentation()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AgentTeamForge.slnx"))) { directory = directory.Parent; }
        var usage = File.ReadAllText(Path.Combine(directory!.FullName, "docs", "usage.md"));

        Assert.DoesNotContain(PhaseWorkspaceReasons.All, reason => !usage.Contains($"`{reason}`", StringComparison.Ordinal));
    }

    static Task<Phase> FinishWithMockup() => Phase.Finish(prepare: h =>
    {
        h.Server.ClaimMockupVersion = 3;
        h.Server.Mockup = (_, _) => Task.FromResult(ChainServer.Html(Encoding.UTF8.GetBytes("<p>approved</p>")));
    });

    static string MockupOf(Phase phase) => Path.Combine(phase.Root, "approved-mockup.html");

    // T17
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_approved_mockup_is_removed_with_the_finished_workspace(bool manifest)
    {
        using var f = await FinishWithMockup();
        Assert.True(File.Exists(MockupOf(f)));
        if (manifest) { File.WriteAllText(Path.Combine(f.Root, "repositories.json"), "{}"); }
        var (root, before) = (f.Root, f.Snapshot());

        var dry = await f.One(dryRun: true);
        Assert.Equal(("would_remove", (string?)null), (dry.Outcome, dry.Reason));
        f.Unchanged(before);
        var result = Assert.Single(await f.Pass(), r => r.Path == root);

        Assert.Equal(("removed", (string?)null), (result.Outcome, result.Reason));
        Assert.False(Directory.Exists(root));
    }

    // T18
    [Fact]
    public async Task Another_unknown_file_stays_beside_an_approved_mockup()
    {
        using var f = await FinishWithMockup();
        var (root, notes) = (f.Root, Path.Combine(f.Root, "notes.txt"));
        File.WriteAllText(notes, "mine");

        var dry = await f.One(dryRun: true);
        var result = Assert.Single(await f.Pass(), r => r.Path == root);

        // A dry run does not examine the rest of a root that still has checkouts.
        Assert.Equal("would_remove", dry.Outcome);
        Assert.Equal(PhaseWorkspaceReasons.UnknownFiles, result.Reason);
        Assert.Equal(["notes.txt"], result.Details!);
        Assert.Equal("mine", File.ReadAllText(notes));
    }

    // T26
    [Fact]
    public async Task A_file_with_the_mockup_name_stays_in_a_workspace_without_a_version()
    {
        using var f = await Phase.Finish();
        using var control = await FinishWithMockup();
        File.WriteAllText(MockupOf(f), "mine");
        var (root, controlRoot) = (f.Root, control.Root);

        var dry = await f.One(dryRun: true);
        var result = Assert.Single(await f.Pass(), r => r.Path == root);
        var removed = Assert.Single(await control.Pass(), r => r.Path == controlRoot);

        Assert.Equal(("removed", (string?)null), (removed.Outcome, removed.Reason));
        Assert.False(Directory.Exists(controlRoot));
        Assert.Equal("would_remove", dry.Outcome);
        Assert.Equal(PhaseWorkspaceReasons.UnknownFiles, result.Reason);
        Assert.Equal(["approved-mockup.html"], result.Details!);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "approved-mockup.html")));
    }
}
