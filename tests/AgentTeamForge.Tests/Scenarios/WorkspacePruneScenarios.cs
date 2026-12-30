using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.PRFactory;
using AgentTeamForge.Tests.Support;
using static AgentTeamForge.Tests.PRFactory.ChainHarness;

namespace AgentTeamForge.Tests.Scenarios;

[JsonSerializable(typeof(JsonDocument))]
internal sealed partial class RawJson : JsonSerializerContext;

/// <summary>The cleanup of PRFactory workspaces through the real daemon, the IPC operations and the atf command.</summary>
[Trait("Category", "Scenario")]
public sealed class WorkspacePruneScenarios
{
    const string Server = "https://example.test";

    /// <summary>A rig whose state already holds PRFactory workspaces, written before the daemon starts.</summary>
    sealed class Site : IDisposable
    {
        readonly TempStateDir dir = new();
        public readonly SpikeRig Rig = new();
        public string Remote { get; private set; } = "";
        public string Repo { get; private set; } = "";
        public JobDatabase Database { get; private set; } = null!;
        public string Workspaces => Path.Combine(Rig.StateDir, "prfactory-workspaces");

        public static async Task<Site> Create(bool autoPrune = false)
        {
            var site = new Site();
            await site.Rig.InitAsync();
            var profile = Path.Combine(site.Rig.StateDir, "profile.json");
            var json = JsonNode.Parse(File.ReadAllText(profile))!;
            json["auto_prune"] = autoPrune;
            File.WriteAllText(profile, json.ToJsonString());
            (site.Remote, site.Repo) = site.Repository("main");
            var database = StateDirectory.Open(site.Rig.StateDir).Database;
            site.Database = File.Exists(database) ? JobDatabase.Open(database, TimeSpan.FromSeconds(5))
                : JobDatabase.Create(database, TimeSpan.FromSeconds(5));
            return site;
        }

        public (string Remote, string Repo) Repository(string name)
        {
            var remote = dir.File(name + ".git");
            Git(dir.Path, "init", "--bare", "-b", "main", remote);
            var repo = Directory.CreateDirectory(dir.File(name)).FullName;
            Git(repo, "init", "-b", "main");
            Commit(repo, "base.txt", "base");
            Git(repo, "remote", "add", "origin", remote);
            Git(repo, "push", "origin", "main");
            return (remote, repo);
        }

        public async Task<WorkspaceSnapshot> Add(string state = "completed", int age = 2, string? repo = null)
        {
            var id = Guid.NewGuid();
            var store = new PRFactoryWorkspaceStore(Database);
            using var workspaces = new TeamWorkspace(store);
            var repository = repo ?? Repo;
            var snapshot = await workspaces.PrepareAsync(new WorkspaceRequest($"{Server}|{id:D}", Workspaces, Guid.NewGuid().ToString("D"),
                repository, Git(repository, "remote", "get-url", "origin"), "main", "prfactory/" + id, false, []));
            Team(id, state, age);
            return snapshot;
        }

        /// <summary>A finished workspace whose lead has a delivered submodule; returns the submodule directory too.</summary>
        public async Task<(WorkspaceSnapshot Workspace, string Module)> AddWithSubmodule()
        {
            var workspace = await Add();
            var module = WorkspaceCleanupTests.AddSubmodule(workspace.LeadPath, Directory.CreateDirectory(dir.File(Guid.NewGuid().ToString("N"))).FullName);
            Git(workspace.LeadPath, "push", "origin", "HEAD:refs/heads/" + workspace.PublishBranch);
            return (workspace, module);
        }

        public void Team(Guid id, string state, int age)
        {
            new PRFactoryTeamStore(Database).CreateIfAbsent(Server, id, "{\"ticketArtefactFolder\":\"docs/tickets/PRF-1\"}");
            Sql("UPDATE prfactory_teams SET state=$a, updated_at=$b WHERE work_item_id=$c",
                state, DateTimeOffset.UtcNow.AddDays(-age).ToString("O"), id.ToString("D"));
        }

        public void Sql(string sql, params string[] values)
        {
            using var connection = Database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            for (var i = 0; i < values.Length; i++) { command.Parameters.AddWithValue("$" + (char)('a' + i), values[i]); }
            command.ExecuteNonQuery();
        }

        public async Task<(List<WorktreeCleanupResult> Results, string Total, string Output)> Prune(params string[] extra)
        {
            var (exit, stdout, stderr) = await Rig.RunToExitAsync(["worktrees", "prune", "--state-dir", Rig.StateDir, .. extra]);
            Assert.True(exit == 0, stderr + stdout);
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return ([.. lines.Where(l => l.StartsWith('{')).Select(l => JsonSerializer.Deserialize(l, IpcJson.Default.WorktreeCleanupResult)!)],
                lines[^1].Trim(), stdout + stderr);
        }

        public Task<IpcResponse> Send(IpcRequest request) =>
            new IpcClient(StateDirectory.Open(Rig.StateDir), new SpikeLimits()).SendAsync(request, TestContext.Current.CancellationToken);

        public void Dispose()
        {
            Rig.Dispose();
            dir.Dispose();
        }
    }

    // T02
    [Fact]
    public async Task First_daily_prune_after_the_upgrade_removes_an_old_workspace()
    {
        using var site = await Site.Create(autoPrune: true);
        var delivered = await site.Add();
        var local = await site.Add();
        var head = Commit(local.LeadPath, "local.txt", "local");
        site.Sql("DROP TABLE wake_blocked_notices; DELETE FROM schema_migrations WHERE version=43; DROP INDEX jobs_status; DROP INDEX jobs_session; DROP INDEX jobs_fenced; DELETE FROM schema_migrations WHERE version=42; DROP TABLE prfactory_workspace_removals; DELETE FROM schema_migrations WHERE version=41;");

        await site.Rig.StartDaemonAsync();
        await Bounded.Until(() => site.Rig.DaemonLog.Any(l => l.Contains("prfactory workspaces: removed 1, kept 1", StringComparison.Ordinal)), "the first prune");

        Assert.False(Directory.Exists(delivered.Root));
        Assert.Equal(head, Git(local.LeadPath, "rev-parse", "HEAD"));
    }

    static void AddBuildOutput(string repo, string lead)
    {
        File.AppendAllText(Path.Combine(repo, ".git", "info", "exclude"), "[Dd]ebug/\n**/[Bb]in/*\n[Oo]bj/\nscratch/\n");
        foreach (var file in new[] { "src/App/bin/Debug/app.dll", "src/App/obj/app.cache" })
        {
            var path = Path.Combine(lead, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    // An earlier version stores nothing when it keeps a workspace as ignored_files: this is the state after an upgrade.
    [Fact]
    public async Task First_daily_prune_after_the_upgrade_removes_a_workspace_with_only_build_output()
    {
        using var site = await Site.Create(autoPrune: true);
        var workspace = await site.Add();
        AddBuildOutput(site.Repo, workspace.LeadPath);

        await site.Rig.StartDaemonAsync();
        await Bounded.Until(() => site.Rig.DaemonLog.Any(l => l.Contains("prfactory workspaces: removed 1, kept 0", StringComparison.Ordinal)), "the first prune");

        Assert.False(Directory.Exists(workspace.Root));
    }

    [Fact]
    public async Task Prune_names_the_unknown_directory_and_not_the_build_output()
    {
        using var site = await Site.Create();
        var workspace = await site.Add();
        AddBuildOutput(site.Repo, workspace.LeadPath);
        Directory.CreateDirectory(Path.Combine(workspace.LeadPath, "scratch"));
        File.WriteAllText(Path.Combine(workspace.LeadPath, "scratch", "notes.txt"), "keep");
        await site.Rig.StartDaemonAsync();

        var (results, _, _) = await site.Prune();

        var result = Assert.Single(results, r => r.Path == workspace.Root);
        Assert.Equal(("kept", PhaseWorkspaceReasons.IgnoredFiles), (result.Outcome, result.Reason));
        Assert.Equal(["scratch/"], result.Details!);
        Assert.True(Directory.Exists(workspace.LeadPath));
    }

    // T13
    [Fact]
    public async Task Dry_run_shows_each_workspace_and_changes_nothing()
    {
        using var site = await Site.Create();
        var go = await site.Add();
        var unfinished = await site.Add("claimed");
        var recent = await site.Add(age: 0);
        var stray = Directory.CreateDirectory(Path.Combine(site.Workspaces, "stray")).FullName;
        var (_, other) = site.Repository("other");
        var unreadable = await site.Add(repo: other);
        Commit(unreadable.LeadPath, "local.txt", "local");
        const string url = "https://user:MARKER-secret@127.0.0.1:1/repo.git";
        Git(other, "remote", "set-url", "origin", url);
        site.Sql("UPDATE prfactory_workspaces SET snapshot=replace(snapshot, $a, $b) WHERE workspace_key=$c",
            JsonEncodedText.Encode(unreadable.Remote!).ToString(), url, unreadable.Key);
        await site.Rig.StartDaemonAsync();
        string Snapshot() => string.Join('\n', Directory.EnumerateFiles(site.Workspaces, "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(site.Repo, ".git", "worktrees"), "index", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal)
            .Select(f => $"{f} {File.GetLastWriteTimeUtc(f).Ticks} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))}"));
        var before = Snapshot();

        var (results, total, output) = await site.Prune("--dry-run");

        Assert.Equal(5, results.Select(r => r.Path).Distinct().Count());
        Assert.Equal(5, results.Count);
        Assert.Equal("would_remove", results.Single(r => r.Path == go.Root).Outcome);
        Assert.Equal(PhaseWorkspaceReasons.PhaseNotFinished, results.Single(r => r.Path == unfinished.Root).Reason);
        Assert.Equal(PhaseWorkspaceReasons.FinishedLessThanOneDay, results.Single(r => r.Path == recent.Root).Reason);
        Assert.Equal(PhaseWorkspaceReasons.PhaseUnknown, results.Single(r => r.Path == stray).Reason);
        Assert.Equal(PhaseWorkspaceReasons.RemoteUnreadable, results.Single(r => r.Path == unreadable.Root).Reason);
        Assert.Equal("worktrees: would remove 1, kept 4", total);
        Assert.DoesNotContain("MARKER", output);
        Assert.DoesNotContain(site.Rig.DaemonLog, l => l.Contains("MARKER", StringComparison.Ordinal));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task Dry_run_with_submodules_changes_nothing_and_agrees_with_the_real_run()
    {
        using var site = await Site.Create();
        var (clean, _) = await site.AddWithSubmodule();
        var (dirty, module) = await site.AddWithSubmodule();
        File.WriteAllText(Path.Combine(module, "new.txt"), "x");
        await site.Rig.StartDaemonAsync();
        string Snapshot() => string.Join('\n', Directory.EnumerateFiles(site.Workspaces, "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(site.Repo, ".git", "worktrees"), "*", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal).Select(f => $"{f} {File.GetLastWriteTimeUtc(f).Ticks}"));
        var before = Snapshot();

        var (dry, _, _) = await site.Prune("--dry-run");
        Assert.Equal(before, Snapshot());
        var (real, total, _) = await site.Prune();

        Assert.Equal("would_remove", dry.Single(r => r.Path == clean.Root).Outcome);
        Assert.Equal("removed", real.Single(r => r.Path == clean.Root).Outcome);
        foreach (var results in new[] { dry, real })
        {
            var kept = results.Single(r => r.Path == dirty.Root);
            Assert.Equal(("kept", PhaseWorkspaceReasons.Dirty), (kept.Outcome, kept.Reason));
            Assert.Equal(["libs/module: new.txt"], kept.Details!);
        }
        Assert.Equal("worktrees: removed 1, kept 1", total);
    }

    [Fact]
    public async Task Dry_run_after_the_daily_prune_names_the_submodule()
    {
        using var site = await Site.Create(autoPrune: true);
        var (workspace, module) = await site.AddWithSubmodule();
        File.WriteAllText(Path.Combine(module, "new.txt"), "x");
        await site.Rig.StartDaemonAsync();
        await Bounded.Until(() => site.Rig.DaemonLog.Any(l => l.Contains("prfactory workspaces: removed 0, kept 1", StringComparison.Ordinal)), "the daily prune");

        var (results, _, _) = await site.Prune("--dry-run");

        var result = Assert.Single(results, r => r.Path == workspace.Root);
        Assert.Equal(PhaseWorkspaceReasons.Dirty, result.Reason);
        Assert.Equal(["libs/module: new.txt"], result.Details!);
    }

    // T14
    [Fact]
    public async Task Prune_removes_the_applicable_workspaces_and_counts_all()
    {
        using var site = await Site.Create();
        var first = await site.Add();
        var second = await site.Add();
        await site.Add("claimed");
        var locked = await site.Add();
        Git(site.Repo, "worktree", "lock", locked.LeadPath);
        var head = Git(site.Repo, "rev-parse", "HEAD");
        var jobs = Path.Combine(site.Rig.StateDir, "worktrees");
        Assert.True(JobWorktree.Prepare(site.Repo, Path.Combine(jobs, "job_clean"), "atf/job-job_clean", head, TestContext.Current.CancellationToken));
        Assert.True(JobWorktree.Prepare(site.Repo, Path.Combine(jobs, "job_dirty"), "atf/job-job_dirty", head, TestContext.Current.CancellationToken));
        File.WriteAllText(Path.Combine(jobs, "job_dirty", "new.txt"), "x");
        await site.Rig.StartDaemonAsync();

        var (results, total, _) = await site.Prune();

        Assert.Equal(6, results.Count);
        Assert.Equal("worktrees: removed 3, kept 3", total);
        Assert.All(results, r => Assert.Equal(r.Outcome == "kept", r.Reason is not null));
        Assert.All(results, r => Assert.Equal(r.Outcome == "kept", Directory.Exists(r.Path)));
        Assert.False(Directory.Exists(first.Root));
        Assert.False(Directory.Exists(second.Root));
        Assert.Equal(PhaseWorkspaceReasons.WorktreeLocked, results.Single(r => r.Path == locked.Root).Reason);
    }

    // T19
    [Fact]
    public async Task Prune_shows_503_workspaces_while_the_daemon_accepts_work()
    {
        using var site = await Site.Create();
        // Few removals: each one starts many git processes. The kept workspaces are cheap and give the pages.
        for (var i = 0; i < 3; i++) { await site.Add(); }
        var store = new PRFactoryWorkspaceStore(site.Database);
        for (var i = 0; i < 500; i++)
        {
            var id = Guid.NewGuid();
            var root = Directory.CreateDirectory(Path.Combine(site.Workspaces, id.ToString("N"))).FullName;
            store.Save(new WorkspaceSnapshot($"{Server}|{id:D}", null, null, null, null, null, null, null, null, root,
                Path.Combine(root, "lead"), Path.Combine(root, "documents"), false, []));
            site.Team(id, "failed", 2);
        }
        await site.Rig.StartDaemonAsync();

        // A removal needs the repository lock, so the pass cannot end while the test holds it.
        using var held = WorktreeLock.Acquire(Path.Combine(site.Repo, ".git"), TestContext.Current.CancellationToken);
        var command = site.Prune();
        await Bounded.Until<IpcResponse>(async () =>
        {
            var status = await site.Send(new IpcRequest { Op = "job_prune_workspaces_status", Offset = 0 });
            return status.Outcome == "running" ? status : null;
        }, "the command pass to run");
        var job = (await site.Rig.SubmitAsync("during-prune", "hello")).Job!;
        await site.Rig.WaitForStatusAsync(job.JobId, "completed");
        Assert.Equal("running", (await site.Send(new IpcRequest { Op = "job_prune_workspaces_status", Offset = 0 })).Outcome);
        held.Dispose();
        var (results, total, output) = await command;

        Assert.Equal(503, results.Count);
        Assert.Equal(503, results.Select(r => r.Path).Distinct().Count());
        Assert.Equal("worktrees: removed 3, kept 500", total);
        Assert.DoesNotContain("outcome_unknown", output);
    }

    // T28
    [Fact]
    public async Task Dry_run_that_starts_the_daemon_removes_nothing()
    {
        using var site = await Site.Create(autoPrune: true);
        var old = await site.Add();
        var job = Path.Combine(site.Rig.StateDir, "worktrees", "job_clean");
        Assert.True(JobWorktree.Prepare(site.Repo, job, "atf/job-job_clean", Git(site.Repo, "rev-parse", "HEAD"), TestContext.Current.CancellationToken));
        var marker = Path.Combine(site.Rig.StateDir, "skip-first-prune");

        var (results, _, _) = await site.Prune("--dry-run");

        Assert.All(results, r => Assert.Equal("would_remove", r.Outcome));
        Assert.Equal(2, results.Count);
        Assert.False(File.Exists(marker));
        var (stopped, _, errors) = await site.Rig.RunToExitAsync(["stop", "--state-dir", site.Rig.StateDir]);
        Assert.True(stopped == 0, errors);
        Assert.True(Directory.Exists(old.Root) && Directory.Exists(job));

        File.WriteAllText(marker, "");
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddMinutes(-6));
        await site.Rig.StartDaemonAsync();

        await Bounded.Until(() => !Directory.Exists(old.Root) && !Directory.Exists(job), "the first pass of a usual start");
        Assert.False(File.Exists(marker));
    }

    // T35
    [Fact]
    public async Task Workspace_prune_operations_keep_their_wire_names_and_refuse_a_lead_session()
    {
        using var site = await Site.Create();
        for (var i = 0; i < 21; i++) { await site.Add("claimed"); }
        await site.Rig.StartDaemonAsync();
        IpcRequest start = new() { Op = "job_prune_workspaces", DryRun = true };
        IpcRequest Read(long offset) => new() { Op = "job_prune_workspaces_status", Offset = offset };

        Assert.Equal(JobErrors.NotFound, (await site.Send(Read(0))).Error);
        if (!OperatingSystem.IsWindows())
        {
            foreach (var _ in new[] { start, Read(0) })
            {
                Assert.Equal(IpcProtocol.Unauthenticated, (await Raw(site, "wrong", null)).GetProperty("error").GetString());
            }
        }
        var workspace = Path.GetFullPath(site.Repo);
        var lead = (await site.Send(new IpcRequest { Op = IpcProtocol.SessionStart, Workspace = workspace, BindingKey = "lead-bridge" })).Session!.SessionId;
        foreach (var request in new[] { start, Read(0) })
        {
            Assert.Equal(JobErrors.BackendUnavailable, (await site.Send(request with { LeadSessionId = lead, Workspace = workspace })).Error);
        }
        Assert.Equal(JobErrors.NotFound, (await site.Send(Read(0))).Error); // No pass started above.

        Assert.Equal("started", (await site.Send(start)).Outcome);
        await Bounded.Until<IpcResponse>(async () => await site.Send(Read(0)) is { Outcome: "done" } done ? done : null, "the pass to end");
        var paths = new List<string>();
        foreach (var (offset, count) in new[] { (0, 20), (20, 1) })
        {
            var page = OperatingSystem.IsWindows() ? JsonSerializer.SerializeToElement(await site.Send(Read(offset)), IpcJson.Default.IpcResponse)
                : await Raw(site, site.Rig.Credential, Read(offset));
            var items = page.GetProperty("worktrees").EnumerateArray().ToArray();
            Assert.Equal(count, items.Length);
            Assert.Equal(("kept", "phase_not_finished"), (items[0].GetProperty("outcome").GetString(), items[0].GetProperty("reason").GetString()));
            Assert.Equal("claimed", items[0].GetProperty("details")[0].GetString());
            Assert.Equal(21, page.GetProperty("counts").GetProperty("examined").GetInt32());
            Assert.Equal(21, page.GetProperty("counts").GetProperty("total").GetInt32());
            paths.AddRange(items.Select(i => i.GetProperty("path").GetString()!));
        }
        Assert.Equal(21, paths.Distinct().Count());
        Assert.Equal(JobErrors.InvalidRequest, (await site.Send(Read(-1))).Error);
    }

    /// <summary>One request on the real socket; a null request reads the answer of the hello.</summary>
    static async Task<JsonElement> Raw(Site site, string credential, IpcRequest? request)
    {
        var token = TestContext.Current.CancellationToken;
        var element = RawJson.Default.JsonDocument;
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(site.Rig.SocketPath), token);
        await using var stream = new NetworkStream(socket);
        await Frames.WriteAsync(stream, new IpcRequest { ProtocolVersion = 1, Op = "hello", Credential = credential }, IpcJson.Default.IpcRequest, token);
        var answer = await Frames.ReadAsync(stream, element, 4 * 1024 * 1024, Bounded.ScenarioDeadline, token);
        if (request is null) { return answer!.RootElement; }
        await Frames.WriteAsync(stream, request with { ProtocolVersion = 1 }, IpcJson.Default.IpcRequest, token);
        return (await Frames.ReadAsync(stream, element, 4 * 1024 * 1024, Bounded.ScenarioDeadline, token))!.RootElement;
    }
}
