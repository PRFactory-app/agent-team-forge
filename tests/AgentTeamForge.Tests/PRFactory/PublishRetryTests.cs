using System.Net;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>A Retry after a failed push publishes the finished commit of the earlier work item without an agent.</summary>
public sealed class PublishRetryTests
{
    static PRFactoryWorkItem Implementation() => new()
    {
        Id = Guid.NewGuid(),
        Type = "Implementation",
        TicketKey = "PRF-16",
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        AttemptCount = 1,
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Implement the ticket",
        TicketArtefactFolder = "docs/PRF-16",
    };

    static void RefusePush(ChainHarness h, string message)
    {
        var hook = Path.Combine(h.Remote, "hooks", "pre-receive");
        File.WriteAllText(hook, $"#!/bin/sh\ncat <<'MESSAGE' >&2\n{message}\nMESSAGE\nexit 1\n");
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    static void AllowPush(ChainHarness h) => File.Delete(Path.Combine(h.Remote, "hooks", "pre-receive"));

    sealed record Source(Guid Id, string Lead, string Head)
    {
        public string Branch => "prfactory/" + Id;
    }

    /// <summary>Runs the source item: the lead commits, then the server receives the failure of the push.</summary>
    static async Task<Source> FailSource(ChainHarness h, Action<JobRecord>? agent = null, string? reply = null, bool refuse = true)
    {
        if (refuse) { RefusePush(h, "MARKER-source"); }
        var id = h.Server.Item.Id;
        await h.TickAsync();
        var lead = Assert.Single(h.RunQueued(job =>
        {
            ChainHarness.Commit(job.Cwd!, "src/feature.txt", "implemented");
            agent?.Invoke(job);
        }, reply is null ? null : _ => reply));
        var head = ChainHarness.Git(lead.Cwd!, "rev-parse", "HEAD");
        await h.TickAsync();
        Assert.Single(h.Server.Failures);
        return new(id, lead.Cwd!, head);
    }

    static Guid OfferRetry(ChainHarness h, Guid source)
    {
        var item = h.Server.Item;
        (item.Id, item.LeaseToken, item.PublishFromWorkItemId) = (Guid.NewGuid(), Guid.NewGuid(), source);
        h.Server.Requeue();
        return item.Id;
    }

    static JsonElement Failure(ChainHarness h, int index) => JsonElement.Parse(h.Server.Failures[index]);
    static string Message(ChainHarness h, int index) => Failure(h, index).GetProperty("errorMessage").GetString()!;
    static string Details(ChainHarness h, int index) => Failure(h, index).GetProperty("errorDetails").GetString()!;
    static string? Kind(ChainHarness h, int index) => Details(h, index) is { Length: > 0 } details
        ? JsonElement.Parse(details).GetProperty("kind").GetString() : null;

    static PublicationReceipt? Row(ChainHarness h, Guid item) =>
        new PRFactoryPublicationStore(h.Database).Get($"{ChainServer.Url}|{item:D}|{h.Server.Item.RepositoryId:D}");

    static void AssertNoQueuedJob(ChainHarness h) => Assert.Null(h.Store.BeginNextAttempt());

    [Theory]
    [InlineData("CodeReview", false)]
    [InlineData("CustomStep", false)]
    [InlineData("Planning", true)]
    [InlineData("Implementation", false)]
    public async Task Only_an_implementation_push_failure_sends_the_publication_kind(string type, bool projectInit)
    {
        var item = Implementation();
        item.Type = type;
        if (projectInit) { item.TicketSource = "ProjectInit"; }
        if (type == "CustomStep") { item.ExpectedOutput = "out.md"; }
        using var h = new ChainHarness(item);

        var source = await FailSource(h);

        Assert.Contains(source.Head, Message(h, 0));
        if (type != "Implementation") { Assert.Equal("", Details(h, 0)); return; }
        var details = JsonElement.Parse(Details(h, 0));
        Assert.Equal(["kind", "baseBranch", "baseSha"], details.EnumerateObject().Select(p => p.Name));
        Assert.Equal("publication-failed", details.GetProperty("kind").GetString());
        Assert.Equal(("main", h.BaseSha), (details.GetProperty("baseBranch").GetString(), details.GetProperty("baseSha").GetString()));
    }

    [Theory]
    [InlineData('"')]
    [InlineData('\'')]
    public async Task A_quoted_password_is_not_in_the_saved_failure_or_the_ticket_message(char quote)
    {
        using var h = new ChainHarness(Implementation());
        RefusePush(h, $"MARKER password={quote}sample private value{quote}");

        await FailSource(h, refuse: false);

        var saved = h.Teams.ArtefactDelivery(ChainServer.Url, h.Server.Item.Id)!.Failure!;
        foreach (var text in new[] { saved, Message(h, 0) })
        {
            Assert.Contains("MARKER", text);
            Assert.DoesNotContain("sample", text);
            Assert.DoesNotContain("private value", text);
        }
    }

    [Fact]
    public async Task A_long_credential_url_is_not_in_the_saved_failure_or_the_ticket_message()
    {
        using var h = new ChainHarness(Implementation());
        RefusePush(h, "MARKER https://user:SECRET" + new string('y', 2500) + "@host.test/r.git");

        await FailSource(h, refuse: false);

        var saved = h.Teams.ArtefactDelivery(ChainServer.Url, h.Server.Item.Id)!.Failure!;
        foreach (var text in new[] { saved, Assert.Single(h.Server.Failures) })
        {
            Assert.Contains("MARKER", text);
            Assert.DoesNotContain("SECRET", text);
        }
    }

    [Fact]
    public async Task Restart_before_the_failure_report_sends_the_same_publication_detail()
    {
        using var h = new ChainHarness(Implementation());
        var bodies = new List<string>();
        h.Server.Intercept = request =>
        {
            if (bodies.Count != 0 || !request.RequestUri!.AbsolutePath.Contains("/fail/", StringComparison.Ordinal)) { return null; }
            bodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            throw new HttpRequestException("response lost");
        };
        RefusePush(h, "MARKER");
        await h.TickAsync();
        h.RunQueued(job => ChainHarness.Commit(job.Cwd!, "src/feature.txt", "implemented"));
        await h.TickAsync();
        PRFactoryWorkItems.ForgetTransportFailures(ChainServer.Url, h.Server.Item.Id);

        await h.TickAsync();

        Assert.Equal(Assert.Single(bodies), Assert.Single(h.Server.Failures));
        Assert.Equal("publication-failed", Kind(h, 0));
        AssertNoQueuedJob(h);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_after_a_wrong_remote_pushes_the_same_commit_without_an_agent(bool removed)
    {
        using var h = new ChainHarness(Implementation());
        await h.TickAsync();
        var lead = Assert.Single(h.RunQueued(job => ChainHarness.Commit(job.Cwd!, "src/feature.txt", "implemented")));
        var source = new Source(h.Server.Item.Id, lead.Cwd!, ChainHarness.Git(lead.Cwd!, "rev-parse", "HEAD"));
        if (removed) { ChainHarness.Git(h.Repo, "remote", "remove", "origin"); }
        else { ChainHarness.Git(h.Repo, "remote", "set-url", "origin", h.Remote + "-wrong"); }
        await h.TickAsync();
        Assert.Equal("publication-failed", Kind(h, 0));
        var sourceRow = Row(h, source.Id);
        ChainHarness.Git(h.Repo, "remote", removed ? "add" : "set-url", "origin", h.Remote);

        var retry = OfferRetry(h, source.Id);
        await h.TickAsync();

        Assert.Equal(source.Head, h.RemoteHead(source.Branch));
        AssertNoQueuedJob(h);
        Assert.Empty(h.Teams.ManagedMembers(ChainServer.Url, retry));
        var completion = Assert.Single(h.Server.Completions);
        Assert.Equal((source.Branch, source.Head),
            (completion.GetProperty("resultBranch").GetString(), completion.GetProperty("resultCommitSha").GetString()));
        Assert.Equal(sourceRow, Row(h, source.Id));
        // The pull request step finds the publication under the retry's own id.
        var verified = Assert.Single(new PRFactoryPublicationStore(h.Database)
            .VerifiedFor(ChainServer.Url, retry, h.Server.Item.RepositoryId!.Value));
        Assert.Equal((source.Branch, source.Head), (verified.PublishBranch, verified.HeadSha));
    }

    [Fact]
    public async Task A_second_push_failure_reports_the_git_reason_and_the_next_retry_finds_the_original_commit()
    {
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        RefusePush(h, "MARKER-second");
        var second = OfferRetry(h, source.Id);
        await h.TickAsync();

        Assert.Contains("MARKER-second", Message(h, 1));
        Assert.Equal("", Details(h, 1));
        AllowPush(h);
        var third = OfferRetry(h, source.Id);
        await h.TickAsync();

        Assert.Equal(source.Head, h.RemoteHead(source.Branch));
        Assert.Single(h.Server.Completions);
        AssertNoQueuedJob(h);
        Assert.Empty(h.Teams.ManagedMembers(ChainServer.Url, second));
        Assert.Empty(h.Teams.ManagedMembers(ChainServer.Url, third));
    }

    [Fact]
    public async Task A_remote_branch_with_other_commits_stays_unchanged_and_the_git_reason_is_reported()
    {
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        AllowPush(h);
        var other = ChainHarness.Commit(h.Repo, "other.txt", "other");
        ChainHarness.Git(h.Repo, "push", "origin", other + ":refs/heads/" + source.Branch);

        OfferRetry(h, source.Id);
        await h.TickAsync();

        Assert.Equal(other, h.RemoteHead(source.Branch));
        Assert.Contains("rejected", Message(h, 1));
        Assert.Empty(h.Server.Completions);
        AssertNoQueuedJob(h);
    }

    [Theory]
    [InlineData("worktree-remove", false)]
    [InlineData("delete-folder", false)]
    [InlineData("delete-folder", true)]
    public async Task A_removed_lead_worktree_is_recovered_and_the_same_commit_is_published(string removal, bool released)
    {
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        AllowPush(h);
        if (removal == "worktree-remove") { ChainHarness.Git(h.Repo, "worktree", "remove", "--force", source.Lead); }
        else { Directory.Delete(source.Lead, recursive: true); }
        if (released) { Release(h, source.Id); }

        var retry = OfferRetry(h, source.Id);
        await h.TickAsync();

        Assert.Equal(source.Head, h.RemoteHead(source.Branch));
        Assert.Single(h.Server.Failures);
        AssertNoQueuedJob(h);
        Assert.Equal(Path.Combine(h.WorkspaceRoot, $"publish-{retry:D}", "lead"), Row(h, retry)!.Intent.LeadPath);
    }

    static void Release(ChainHarness h, Guid source)
    {
        h.Teams.SetAcceptance(ChainServer.Url, source, "reconciliation_needed");
        using var db = h.Database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            DELETE FROM prfactory_members WHERE work_item_id=$id;
            DELETE FROM prfactory_artefact_delivery WHERE work_item_id=$id;
            DELETE FROM prfactory_authority WHERE work_item_id=$id;
            DELETE FROM prfactory_teams WHERE work_item_id=$id;
            DELETE FROM prfactory_workspaces WHERE workspace_key=$key;
            """;
        command.Parameters.AddWithValue("$id", source.ToString("D"));
        command.Parameters.AddWithValue("$key", $"{ChainServer.Url}|{source:D}");
        command.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_absent_from_the_shared_repository_reports_finished_work_missing(bool removeLead)
    {
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        AllowPush(h);
        var branch = ChainHarness.Git(source.Lead, "symbolic-ref", "--short", "HEAD");
        if (removeLead)
        {
            ChainHarness.Git(h.Repo, "worktree", "remove", "--force", source.Lead);
            ChainHarness.Git(h.Repo, "branch", "-D", branch);
        }
        else { ChainHarness.Git(source.Lead, "reset", "--hard", h.BaseSha); }
        ChainHarness.Git(h.Repo, "reflog", "expire", "--expire=now", "--expire-unreachable=now", "--all");
        ChainHarness.Git(h.Repo, "gc", "--quiet", "--prune=now");
        Assert.Null(await JobWorktree.GitAsync(h.Repo, TimeSpan.FromSeconds(10), CancellationToken.None, "cat-file", "-e", source.Head));

        OfferRetry(h, source.Id);
        await h.TickAsync();

        Assert.Equal("finished-work-missing", Kind(h, 1));
        Assert.Null(h.RemoteHead(source.Branch));
        AssertNoQueuedJob(h);
    }

    [Theory]
    [InlineData("corrupt-config")]
    [InlineData("unreadable-pack")]
    [InlineData("access-denied")]
    [InlineData("absent-workspace-root")]
    [InlineData("checkout-blocked")]
    public async Task An_unreadable_repository_is_a_normal_failure_and_starts_no_agent(string problem)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.UserName == "root", "needs Unix file modes");
        if (OperatingSystem.IsWindows()) { return; }
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        AllowPush(h);
        var retry = OfferRetry(h, source.Id);
        var restore = new List<(string Path, UnixFileMode Mode)>();
        void Deny(string path)
        {
            restore.Add((path, File.GetUnixFileMode(path)));
            File.SetUnixFileMode(path, UnixFileMode.None);
        }
        var objects = Path.Combine(h.Repo, ".git", "objects");
        switch (problem)
        {
            case "corrupt-config": File.AppendAllText(Path.Combine(h.Repo, ".git", "config"), "\n[broken\n"); break;
            case "unreadable-pack":
                ChainHarness.Git(h.Repo, "gc", "--quiet");
                foreach (var pack in Directory.GetFiles(Path.Combine(objects, "pack"), "*.pack")) { Deny(pack); }
                break;
            case "access-denied": Deny(Path.Combine(objects, source.Head[..2])); break;
            case "absent-workspace-root": Directory.Move(h.WorkspaceRoot, h.WorkspaceRoot + "-away"); break;
            default:
                Directory.Delete(source.Lead, recursive: true);
                File.WriteAllText(Path.Combine(h.WorkspaceRoot, $"publish-{retry:D}"), "in the way");
                break;
        }

        try { await h.TickAsync(); }
        finally
        {
            foreach (var (path, mode) in restore) { File.SetUnixFileMode(path, mode); }
        }

        Assert.Equal(2, h.Server.Failures.Count);
        Assert.Equal("", Details(h, 1));
        Assert.Null(h.RemoteHead(source.Branch));
        AssertNoQueuedJob(h);
    }

    [Fact]
    public async Task A_released_source_item_with_files_is_published()
    {
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        AllowPush(h);
        Release(h, source.Id);

        OfferRetry(h, source.Id);
        await h.TickAsync();

        Assert.Equal(source.Head, h.RemoteHead(source.Branch));
        AssertNoQueuedJob(h);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_row_of_another_server_or_repository_is_not_published(bool otherRepository)
    {
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        AllowPush(h);
        var row = Row(h, source.Id)!.Intent;
        var other = Guid.NewGuid();
        var server = otherRepository ? ChainServer.Url : "https://other.test";
        var repository = otherRepository ? Guid.NewGuid().ToString("D") : row.RepositoryId;
        var foreign = row with { PublicationId = $"{server}|{other:D}|{repository}", Server = server, WorkItemId = other, RepositoryId = repository };
        new PRFactoryPublicationStore(h.Database).SaveIntent(foreign);

        OfferRetry(h, other);
        await h.TickAsync();

        Assert.Equal("finished-work-missing", Kind(h, 1));
        Assert.Null(h.RemoteHead(source.Branch));
        Assert.Equal(new PublicationReceipt(foreign, null), new PRFactoryPublicationStore(h.Database).Get(foreign.PublicationId));
        AssertNoQueuedJob(h);
    }

    [Theory]
    [InlineData("kept")]
    [InlineData("head-moved")]
    [InlineData("lead-removed")]
    [InlineData("released")]
    public async Task Retry_uploads_the_earlier_documents_result_and_changes_patch(string lead)
    {
        using var h = new ChainHarness(Implementation());
        h.Server.BlobsSupported = true;
        var source = await FailSource(h, job =>
        {
            ChainHarness.Commit(job.Cwd!, "docs/PRF-16/committed.md", "# Committed");
            File.WriteAllText(Path.Combine(job.Cwd!, "docs/PRF-16/uncommitted.md"), "# Uncommitted");
            Directory.CreateDirectory(Path.Combine(job.Cwd!, "docs/PRF-16/attachments"));
            File.WriteAllText(Path.Combine(job.Cwd!, "docs/PRF-16/attachments/notes.txt"), "ATTACHED");
        }, reply: "RESULT of the implementation");
        AllowPush(h);
        Assert.Empty(h.Server.Artefacts);
        if (lead == "head-moved")
        {
            ChainHarness.Git(h.Repo, "branch", "keep", source.Head);
            ChainHarness.Git(source.Lead, "reset", "--hard", h.BaseSha);
        }
        if (lead is "lead-removed" or "released") { Directory.Delete(source.Lead, recursive: true); }
        if (lead == "released") { Release(h, source.Id); }

        OfferRetry(h, source.Id);
        await h.TickAsync();

        var artefacts = Assert.Single(h.Server.Artefacts);
        Assert.Contains("# Committed", artefacts);
        Assert.Contains("# Uncommitted", artefacts);
        Assert.Equal("RESULT of the implementation", Assert.Single(h.Server.Completions).GetProperty("resultMarkdown").GetString());
        var attached = Assert.Single(h.Server.Blobs, b => b.Fields["FileName"] == "notes.txt");
        Assert.Equal("ATTACHED", Encoding.UTF8.GetString(attached.File));
        var patch = Assert.Single(h.Server.Blobs, b => b.Fields["FileName"] == "changes.patch");
        Assert.Equal(("changes.patch", source.Head), (patch.Fields["FileName"], patch.Fields["HeadCommitSha"]));
        Assert.Contains("+implemented", Encoding.UTF8.GetString(patch.File));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task An_oversized_attachment_does_not_lose_the_documents_of_the_finished_commit(bool blobs, bool removed)
    {
        using var h = new ChainHarness(Implementation());
        h.Server.BlobsSupported = blobs;
        var source = await FailSource(h, job =>
        {
            Directory.CreateDirectory(Path.Combine(job.Cwd!, "docs/PRF-16/attachments"));
            File.WriteAllText(Path.Combine(job.Cwd!, "docs/PRF-16/uncommitted.md"), "# Uncommitted");
            File.WriteAllBytes(Path.Combine(job.Cwd!, "docs/PRF-16/attachments/notes.txt"), new byte[11 * 1024 * 1024]);
        }, reply: "RESULT of the implementation");
        AllowPush(h);
        if (removed) { Directory.Delete(source.Lead, recursive: true); }
        else { File.WriteAllText(Path.Combine(source.Lead, "docs/PRF-16/attachments/notes.txt"), "CORRECTED"); }

        OfferRetry(h, source.Id);
        await h.TickAsync();

        Assert.Contains("# Uncommitted", Assert.Single(h.Server.Artefacts));
        if (blobs && removed)
        {
            // The server needs the attachment, and the recovered checkout cannot supply it.
            Assert.Empty(h.Server.Completions);
            Assert.Contains("notes.txt", Message(h, 1));
        }
        else
        {
            Assert.Equal("RESULT of the implementation", Assert.Single(h.Server.Completions).GetProperty("resultMarkdown").GetString());
            if (blobs)
            {
                var attached = Assert.Single(h.Server.Blobs, b => b.Fields["FileName"] == "notes.txt");
                Assert.Equal("CORRECTED", Encoding.UTF8.GetString(attached.File));
            }
        }
        AssertNoQueuedJob(h);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_after_the_push_completes_once_without_a_second_push(bool recovered)
    {
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        AllowPush(h);
        var pushes = Path.Combine(h.Remote, "pushes");
        var hook = Path.Combine(h.Remote, "hooks", "post-receive");
        File.WriteAllText(hook, $"#!/bin/sh\necho push >> '{pushes}'\n");
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        if (recovered) { Directory.Delete(source.Lead, recursive: true); }
        h.Checkpoints = new(name =>
        {
            if (name == "publication.after-push") { throw new IOException("simulated crash"); }
        });
        var retry = OfferRetry(h, source.Id);
        await h.TickAsync();
        Assert.Empty(h.Server.Completions);
        h.Checkpoints = null;

        await h.TickAsync();

        Assert.Single(File.ReadAllLines(pushes));
        Assert.Single(h.Server.Completions);
        Assert.NotNull(Row(h, retry)!.VerifiedAt);
        if (recovered) { Assert.Single(Directory.GetDirectories(h.WorkspaceRoot, "publish-*")); }
        AssertNoQueuedJob(h);
    }

    [Fact]
    public async Task A_publish_retry_is_claimed_while_the_backend_is_at_its_usage_limit()
    {
        using var h = new ChainHarness(Implementation());
        var accounts = new AccountAdmission(new AccountWindowStore(h.Database));
        h.Accounts = accounts;
        var source = await FailSource(h);
        AllowPush(h);
        Assert.True(accounts.BlockIfLimited("codex", PRFactoryWorkItems.DefaultAccount,
            AccountAdmission.EvidenceCode("codex", "codex_error"), "usage limit reached", DateTimeOffset.UtcNow));
        var item = h.Server.Item;
        (item.Id, item.LeaseToken) = (Guid.NewGuid(), Guid.NewGuid());
        h.Server.Requeue();
        await h.TickAsync();
        Assert.Single(h.Server.ClaimBodies); // The normal item is the control: not claimed.

        OfferRetry(h, source.Id);
        await h.TickAsync();

        Assert.Equal(2, h.Server.ClaimBodies.Count);
        Assert.Single(h.Server.Completions);
    }

    [Fact]
    public async Task The_claim_reads_the_exact_publish_source_key_and_keeps_it_across_a_restart()
    {
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        AllowPush(h);
        var retry = OfferRetry(h, source.Id);
        var item = h.Server.Item;
        var body = $$$"""
            {"workItem":{"id":"{{{retry}}}","type":"implementation","ticketKey":"PRF-16","repositoryId":"{{{item.RepositoryId}}}",
            "leaseToken":"{{{item.LeaseToken}}}","agentType":"Codex","prompt":"work","ticketArtefactFolder":"docs/PRF-16",
            "publishFromWorkItemId":"{{{source.Id}}}"}}
            """;
        h.Server.Intercept = request => request.RequestUri!.AbsolutePath.Contains("/claim/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") } : null;
        h.Checkpoints = new(name =>
        {
            if (name == "publication.after-intent") { throw new IOException("simulated crash"); }
        });
        await h.TickAsync();
        var claimed = JsonElement.Parse(h.Teams.Get(ChainServer.Url, retry)!.ClaimedJson);
        Assert.Equal(source.Id, claimed.GetProperty("publishFromWorkItemId").GetGuid());
        h.Checkpoints = null;

        await h.TickAsync();

        Assert.Equal(source.Head, h.RemoteHead(source.Branch));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("empty")]
    [InlineData("secondaries")]
    public async Task An_absent_field_starts_a_normal_implementation(string field)
    {
        var item = Implementation();
        if (field == "empty") { item.PublishFromWorkItemId = Guid.Empty; }
        using var h = new ChainHarness(item);
        if (field == "secondaries")
        {
            h.AddSecondary(Guid.NewGuid());
            item.PublishFromWorkItemId = Guid.NewGuid();
        }

        await h.TickAsync();

        var (lead, _) = h.StartOne();
        Assert.Equal(h.BaseSha, ChainHarness.Git(lead.Cwd!, "rev-parse", "HEAD"));
        AssertNoQueuedJob(h);
    }

    [Theory]
    [InlineData("base-commit")]
    [InlineData("base-moved")]
    [InlineData("previous-step")]
    [InlineData("base-replaced")]
    public async Task Fresh_setup_work_starts_before_the_discarded_commit(string start)
    {
        var item = Implementation();
        item.TicketSource = "ProjectInit";
        using var h = new ChainHarness(item);
        var discarded = ChainHarness.Commit(h.Repo, "discarded.txt", "discarded");
        ChainHarness.Git(h.Repo, "push", "origin", discarded + ":refs/heads/init/PRF-16");
        ChainHarness.Git(h.Repo, "reset", "--hard", h.BaseSha);
        var from = h.BaseSha;
        if (start != "base-commit")
        {
            from = ChainHarness.Commit(h.Repo, start + ".txt", start);
            var branch = start switch { "base-moved" => "main", "base-replaced" => "release", _ => "steps/previous" };
            ChainHarness.Git(h.Repo, "push", "origin", from + ":refs/heads/" + branch);
            item.StartFromBranch = branch;
        }
        else { item.StartFromBranch = "main"; }
        item.StartCommitSha = from;

        await h.TickAsync();
        var (lead, run) = h.StartOne();
        Assert.Equal(from, ChainHarness.Git(lead.Cwd!, "rev-parse", "HEAD"));
        ChainHarness.Commit(lead.Cwd!, "src/new.txt", "new");
        Assert.True(h.Store.Complete(run, "done"));
        await h.TickAsync();

        Assert.Equal(discarded, h.RemoteHead("init/PRF-16"));
        Assert.Single(h.Server.Failures);
    }

    [Fact]
    public async Task The_pull_request_step_accepts_the_retry_publication_and_repeats_to_the_same_pull_request()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "needs a shell script as the ssh transport");
        if (OperatingSystem.IsWindows()) { return; }
        using var h = new ChainHarness(Implementation());
        // A GitHub-shaped remote whose transport is the local bare repository.
        const string url = "git@github.com:acme/demo.git";
        var ssh = Path.Combine(h.Remote, "fake-ssh");
        File.WriteAllText(ssh, $"#!/bin/sh\nfor last; do :; done\nexec ${{last%% *}} '{h.Remote}'\n");
        File.SetUnixFileMode(ssh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ChainHarness.Git(h.Repo, "config", "core.sshCommand", ssh);
        ChainHarness.Git(h.Repo, "remote", "set-url", "origin", url);
        var source = await FailSource(h);
        AllowPush(h);
        var retry = OfferRetry(h, source.Id);
        await h.TickAsync();
        Assert.Single(h.Server.Completions);

        var created = new List<ProcessSpec>();
        Task<ProcessResult> Gh(ProcessSpec spec, CancellationToken ct)
        {
            var args = string.Join(' ', spec.Args);
            if (args.StartsWith("auth token", StringComparison.Ordinal)) { return Task.FromResult(new ProcessResult(0, "gho_FAKEFAKEFAKEFAKEFAKE\n", "")); }
            if (args.StartsWith("api ", StringComparison.Ordinal)) { return Task.FromResult(new ProcessResult(0, source.Head + "\n", "")); }
            if (args.StartsWith("pr create", StringComparison.Ordinal))
            {
                created.Add(spec);
                return Task.FromResult(new ProcessResult(0, "https://github.com/acme/demo/pull/7\n", ""));
            }
            var list = created.Count == 0 ? "[]" : "[{\"number\":7,\"url\":\"https://github.com/acme/demo/pull/7\",\"headRefOid\":\"" + source.Head
                + "\",\"headRefName\":\"" + source.Branch + "\",\"baseRefName\":\"main\",\"isCrossRepository\":false,"
                + "\"headRepository\":{\"name\":\"demo\"},\"headRepositoryOwner\":{\"login\":\"acme\"}}]";
            return Task.FromResult(new ProcessResult(0, list, ""));
        }
        var item = h.Server.Item;
        var repository = item.RepositoryId!.Value;
        var request = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "pullRequestCreate",
            RepositoryId = repository,
            LeaseToken = item.LeaseToken,
            ContextJson = JsonSerializer.Serialize(new PRFactoryPullRequestRequest("pull-request-create", 1, retry, repository,
                source.Branch, source.Head, "main", "PRF-16: Title", "Body"), PRFactoryWorkItemJson.Default.PRFactoryPullRequestRequest),
        };
        var lost = true;
        h.Server.Intercept = message =>
        {
            if (!lost || !message.RequestUri!.AbsolutePath.Contains("/complete/", StringComparison.Ordinal)) { return null; }
            lost = false;
            throw new HttpRequestException("response lost");
        };
        PRFactoryPullRequests Executor() => new(ChainServer.Url, [new RepositoryMapping(repository, h.Repo)], "acme",
            h.Server.Client(), new PRFactoryPublicationStore(h.Database), h.Logs.Add, Gh);
        try { await Executor().HandleAsync(request, TestContext.Current.CancellationToken); }
        catch (HttpRequestException) { }
        await Executor().HandleAsync(request, TestContext.Current.CancellationToken);

        var create = Assert.Single(created);
        Assert.Equal(source.Branch, create.Args[Array.IndexOf(create.Args, "--head") + 1]);
        var result = JsonElement.Parse(h.Server.Completions[^1].GetProperty("resultMarkdown").GetString()!);
        Assert.Equal(7, result.GetProperty("number").GetInt32());
    }

    [Fact]
    public async Task Retry_after_a_prune_publishes_from_the_kept_checkout()
    {
        using var h = new ChainHarness(Implementation());
        var source = await FailSource(h);
        var clock = new LaterClock();
        var results = new List<WorktreeCleanupResult>();

        await new PhaseWorkspacePrune(h.Cleanup(clock)).RunAsync(false, results.Add, TestContext.Current.CancellationToken);

        Assert.Equal(PhaseWorkspaceReasons.PhaseNotFinished, Assert.Single(results).Reason);
        AllowPush(h);
        OfferRetry(h, source.Id);
        await h.TickAsync();
        Assert.Equal(source.Head, h.RemoteHead(source.Branch));
        Assert.Single(h.Server.Completions);
        AssertNoQueuedJob(h);
    }

    sealed class LaterClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddYears(1);
    }

}
