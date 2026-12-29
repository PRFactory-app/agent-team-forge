using System.Diagnostics;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>
/// <c>main</c> has base → B (<see cref="ChainHarness.BaseSha"/> is the base before the check), <c>prfactory/start</c> has base → S, and B and S change the same line. The candidate C and the
/// resolved commit R are S with B merged.
/// </summary>
sealed record ConflictWork(ChainHarness H, PRFactoryWorkItem Item, string S, string B, string C, string R) : IDisposable
{
    public const string Resolution = nameof(PRFactoryWorkItemType.ConflictResolution);
    public const string Review = nameof(PRFactoryWorkItemType.ConflictReview);
    public static readonly string Missing = new('1', 40);

    public string Key => $"{ChainServer.Url}|{Item.Id:D}";
    public string Publish => "prfactory/" + Item.Id;
    public void Dispose() => H.Dispose();

    public string Start => Item.Type == Review ? R : Item.Continuation?.CommitSha ?? S;

    public static ConflictWork Create(string type = Resolution, string purpose = "conflict")
    {
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = type,
            TicketKey = "PRF-42",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AttemptCount = 1,
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Resolve the conflict",
            TicketArtefactFolder = "docs/PRF-42",
        };
        item.PublishBranch = "prfactory/" + item.Id;
        var h = new ChainHarness(item);
        h.Server.ConflictResolutionSupported = true;
        var repo = h.Repo;
        ChainHarness.Git(repo, "checkout", "-b", "prfactory/start");
        var s = ChainHarness.Commit(repo, "base.txt", "ticket edit");
        ChainHarness.Git(repo, "checkout", "main");
        var b = ChainHarness.Commit(repo, "base.txt", "main edit");
        var c = Merged("prfactory/candidate");
        var r = Merged("prfactory/resolved");
        ChainHarness.Git(repo, "checkout", "main");
        ChainHarness.Git(repo, "push", "origin", "main", "prfactory/start", "prfactory/candidate", "prfactory/resolved");

        var work = new ConflictWork(h, item, s, b, c, r);
        work.Describe(type, purpose);
        return work;

        string Merged(string branch)
        {
            ChainHarness.Git(repo, "checkout", "-b", branch, "prfactory/start");
            ChainHarness.Git(repo, "-c", "user.name=Test", "-c", "user.email=test@localhost", "merge", "-X", "ours", "--no-edit", "main");
            return ChainHarness.Git(repo, "rev-parse", "HEAD");
        }
    }

    /// <summary>
    /// Sets the type, the claim fields and the literal context as PRFactory sends them. The first resolution has the base
    /// before the check as <c>baseSnapshot</c>; a correction and a review have <c>baseCommitSha</c>.
    /// </summary>
    public void Describe(string type, string purpose = "conflict")
    {
        Item.Type = type;
        var review = type == Review;
        var correction = purpose == "correction";
        var (branch, commit) = review ? ("prfactory/resolved", R) : correction ? ("prfactory/candidate", C) : ("prfactory/start", S);
        var snapshot = review || correction ? B : H.BaseSha;
        Item.Continuation = new(branch, commit);
        Item.BaseSnapshot = new("main", snapshot);
        // A review reads only, and its claim names no publish branch.
        Item.ReadOnly = review;
        if (review) { Item.PublishBranch = null; }
        var head = $"""
              "stoppedWorkItemId": "{Guid.NewGuid()}", "repositoryId": "{Item.RepositoryId}",
              "round": {(correction ? 2 : 1)}, "startCommitSha": "{S}", "baseCommitSha": "{B}",
              "files": ["base.txt"], "methods": [], "answers": [],
            """;
        var task = review ? $"\"kind\": \"conflict-review\", \"version\": 1, \"resolvedCommitSha\": \"{R}\","
            : $"\"kind\": \"conflict-resolution\", \"version\": 1, \"purpose\": \"{purpose}\", \"moreFiles\": 0, "
                + "\"startBranch\": \"prfactory/start\", \"baseBranch\": \"main\", "
                + (correction ? $"\"candidate\": {{ \"branch\": \"prfactory/candidate\", \"commitSha\": \"{C}\" }}, \"finding\": \"Order.Total is wrong\","
                    : "\"candidate\": null, \"finding\": null,");
        Item.ContextJson = $$"""
            {
              {{task}}
            {{head}}
              "workspaceContinuity": {
                "continuation": { "branch": "{{branch}}", "commitSha": "{{commit}}" },
                "baseSnapshot": { "branch": "main", "commitSha": "{{snapshot}}" }
              }
            }
            """;
    }

    public AccountAdmission UseAccounts() => H.Accounts = new AccountAdmission(new AccountWindowStore(H.Database));

    public string RemoteRefs() => ChainHarness.Git(H.Repo, "ls-remote", H.Remote);

    public async Task Ticks(int times = 1)
    {
        for (var i = 0; i < times; i++) { await H.TickAsync(); }
    }

    public static string GitIdentity(string cwd, params string[] args) =>
        ChainHarness.Git(cwd, ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "core.editor=true", .. args]);

    /// <summary>A Git command that is expected to be able to stop on a conflict.</summary>
    public static void TryGit(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in (string[])["-c", "user.name=Test", "-c", "user.email=test@localhost", .. args]) { start.ArgumentList.Add(arg); }
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
    }

    /// <summary>The agent's merge of B with a resolved <c>base.txt</c>.</summary>
    public string Merge(string cwd)
    {
        GitIdentity(cwd, "merge", "-X", "ours", "--no-edit", B);
        return ChainHarness.Git(cwd, "rev-parse", "HEAD");
    }

    public string ErrorOfTheOneFailure(bool shouldRetry = false)
    {
        var failure = System.Text.Json.JsonElement.Parse(Assert.Single(H.Server.Failures));
        Assert.Equal(shouldRetry, failure.GetProperty("shouldRetry").GetBoolean());
        var error = failure.GetProperty("errorMessage").GetString()!;
        // A person reads the reason on the ticket: it names no local path and no job.
        Assert.DoesNotContain(Path.GetTempPath(), error);
        Assert.All(H.Teams.MemberJobs(ChainServer.Url, Item.Id), job => Assert.DoesNotContain(job, error));
        return error;
    }

    public JobRecord Lead() => H.Store.GetJob(Assert.Single(H.Teams.MemberJobs(ChainServer.Url, Item.Id)))!;
}
