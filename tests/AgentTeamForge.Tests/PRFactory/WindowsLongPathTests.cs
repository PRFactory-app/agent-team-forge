using System.Diagnostics;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>The git configuration variables apply to the full process.</summary>
[CollectionDefinition(nameof(WindowsLongPathTests), DisableParallelization = true)]
public sealed class WindowsGitConfiguration;

/// <summary>Long paths with a real Git for Windows whose own configuration has core.longpaths off.</summary>
[Collection(nameof(WindowsLongPathTests))]
public sealed class WindowsLongPathTests : IDisposable
{
    // Each name is below 255 characters and the relative path is below 260; only the full path in a workspace is longer.
    static readonly string LongFile = string.Join('/', new string('a', 70), new string('b', 70), new string('c', 70), "long.txt");

    readonly TempStateDir _config = new();
    readonly Dictionary<string, string?> _previous = [];

    public WindowsLongPathTests()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        File.WriteAllText(GlobalConfig, "[core]\n\tlongpaths = false\n\tautocrlf = false\n");
        File.WriteAllText(SystemConfig, "");
        Set("GIT_CONFIG_GLOBAL", GlobalConfig);
        Set("GIT_CONFIG_SYSTEM", SystemConfig);
        Set(GitLongPaths.Variable, null);
    }

    string GlobalConfig => _config.File("global.gitconfig");
    string SystemConfig => _config.File("system.gitconfig");

    void Set(string name, string? value)
    {
        _previous.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous) { Environment.SetEnvironmentVariable(name, value); }
        _config.Dispose();
    }

    [Fact]
    public async Task Workspace_with_a_long_path_is_complete_and_the_work_starts()
    {
        using var h = Harness(Item());

        await h.TickAsync();

        Assert.Empty(h.Server.Failures);
        var workspace = Workspace(h);
        AssertComplete(workspace.LeadPath, workspace.StartingSha!);
        Assert.Equal(workspace.LeadPath, Assert.Single(h.RunQueued(_ => { })).Cwd);
        Assert.Empty(h.Server.Failures);
    }

    [Fact]
    public async Task Global_system_and_repository_configuration_are_unchanged()
    {
        using var h = Harness(Item());
        string[] files = [GlobalConfig, SystemConfig, Path.Combine(h.Repo, ".git", "config")];
        var before = files.Select(File.ReadAllBytes).ToArray();
        void AssertUnchanged()
        {
            Assert.Equal(before, files.Select(File.ReadAllBytes));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(h.Repo, ".git"), "config.worktree", SearchOption.AllDirectories));
        }

        await h.TickAsync();
        Assert.Single(h.RunQueued(job =>
        {
            AgentCommit(job.Cwd!, "changed");
            AssertUnchanged();
        }));
        await h.TickAsync();

        Assert.Single(h.Server.Completions);
        AssertUnchanged();
    }

    [Fact]
    public async Task Agent_commit_on_a_long_path_is_in_the_published_branch()
    {
        using var h = Harness(Item());

        await h.TickAsync();
        var commit = "";
        Assert.Single(h.RunQueued(job => commit = AgentCommit(job.Cwd!, "from the agent")));
        await h.TickAsync();

        Assert.Equal(commit, h.RemoteHead($"prfactory/{h.Server.Item.Id}"));
        Assert.Equal("from the agent", ChainHarness.Git(h.Remote, "show", commit + ":" + LongFile));
        Assert.Single(h.Server.Completions);
    }

    [Fact]
    public async Task Long_paths_that_git_refuses_fail_the_work_item_before_an_agent_starts()
    {
        using var h = Harness(Item());
        Set(GitLongPaths.Variable, "'core.longpaths");
        try { await h.TickAsync(); }
        finally { Set(GitLongPaths.Variable, null); }

        var error = System.Text.Json.JsonElement.Parse(Assert.Single(h.Server.Failures)).GetProperty("errorMessage").GetString();
        Assert.Contains("unable to parse command-line config", error);
        Assert.Empty(h.Store.ListJobs("prfactory", "connector", 10));
    }

    [Fact]
    public async Task Status_is_clean_in_lead_and_member_workspaces()
    {
        using var h = Harness(Item(member: true));

        await h.TickAsync();

        Assert.Empty(h.Server.Failures);
        var workspace = Workspace(h);
        Assert.Empty(AgentGit(workspace.LeadPath, "status", "--porcelain"));
        Assert.Empty(AgentGit(Assert.Single(workspace.Members).Path, "status", "--porcelain"));
    }

    [Fact]
    public async Task Member_change_on_a_long_path_is_integrated_in_the_lead()
    {
        using var h = Harness(Item(member: true));

        await h.TickAsync();
        Assert.Empty(h.Server.Failures);
        var workspace = Workspace(h);
        h.RunQueued(job =>
        {
            if (job.Cwd == workspace.Members[0].Path) { AgentCommit(job.Cwd!, "from the member"); }
        });
        await h.TickAsync();

        Assert.Equal("from the member", File.ReadAllText(LongPath(workspace.LeadPath)));
        Assert.Equal(workspace.LeadPath, Assert.Single(h.RunQueued(_ => { })).Cwd);
        Assert.Empty(h.Server.Failures);
    }

    [Fact]
    public async Task Workspace_with_a_long_path_is_prepared_again_after_a_restart_and_in_a_later_step()
    {
        using var h = Harness(Item());
        await h.TickAsync();
        Assert.Empty(h.Server.Failures);
        var first = Workspace(h);

        // A restarted daemon has a new TeamWorkspace on the same store.
        using (var restarted = new TeamWorkspace(new PRFactoryWorkspaceStore(h.Database)))
        {
            var again = await restarted.PrepareAsync(new WorkspaceRequest(first.Key, h.WorkspaceRoot, first.RepositoryId, first.RepositoryPath,
                first.Remote, first.BaseBranch, first.PublishBranch, first.ReadOnly, []));
            Assert.Equal((first.LeadPath, first.StartingSha), (again.LeadPath, again.StartingSha));
            Assert.True(File.Exists(LongPath(again.LeadPath)));
        }
        var published = "";
        Assert.Single(h.RunQueued(job => published = AgentCommit(job.Cwd!, "from the first step")));
        await h.TickAsync();
        Assert.Single(h.Server.Completions);

        var item = h.Server.Item;
        item.Continuation = new($"prfactory/{item.Id}", published);
        (item.Id, item.LeaseToken) = (Guid.NewGuid(), Guid.NewGuid());
        h.Server.Requeue();
        await h.TickAsync();

        var next = Workspace(h);
        Assert.NotEqual(first.LeadPath, next.LeadPath);
        Assert.Equal("from the first step", File.ReadAllText(LongPath(next.LeadPath)));
        Assert.Equal(next.LeadPath, Assert.Single(h.RunQueued(_ => { })).Cwd);
        Assert.Empty(h.Server.Failures);
    }

    [Fact]
    public async Task Released_workspace_with_a_long_path_is_removed()
    {
        using var h = Harness(Item());
        await h.TickAsync();
        Assert.Empty(h.Server.Failures);
        var workspace = Workspace(h);
        var ct = TestContext.Current.CancellationToken;
        var item = h.Server.Item;
        var handovers = new PRFactoryHandoverStore(h.Database);
        var wip = await new WipPublisher(handovers, async (_, effect, _) => { await effect(); return true; }).PublishAsync(item.Id, workspace,
            WipPublisher.BranchName("Machine One", "PRF-7"), (_, _) => Task.FromResult("server-receipt"), ct: ct);
        var releaseId = $"{item.Id:D}:{item.LeaseToken:D}:{wip.HeadSha}";
        using var http = PRFactoryClient.CreateHttpClient(ChainServer.Url, "token", new StubHandler(request => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("capabilities", StringComparison.Ordinal)
                ? "{\"capabilities\":[\"base-wip-v1\"]}"
                : "{\"released\":true,\"releaseId\":\"" + releaseId + "\",\"verifiedWipSha\":\"" + wip.HeadSha + "\"}")
        }));
        var handover = new PRFactoryHandover(new PRFactoryClient(http), handovers, async (_, effect, _) => { await effect(); return true; });
        await handover.ReleaseAsync(item, workspace, Guid.NewGuid(), "job", "move", () => true, ct);
        Assert.True(File.Exists(LongPath(workspace.LeadPath)));

        await handover.CleanupReleasedAsync(workspace, () => true, TimeSpan.Zero);

        Assert.False(Directory.Exists(workspace.Root));
        Assert.DoesNotContain(Path.GetFileName(workspace.Root), ChainHarness.Git(h.Repo, "worktree", "list"));
        Assert.True(File.Exists(LongPath(h.Repo)));
    }

    [Fact]
    public async Task Local_job_worktree_with_a_long_path_is_complete_and_the_job_starts()
    {
        SkipUnlessWindows();
        using var f = new JobFixture();
        using var source = new TempStateDir();
        ChainHarness.Git(source.Path, "init", "-b", "main");
        AssertLongPathsOff(source.Path);
        var head = CommitLongFile(source.Path);
        var backend = new ScriptedBackend(r => [new BackendEvidence.Session(r.Correlation, "session-1"), new BackendEvidence.Result(r.Correlation, "done")]);
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => backend);
        var job = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, true, f.Admission, catalog.Names)
            .Execute(new SubmitJobRequest("one", "first", null, false) { Cwd = source.Path, Worktree = true }).Job!;

        using (var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { }))
        {
            await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        }

        AssertComplete(job.WorktreePath!, head);
        Assert.Equal(job.WorktreePath, Assert.Single(backend.Started).WorkingDirectory);
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(job.JobId)!.Status);
    }

    static void SkipUnlessWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "needs a real Git for Windows");

    /// <summary>A connected repository with the long file on its base branch, on a machine where git has long paths off.</summary>
    static ChainHarness Harness(PRFactoryWorkItem item)
    {
        SkipUnlessWindows();
        var h = new ChainHarness(item);
        AssertLongPathsOff(h.Repo);
        CommitLongFile(h.Repo);
        ChainHarness.Git(h.Repo, "push", "origin", "main");
        return h;
    }

    static void AssertLongPathsOff(string repo) => Assert.Equal("false", ChainHarness.Git(repo, "config", "--type=bool", "--get", "core.longpaths"));

    static string LongPath(string root) => Path.Combine(root, LongFile.Replace('/', Path.DirectorySeparatorChar));

    static string CommitLongFile(string repo)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LongPath(repo))!);
        File.WriteAllText(LongPath(repo), "long");
        ChainHarness.Git(repo, "-c", "core.longpaths=true", "add", "--", LongFile);
        ChainHarness.Git(repo, "-c", "core.longpaths=true", "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-m", "long file");
        return ChainHarness.Git(repo, "rev-parse", "HEAD");
    }

    static void AssertComplete(string checkout, string commit)
    {
        Assert.True(LongPath(checkout).Length > 260, LongPath(checkout));
        Assert.Equal("long", File.ReadAllText(LongPath(checkout)));
        var files = Directory.EnumerateFiles(checkout, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(checkout, path).Replace('\\', '/')).Where(path => path != ".git");
        Assert.Equal(ChainHarness.Git(checkout, "ls-tree", "-r", "--name-only", commit).Split('\n').Order(StringComparer.Ordinal),
            files.Order(StringComparer.Ordinal));
    }

    /// <summary>Git as an agent runs it: with the environment that ATF gives the agent process.</summary>
    static string AgentGit(string cwd, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) { info.ArgumentList.Add(arg); }
        GitLongPaths.Apply(info.Environment);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.GetAwaiter().GetResult());
        return output.Trim();
    }

    static string AgentCommit(string cwd, string content)
    {
        File.WriteAllText(LongPath(cwd), content);
        AgentGit(cwd, "add", "--", LongFile);
        AgentGit(cwd, "-c", "user.name=Agent", "-c", "user.email=agent@localhost", "commit", "-m", "change the long file");
        return AgentGit(cwd, "rev-parse", "HEAD");
    }

    static WorkspaceSnapshot Workspace(ChainHarness h) => h.Workspaces.Get($"{ChainServer.Url}|{h.Server.Item.Id:D}")!;

    static PRFactoryWorkItem Item(bool member = false) => new()
    {
        Id = Guid.NewGuid(),
        Type = "Implementation",
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Implement",
        TicketArtefactFolder = "ticket",
        TeamPlan = !member ? null : new PRFactoryTeamPlan
        {
            RecipeName = "pair",
            MaxConcurrentChildren = 1,
            Members = [new PRFactoryTeamMember { Name = "lead", IsLead = true }, new PRFactoryTeamMember { Name = "writer", Role = "Write", Order = 1 }]
        }
    };

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
