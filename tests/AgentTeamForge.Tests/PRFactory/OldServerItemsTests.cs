using System.Text;
using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>Work items of a server that is not connected use no slot, and can be listed and released.</summary>
public sealed partial class OldServerItemsTests
{
    const string Connected = "https://127.0.0.1:1"; // Closed port: no test calls a real server.
    const string OldB = "https://old-b.test";
    const string OldC = "https://old-c.test";
    static readonly BoundPrincipal Connector = new("prfactory", "connector", "connector-lead");

    [Fact]
    public async Task Ten_items_of_the_connected_server_stop_team_claims()
    {
        var first = NewItem();
        var second = NewItem();
        second.RepositoryId = first.RepositoryId;
        using var h = new ChainHarness(first) { Accounts = null };
        h.Accounts = new AccountAdmission(new AccountWindowStore(h.Database));
        var active = Enumerable.Range(0, 9).Select(_ => AddItem(h.Database, ChainServer.Url, "accepted", "running")).ToArray();
        for (var i = 0; i < 3; i++) { AddItem(h.Database, OldB, "accepted", "running"); }
        h.Server.Intercept = request => Offers(request, active, first, second);

        await h.TickAsync();
        Assert.Single(h.Server.ClaimBodies);
        Assert.Equal(10, h.Teams.AdmissionCount(ChainServer.Url));
        Assert.Contains(h.Logs, l => l.Contains("accepted-team admission is full", StringComparison.Ordinal));
        h.Logs.Clear();
        await h.TickAsync();

        Assert.Single(h.Server.ClaimBodies);
        Assert.NotNull(h.Teams.Get(ChainServer.Url, first.Id));
        Assert.Null(h.Teams.Get(ChainServer.Url, second.Id));
        Assert.Equal(10, h.Teams.AdmissionCount(ChainServer.Url));
        Assert.Contains(h.Logs, l => l.Contains("10 accepted-team slots occupied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Seven_active_and_three_old_items_leave_room_for_an_eighth_job_that_starts()
    {
        var eighth = NewItem();
        using var h = new ChainHarness(eighth);
        h.Accounts = new AccountAdmission(new AccountWindowStore(h.Database));
        var active = Enumerable.Range(0, 7).Select(_ => AddItem(h.Database, ChainServer.Url, "accepted", "running")).ToArray();
        AddItem(h.Database, OldB, "reconciliation_needed", "completed", stop: "stopped");
        AddItem(h.Database, OldB, "accepted", "running");
        AddItem(h.Database, OldB, "accepted", "running");
        var oldRows = Rows(h.Database, OldB);
        h.Server.Intercept = request => AboutAny(request, active) ? new(System.Net.HttpStatusCode.ServiceUnavailable) : null;

        await h.TickAsync();
        Assert.Single(h.Server.ClaimBodies);
        Assert.DoesNotContain(h.Logs, l => l.Contains("accepted-team admission is full", StringComparison.Ordinal));
        var lead = h.Teams.MemberJob(ChainServer.Url, eighth.Id, "lead", 0);
        Assert.NotNull(lead);

        var started = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var backend = new ScriptedBackend(_ => []) { Hangs = true, OnStart = request => started.Enqueue(request.JobId) };
        using var dispatcher = new DispatchJob(h.Store, new BackendCatalog().Register("codex", () => backend), new SpikeLimits(),
            DurabilityCheckpoints.None, new AdmissionGate(), _ => { });
        dispatcher.LaunchGate = id => h.Authorities.OwnerOf(id) is { } owner
            && owner.Server == h.Authority.Server && h.Authority.MayLaunch(owner.WorkItemId);
        using var stop = new CancellationTokenSource();
        var dispatching = dispatcher.RunAsync(stop.Token);
        try
        {
            await Bounded.Until(() => !started.IsEmpty, "the eighth job to start");
            Assert.Equal(lead, Assert.Single(started));
            Assert.Equal(JobStatus.Running, h.Store.GetJob(lead)!.Status);
        }
        finally
        {
            stop.Cancel();
            try { await dispatching; } catch (OperationCanceledException) { }
        }
        Assert.Equal(oldRows, Rows(h.Database, OldB));
    }

    [Fact]
    public async Task Release_of_an_old_item_names_the_item_and_its_server()
    {
        await using var rig = await CommandRig.CreateAsync(connected: true);
        var a = rig.Releasable(Connected);
        var b = rig.Releasable(OldB);
        var c = rig.Releasable(OldC);
        var job = new PRFactoryTeamStore(rig.Database).MemberJob(OldB, b, "lead", 0)!;
        var others = Rows(rig.Database, Connected) + Rows(rig.Database, OldC);

        var (exit, stdout, _) = await rig.RunAsync("release", b.ToString("D"));

        Assert.Equal(0, exit);
        Assert.Contains(b.ToString("D"), stdout, StringComparison.Ordinal);
        Assert.Contains(OldB, stdout, StringComparison.Ordinal);
        Assert.Contains("not connected to that server", stdout, StringComparison.Ordinal);
        var teams = new PRFactoryTeamStore(rig.Database);
        Assert.Null(teams.Get(OldB, b));
        Assert.NotNull(new JobStore(rig.Database, DurabilityCheckpoints.None).GetJob(job));
        Assert.Equal(others, Rows(rig.Database, Connected) + Rows(rig.Database, OldC));
        Assert.NotNull(teams.Get(Connected, a));
        Assert.NotNull(teams.Get(OldC, c));
    }

    [Fact]
    public async Task Release_works_without_a_connected_server()
    {
        await using var rig = await CommandRig.CreateAsync(connected: false);
        var id = rig.Releasable(OldB);

        var (exit, stdout, stderr) = await rig.RunAsync("release", id.ToString("D"));

        Assert.Equal(0, exit);
        Assert.Contains(id.ToString("D"), stdout, StringComparison.Ordinal);
        Assert.Contains(OldB, stdout, StringComparison.Ordinal);
        Assert.Null(new PRFactoryTeamStore(rig.Database).Get(OldB, id));
        Assert.DoesNotContain("PRFactory is not connected", stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Release_refusal_names_a_job_that_may_still_be_live()
    {
        await using var rig = await CommandRig.CreateAsync(connected: true);
        var id = AddItem(rig.Database, OldB, "reconciliation_needed", "needs_reconciliation", stop: "stopping");

        var errors = await rig.RefusedAsync(id, OldB);

        Assert.Equal(2, errors.Length);
        Assert.Contains("not confirmed as stopped", errors[0], StringComparison.Ordinal);
        Assert.Contains("may still have a live process", errors[1], StringComparison.Ordinal);
        Assert.All(errors, e => { Assert.Contains(id.ToString("D"), e, StringComparison.Ordinal); Assert.Contains(OldB, e, StringComparison.Ordinal); });
    }

    [Theory]
    [InlineData("stopping", "not confirmed as stopped")]
    [InlineData("external", "open external member")]
    [InlineData("none", "not confirmed as stopped")]
    public async Task Release_refusal_for_an_unfinished_stop_says_when_atf_finishes_it(string state, string reason)
    {
        await using var rig = await CommandRig.CreateAsync(connected: true);
        var id = AddItem(rig.Database, OldB, "reconciliation_needed", "completed", stop: state == "external" ? "stopped" : state);
        if (state == "external")
        {
            new PRFactoryTeamStore(rig.Database).RecordExternal(OldB, id, "reviewer", "reviewer", "team-1", "ticket", DateTimeOffset.UtcNow.AddHours(1));
        }

        var error = Assert.Single(await rig.RefusedAsync(id, OldB));

        Assert.Contains(id.ToString("D"), error, StringComparison.Ordinal);
        Assert.Contains(OldB, error, StringComparison.Ordinal);
        Assert.Contains(reason, error, StringComparison.Ordinal);
        Assert.Contains("only while it is connected to that server", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("claimed")]
    [InlineData("completed")]
    public async Task Release_refuses_an_old_item_that_is_not_fenced(string state)
    {
        await using var rig = await CommandRig.CreateAsync(connected: true);
        var id = AddItem(rig.Database, OldB, "accepted", "completed");
        if (state == "completed") { new PRFactoryTeamStore(rig.Database).Finish(OldB, id, "completed"); }

        var error = Assert.Single(await rig.RefusedAsync(id, OldB));

        Assert.Contains(id.ToString("D"), error, StringComparison.Ordinal);
        Assert.Contains(OldB, error, StringComparison.Ordinal);
        Assert.Contains("only a fenced team can be released", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Release_of_an_unknown_id_fails(bool connected)
    {
        await using var rig = await CommandRig.CreateAsync(connected);
        rig.Releasable(OldB);
        var before = Rows(rig.Database, OldB);
        var id = Guid.NewGuid();

        var (exit, _, stderr) = await rig.RunAsync("release", id.ToString("D"));

        Assert.Equal(1, exit);
        Assert.Contains("ATF has no work item", stderr, StringComparison.Ordinal);
        Assert.Contains(id.ToString("D"), stderr, StringComparison.Ordinal);
        Assert.Equal(before, Rows(rig.Database, OldB));
    }

    [Fact]
    public async Task Connected_fenced_item_is_listed_once_and_released_as_before()
    {
        await using var rig = await CommandRig.CreateAsync(connected: true);
        var id = rig.Releasable(Connected, "stored_reason");
        var daemon = await rig.Spike.StartDaemonAsync();

        var (exit, stdout, _) = await rig.RunAsync("status");

        Assert.Equal(1, exit); // The server is a closed port, or there is no connection.
        var line = Assert.Single(Lines(stdout), l => l.Contains(id.ToString("D"), StringComparison.Ordinal));
        Assert.Contains("reconciliation needed (stored_reason); local results retained, remote publication fenced.", line, StringComparison.Ordinal);
        Assert.Contains($"atf prfactory release {id:D}", line, StringComparison.Ordinal);
        Assert.DoesNotContain("not connected", line, StringComparison.Ordinal);

        await rig.StopDaemonAsync(daemon);
        var released = await rig.RunAsync("release", id.ToString("D"));
        Assert.Equal(0, released.Exit);
        Assert.Contains(Connected, released.Stdout, StringComparison.Ordinal);
        Assert.Contains($"/api/work-items/{id:D}/atf-acceptance/release", released.Stdout, StringComparison.Ordinal);
        Assert.Null(new PRFactoryTeamStore(rig.Database).Get(Connected, id));
    }

    [Fact]
    public async Task Status_lists_fenced_items_of_another_server()
    {
        await using var rig = await CommandRig.CreateAsync(connected: true);
        var b = rig.Releasable(OldB, "secret-marker");
        var c = rig.Releasable(OldC);
        var unfenced = AddItem(rig.Database, OldB, "accepted", "completed");
        await rig.Spike.StartDaemonAsync();

        var (exit, stdout, stderr) = await rig.RunAsync("status");

        Assert.Equal(1, exit); // The server is a closed port, or there is no connection.
        Assert.Contains($"PRFactory enabled: {Connected}", stdout, StringComparison.Ordinal);
        Assert.Contains("Repo-less intake: enabled", stdout, StringComparison.Ordinal);
        AssertListed(stdout, b, OldB);
        AssertListed(stdout, c, OldC);
        Assert.DoesNotContain(unfenced.ToString("D"), stdout + stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-marker", stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_without_a_connection_says_disabled_and_lists_fenced_items()
    {
        await using var rig = await CommandRig.CreateAsync(connected: false);
        var b = rig.Releasable(OldB);
        var c = rig.Releasable(OldC);
        await rig.Spike.StartDaemonAsync();

        var (exit, stdout, _) = await rig.RunAsync("status");

        Assert.Equal(1, exit); // The server is a closed port, or there is no connection.
        Assert.Contains("PRFactory disabled.", stdout, StringComparison.Ordinal);
        AssertListed(stdout, b, OldB);
        AssertListed(stdout, c, OldC);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Status_without_a_database_prints_the_details_and_one_reason(bool connected)
    {
        await using var rig = await CommandRig.CreateAsync(connected, database: false);

        var (exit, stdout, stderr) = await rig.RunAsync("status");

        Assert.Equal(1, exit);
        Assert.StartsWith("error: ", Assert.Single(Lines(stderr)), StringComparison.Ordinal);
        string[] expected = connected ? [$"PRFactory enabled: {Connected}", "Repo-less intake: enabled (declared tenant-wide token)"]
            : ["PRFactory disabled."];
        Assert.Equal(expected, Lines(stdout));
        Assert.False(File.Exists(Path.Combine(rig.Spike.StateDir, "jobs.db")));
    }

    [Fact]
    public async Task Released_old_item_is_gone_from_status()
    {
        await using var rig = await CommandRig.CreateAsync(connected: true);
        var id = rig.Releasable(OldB);
        var oldLine = $"Work item {id:D}: reconciliation needed (old_reason); local results retained, remote publication fenced. Release with: atf prfactory release {id:D}";
        const string join = "Work item 1, external member reviewer: join-prompt";
        var snapshot = Path.Combine(rig.Spike.StateDir, "prfactory-joins.json");
        PRFactoryConnection.WritePrivate(snapshot, JsonSerializer.SerializeToUtf8Bytes([oldLine, join], PRFactorySettingsJson.Default.StringArray));
        await rig.Spike.StartDaemonAsync();
        Assert.Contains("old_reason", File.ReadAllText(snapshot), StringComparison.Ordinal);

        var first = await rig.RunAsync("status");
        AssertListed(first.Stdout, id, OldB);
        Assert.Contains(join, first.Stdout, StringComparison.Ordinal);
        Assert.Equal(0, (await rig.RunAsync("release", id.ToString("D"))).Exit);
        Assert.Contains("old_reason", File.ReadAllText(snapshot), StringComparison.Ordinal);
        var second = await rig.RunAsync("status");

        Assert.DoesNotContain(id.ToString("D"), second.Stdout, StringComparison.Ordinal);
        Assert.Contains(join, second.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("query", 1)]
    [InlineData("damaged", 1)]
    [InlineData("shared", 78)]
    public async Task Status_reports_fenced_items_that_cannot_be_listed(string fault, int expected)
    {
        Assert.SkipWhen(fault == "shared" && OperatingSystem.IsWindows(), "Unix file modes");
        await using var rig = await CommandRig.CreateAsync(connected: fault == "damaged", database: fault != "damaged");
        var database = Path.Combine(rig.Spike.StateDir, "jobs.db");
        if (fault == "query")
        {
            await rig.Spike.StartDaemonAsync();
            Sql(rig.Database, "ALTER TABLE prfactory_teams RENAME TO prfactory_teams_gone");
        }
        else if (fault == "damaged")
        {
            PRFactoryConnection.WritePrivate(database, "this is not a database"u8.ToArray());
        }
        else if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(database, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        var (exit, stdout, stderr) = await rig.RunAsync("status");

        Assert.Equal(expected, exit);
        // Without a connection the list error is a detail; a refused state directory still writes it to stderr.
        Assert.Contains("error: the fenced work items could not be listed", fault == "shared" ? stderr : stdout, StringComparison.Ordinal);
        if (fault == "query") { Assert.Contains("PRFactory disabled.", stdout, StringComparison.Ordinal); }
        if (fault == "damaged")
        {
            Assert.Contains($"PRFactory enabled: {Connected}", stdout, StringComparison.Ordinal);
            Assert.Contains("run atf start", stdout, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("two")]
    [InlineData("none")]
    [InlineData("unwired")]
    public void Fence_operation_answers_with_a_fences_array(string source)
    {
        using var f = new JobFixture();
        string[] lines = source == "two" ? ["first", "second"] : [];
        var accept = f.Accept();
        var endpoint = new JobsEndpoint(accept, f.Get(), new FollowUpJob(f.Store, JobFixture.Operator, accept), f.List(),
            new StopJob(f.Store, JobFixture.Operator, _ => { }), new DurabilityCheckpoints(null), () => { },
            prfactoryFences: source == "unwired" ? null : () => lines);

        var response = endpoint.Handle(new IpcRequest { Op = "prfactory_fences" });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(response, IpcJson.Default.IpcResponse));

        if (source == "unwired")
        {
            Assert.Equal("invalid_request", json.RootElement.GetProperty("error").GetString());
            Assert.False(json.RootElement.TryGetProperty("fences", out _));
            return;
        }
        Assert.Equal(lines, json.RootElement.GetProperty("fences").EnumerateArray().Select(e => e.GetString()!));
    }

    static void AssertListed(string stdout, Guid id, string server)
    {
        var line = Assert.Single(Lines(stdout), l => l.Contains(id.ToString("D"), StringComparison.Ordinal));
        Assert.Contains(server, line, StringComparison.Ordinal);
        Assert.Contains($"atf prfactory release {id:D}", line, StringComparison.Ordinal);
    }

    static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static PRFactoryWorkItem NewItem() => new()
    {
        Id = Guid.NewGuid(),
        Type = "Planning",
        RepositoryId = Guid.NewGuid(),
        ReadOnly = true,
        LeaseToken = Guid.NewGuid(),
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Plan",
        TicketArtefactFolder = "docs",
    };

    static bool AboutAny(HttpRequestMessage request, Guid[] ids) =>
        ids.Any(id => request.RequestUri!.AbsolutePath.Contains(id.ToString("D"), StringComparison.Ordinal));

    static HttpResponseMessage? Offers(HttpRequestMessage request, Guid[] active, params PRFactoryWorkItem[] offered)
    {
        if (AboutAny(request, active)) { return new(System.Net.HttpStatusCode.ServiceUnavailable); }
        if (!request.RequestUri!.AbsolutePath.EndsWith("/poll", StringComparison.Ordinal)) { return null; }
        var items = string.Join(",", offered.Select(i => JsonSerializer.Serialize(i, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)));
        return new(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"workItems\":[" + items + "]}", Encoding.UTF8, "application/json") };
    }

    /// <summary>
    /// One claimed team with a lead job in <paramref name="jobStatus"/>. A fenced team gets an authority row unless
    /// <paramref name="stop"/> is "none"; "stopping" leaves its stop unconfirmed.
    /// </summary>
    internal static Guid AddItem(JobDatabase database, string server, string acceptance, string jobStatus,
        string stop = "stopped", string? reason = null)
    {
        var teams = new PRFactoryTeamStore(database);
        var item = NewItem();
        Assert.True(teams.CreateIfAbsent(server, item.Id,
            JsonSerializer.Serialize(item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem), Guid.NewGuid()));
        teams.SetAcceptance(server, item.Id, acceptance);
        var accept = new AcceptJob(new JobStore(database, DurabilityCheckpoints.None), Connector, new SpikeLimits(), true, new AdmissionGate(), ["codex"]);
        var job = accept.Execute(new SubmitJobRequest("item:" + item.Id, "work", null, false) { Backend = "codex" });
        Assert.Null(job.Error);
        teams.RecordMember(server, item.Id, "lead", 0, job.Job!.JobId);
        Sql(database, $"UPDATE jobs SET status='{jobStatus}' WHERE job_id='{job.Job.JobId}'");
        if (acceptance == "reconciliation_needed" && stop != "none")
        {
            var authority = new PRFactoryAuthorityStore(database);
            authority.Set(server, item.Id, "reconciliation-needed", reason);
            if (stop == "stopped") { authority.Stopped(server, item.Id); }
        }
        return item.Id;
    }

    static void Sql(JobDatabase database, string sql)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Every ownership row of one server, for an unchanged-after-refusal comparison.</summary>
    static string Rows(JobDatabase database, string server)
    {
        var text = new StringBuilder();
        using var connection = database.OpenConnection();
        foreach (var table in new[] { "prfactory_teams", "prfactory_authority", "prfactory_members", "prfactory_external" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} WHERE server=$server ORDER BY work_item_id";
            command.Parameters.AddWithValue("$server", server);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                text.Append(table).Append(':').AppendJoin('|', values).Append('\n');
            }
        }
        return text.ToString();
    }

    /// <summary>A real state directory and the real binary; <see cref="Connected"/> is the connected server.</summary>
    sealed class CommandRig : IAsyncDisposable
    {
        JobDatabase? database;
        public SpikeRig Spike { get; } = new();
        public JobDatabase Database => database!;

        public static async Task<CommandRig> CreateAsync(bool connected, bool database = true)
        {
            var rig = new CommandRig();
            await rig.Spike.InitAsync();
            var state = StateDirectory.Open(rig.Spike.StateDir);
            if (connected)
            {
                Assert.Equal(0, PRFactoryConnection.Run(state, "connect",
                    new Dictionary<string, string> { ["url"] = Connected, ["token-scope"] = "tenant-wide" }, [], new StringReader("fake-token")));
            }
            // `atf init` creates the database.
            if (database) { rig.database = JobDatabase.Open(state.Database, TimeSpan.FromSeconds(5)); }
            else { foreach (var file in Directory.GetFiles(state.Path, "jobs.db*")) { File.Delete(file); } }
            return rig;
        }

        public Guid Releasable(string server, string? reason = null) =>
            AddItem(Database, server, "reconciliation_needed", "completed", reason: reason);

        public Task<(int Exit, string Stdout, string Stderr)> RunAsync(params string[] args) =>
            Spike.RunToExitAsync(["prfactory", .. args, "--state-dir", Spike.StateDir]);

        /// <summary>A refused release: exit 1, nothing on stdout, rows unchanged; returns the error lines.</summary>
        public async Task<string[]> RefusedAsync(Guid id, string server)
        {
            var before = Rows(Database, server);
            var (exit, stdout, stderr) = await RunAsync("release", id.ToString("D"));
            Assert.Equal(1, exit);
            Assert.Empty(stdout);
            Assert.Equal(before, Rows(Database, server));
            var errors = Lines(stderr);
            Assert.All(errors, e => Assert.StartsWith("error:", e, StringComparison.Ordinal));
            return errors;
        }

        public async Task StopDaemonAsync(System.Diagnostics.Process daemon)
        {
            var (exit, _, _) = await Spike.RunToExitAsync(["stop", "--state-dir", Spike.StateDir]);
            Assert.Equal(0, exit);
            await daemon.WaitForExitAsync();
        }

        public ValueTask DisposeAsync()
        {
            Spike.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
