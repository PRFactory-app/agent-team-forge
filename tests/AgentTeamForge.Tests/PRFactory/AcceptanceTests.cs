using System.Net;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class AcceptanceTests
{
    static readonly Guid Machine = Guid.Parse("8ad6f5c0-a4f0-42dc-8c29-59677ea37949");
    const string ServerUrl = "https://example.test";

    [Fact]
    public async Task Lost_ack_retries_same_identity_before_dispatch()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem()) { LoseFirstAck = true };
        var dispatched = 0;
        var adapter = Adapter(dir, teams, server, () => dispatched++);

        await adapter.TickAsync(Machine, CancellationToken.None);
        var pending = teams.Get(ServerUrl, server.Item.Id)!;
        Assert.Equal("pending", pending.AcceptanceState);
        Assert.Equal(0, dispatched);
        Assert.Equal(1, server.Posts);
        Assert.Equal(pending.AtfJobId, server.AcceptedJobId);
        Assert.Equal(Machine, pending.MachineId);

        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("accepted", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        Assert.Equal(2, server.Posts);
        Assert.Equal(pending.AtfJobId, server.AcceptedJobId);
        Assert.Equal(1, dispatched);
    }

    [Fact]
    public async Task Restart_reads_server_acceptance_before_resuming_local_team()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        var teams = new PRFactoryTeamStore(JobDatabase.Create(path, TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem());
        var dispatched = 0;
        await Adapter(dir, teams, server, () => dispatched++).TickAsync(Machine, CancellationToken.None);
        Assert.Equal(1, server.Posts);
        Assert.Equal(1, dispatched);

        var reopened = new PRFactoryTeamStore(JobDatabase.Open(path, TimeSpan.FromSeconds(2)));
        await Adapter(dir, reopened, server, () => dispatched++).TickAsync(Machine, CancellationToken.None);
        Assert.Equal(1, server.Posts);
        Assert.True(server.Gets >= 1);
        Assert.Equal(1, dispatched);
        Assert.Equal("accepted", reopened.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Lost_authority_fences_publication_and_keeps_local_result(HttpStatusCode status)
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem());
        var job = NewJob() with { Status = JobStatus.Running };
        var adapter = Adapter(dir, teams, server, () => { }, () => job);
        await adapter.TickAsync(Machine, CancellationToken.None);
        job = job with { Status = JobStatus.Completed, ResultText = "local result" };
        server.GetOverride = status;

        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("reconciliation_needed", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        Assert.Equal("local result", job.ResultText);
        Assert.Equal(0, server.Uploads);
        Assert.Equal(0, server.Completions);
        // Fenced teams keep observing the server only for a definitive disposition; nothing is published.
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal(0, server.Uploads + server.Completions);
        Assert.Equal("reconciliation_needed", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        Assert.Contains(teams.ReconciliationNeeded(ServerUrl), t => t.WorkItemId == server.Item.Id);
        teams.RecordExternal(ServerUrl, server.Item.Id, "reviewer", "reviewer", "team-1", "secret-ticket", DateTimeOffset.UtcNow.AddHours(1));
        var state = StateDirectory.Open(dir.Path);
        PRFactoryConnection.PublishJoinTickets(state, teams, ServerUrl, "fake-token");
        var snapshot = File.ReadAllText(dir.File("prfactory-joins.json"));
        Assert.Contains("reconciliation needed", snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain("external member reviewer", snapshot, StringComparison.Ordinal);

        // Once the server confirms the item terminal and the local team is closed, the fence notice drops out.
        teams.Finish(ServerUrl, server.Item.Id, "failed");
        Assert.Empty(teams.ReconciliationNeeded(ServerUrl));
        PRFactoryConnection.PublishJoinTickets(state, teams, ServerUrl, "fake-token");
        Assert.DoesNotContain("reconciliation needed", File.ReadAllText(dir.File("prfactory-joins.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Polling_an_already_fenced_item_does_not_log_the_fence_again()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem());
        var logs = new List<string>();
        var clock = new ManualClock();
        var questions = new PRFactoryQuestions(clock);
        var adapter = Adapter(dir, teams, server, () => { }, log: logs.Add, questions: questions);
        server.Status = 1;
        await adapter.TickAsync(Machine, CancellationToken.None);
        server.Status = 6;
        for (var i = 0; i < 3; i++)
        {
            await adapter.TickAsync(Machine, CancellationToken.None);
            await questions.IdleAsync();
            clock.Second += 300; // A fenced item is asked about once per five minutes.
        }
        Assert.Equal("reconciliation_needed", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        Assert.Single(logs, l => l.Contains("reconciliation needed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Acceptance_conflict_fences_before_any_job_dispatch()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem()) { PostOverride = HttpStatusCode.Conflict };
        var dispatched = 0;
        await Adapter(dir, teams, server, () => dispatched++).TickAsync(Machine, CancellationToken.None);
        Assert.Equal(0, dispatched);
        Assert.Equal("reconciliation_needed", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
    }

    [Fact]
    public async Task Fence_log_and_status_name_the_refused_call_and_the_server_error()
    {
        using var dir = new TempStateDir();
        var database = JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2));
        var teams = new PRFactoryTeamStore(database);
        var server = new FakeServer(NewItem());
        using var authority = Authority(database, teams);
        var logs = new List<string>();
        var adapter = Adapter(dir, teams, server, () => { }, log: logs.Add, authority: authority);
        await adapter.TickAsync(Machine, CancellationToken.None);
        server.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/atf-acceptance", StringComparison.Ordinal)
            ? Error(HttpStatusCode.Conflict, "{\"code\":\"lease_mismatch\",\"message\":\"" + new string('x', 1000) + "\"}") : null;

        await adapter.TickAsync(Machine, CancellationToken.None);

        PRFactoryConnection.PublishJoinTickets(StateDirectory.Open(dir.Path), teams, ServerUrl, "fake-token");
        var log = Assert.Single(logs, l => l.Contains("acceptance_conflict", StringComparison.Ordinal));
        foreach (var text in new[] { log, File.ReadAllText(dir.File("prfactory-joins.json")) })
        {
            Assert.Contains("GET", text, StringComparison.Ordinal);
            Assert.Contains($"/api/worker/work-items/{server.Item.Id:D}/atf-acceptance", text, StringComparison.Ordinal);
            Assert.Contains("409", text, StringComparison.Ordinal);
            Assert.Contains("lease_mismatch", text, StringComparison.Ordinal);
            Assert.InRange(text.Length, 1, 900);
        }
    }

    [Theory]
    [InlineData("/atf-acceptance", HttpStatusCode.ServiceUnavailable)]
    [InlineData("/artefacts/", HttpStatusCode.InternalServerError)]
    [InlineData("/complete/", HttpStatusCode.ServiceUnavailable)]
    [InlineData("/complete/", null)] // A TLS or connection error.
    public async Task Unavailable_server_defers_with_backoff_and_then_delivers(string endpoint, HttpStatusCode? status)
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var item = NewItem();
        item.Type = "Implementation";
        var server = new FakeServer(item);
        var job = NewJob() with { Status = JobStatus.Running, Cwd = dir.Path };
        var logs = new List<string>();
        var adapter = Adapter(dir, teams, server, () => { }, () => job, logs.Add);
        await adapter.TickAsync(Machine, CancellationToken.None);
        job = job with { Status = JobStatus.Completed, ResultText = "done" };
        var attempts = 0;
        server.Intercept = request =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains(endpoint, StringComparison.Ordinal)) { return null; }
            attempts++;
            return status is { } code ? Error(code, "{\"error\":\"database_unavailable\"}")
                : throw new HttpRequestException("The SSL connection could not be established");
        };

        await adapter.TickAsync(Machine, CancellationToken.None);
        server.Intercept = null;
        Assert.Equal(1, attempts);
        Assert.Equal(("claimed", "accepted"), (teams.Get(ServerUrl, item.Id)!.State, teams.Get(ServerUrl, item.Id)!.AcceptanceState));
        Assert.Equal(0, server.Completions);
        var line = Assert.Single(logs, l => l.Contains(endpoint, StringComparison.Ordinal));
        if (status is { } s)
        {
            Assert.Contains($"{(int)s}", line, StringComparison.Ordinal);
            Assert.Contains("database_unavailable", line, StringComparison.Ordinal);
        }

        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal(1, server.Completions);
        Assert.Equal("completed", teams.Get(ServerUrl, item.Id)!.State);
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("disposition")]
    [InlineData("unavailable")]
    [InlineData("text")]
    public async Task Echoed_query_lease_and_bearer_reach_neither_log_nor_status(string answer)
    {
        using var dir = new TempStateDir();
        var database = JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2));
        var teams = new PRFactoryTeamStore(database);
        var server = new FakeServer(NewItem());
        using var authority = Authority(database, teams);
        var logs = new List<string>();
        var adapter = Adapter(dir, teams, server, () => { }, log: logs.Add, authority: authority);
        await adapter.TickAsync(Machine, CancellationToken.None);
        var lease = server.Item.LeaseToken!.Value;
        var echo = $"stale_lease GET https://h.test/agent-commands?leaseToken={lease:D}&probe=1 lease {lease.ToString("N").ToUpperInvariant()} {lease:D} Bearer fake-token";
        server.Intercept = request => !request.RequestUri!.AbsolutePath.EndsWith("/atf-acceptance", StringComparison.Ordinal) ? null : answer switch
        {
            "conflict" => Error(HttpStatusCode.Conflict, "{\"message\":\"" + echo + "\"}"),
            "unavailable" => Error(HttpStatusCode.ServiceUnavailable, "{\"message\":\"" + echo + "\"}"),
            "text" => new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(echo) },
            _ => Error(HttpStatusCode.OK, "{\"atfJobId\":\"" + server.AcceptedJobId + "\",\"status\":6,\"disposition\":\"reconciliation-needed\",\"dispositionReason\":\"" + echo + "\"}"),
        };

        await adapter.TickAsync(Machine, CancellationToken.None);
        PRFactoryConnection.PublishJoinTickets(StateDirectory.Open(dir.Path), teams, ServerUrl, "fake-token");

        var log = string.Join('\n', logs);
        var status = File.ReadAllText(dir.File("prfactory-joins.json"));
        foreach (var secret in new[] { lease.ToString("D"), lease.ToString("N"), "fake-token", "probe=1" })
        {
            Assert.DoesNotContain(secret, log, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, status, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(answer != "text", log.Contains("stale_lease", StringComparison.Ordinal)); // The useful message stays.
        Assert.Equal(answer is "conflict" or "disposition", status.Contains("stale_lease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refused_upload_never_repeats_the_lease_or_the_bearer_token()
    {
        var lease = Guid.NewGuid();
        var client = new PRFactoryClient(PRFactoryClient.CreateHttpClient(ServerUrl, "fake-token",
            new FakeHandler(_ => Error(HttpStatusCode.BadRequest, $"{{\"error\":\"bad_document lease {lease:D} Bearer fake-token\"}}"))));
        client.Protect(lease);
        var artefacts = await Assert.ThrowsAsync<InvalidDataException>(() => client.UploadArtefactPayloadAsync(Guid.NewGuid(), "{}", CancellationToken.None));
        var attachment = await Assert.ThrowsAsync<InvalidDataException>(() => client.UploadAttachmentAsync(Guid.NewGuid(),
            new("key", "text/plain", [1]), CancellationToken.None));
        foreach (var message in new[] { artefacts.Message, attachment.Message })
        {
            Assert.Contains("bad_document", message, StringComparison.Ordinal);
            Assert.DoesNotContain(lease.ToString("D"), message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fake-token", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Status_masks_a_reason_that_an_older_version_stored()
    {
        using var dir = new TempStateDir();
        var database = JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2));
        var teams = new PRFactoryTeamStore(database);
        var server = new FakeServer(NewItem());
        await Adapter(dir, teams, server, () => { }).TickAsync(Machine, CancellationToken.None);
        teams.SetAcceptance(ServerUrl, server.Item.Id, "reconciliation_needed");
        new PRFactoryAuthorityStore(database).Set(ServerUrl, server.Item.Id, "reconciliation-needed", $"old_reason {server.Item.LeaseToken:D} fake-token");

        PRFactoryConnection.PublishJoinTickets(StateDirectory.Open(dir.Path), teams, ServerUrl, "fake-token");

        var status = File.ReadAllText(dir.File("prfactory-joins.json"));
        Assert.Contains("old_reason", status, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Item.LeaseToken!.Value.ToString("D"), status, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-token", status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sandbox_refusal_with_an_undecodable_message_skips_only_that_item()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem());
        var refused = NewItem();
        refused.RepositoryId = server.Item.RepositoryId;
        server.Intercept = request => request.RequestUri!.AbsolutePath switch
        {
            var path when path.EndsWith("/poll", StringComparison.Ordinal) => Error(HttpStatusCode.OK, "{\"workItems\":["
                + JsonSerializer.Serialize(refused, PRFactoryWorkItemJson.Default.PRFactoryWorkItem) + ","
                + JsonSerializer.Serialize(server.Item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem) + "]}"),
            var path when path.EndsWith($"/claim/{refused.Id:D}", StringComparison.Ordinal) =>
                Error(HttpStatusCode.Conflict, """{"code":"sandbox_v1_required","error":"\uD800"}"""),
            _ => null,
        };

        await Adapter(dir, teams, server, () => { }).TickAsync(Machine, CancellationToken.None);

        Assert.Null(teams.Get(ServerUrl, refused.Id));
        Assert.NotNull(teams.Get(ServerUrl, server.Item.Id));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Undecodable_error_text_does_not_change_the_decision_of_the_status(HttpStatusCode status)
    {
        using var dir = new TempStateDir();
        var database = JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2));
        var teams = new PRFactoryTeamStore(database);
        var server = new FakeServer(NewItem());
        using var authority = Authority(database, teams);
        var adapter = Adapter(dir, teams, server, () => { }, authority: authority);
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.True(authority.MayLaunch(server.Item.Id));
        server.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/atf-acceptance", StringComparison.Ordinal)
            ? Error(status, """{"error":"\uD800"}""") : null;

        if (status == HttpStatusCode.Unauthorized)
        {
            await Assert.ThrowsAsync<WorkerTokenRejectedException>(() => adapter.TickAsync(Machine, CancellationToken.None));
            return;
        }
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("reconciliation_needed", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        Assert.False(authority.MayLaunch(server.Item.Id));
    }

    [Fact]
    public async Task Legacy_lease_work_is_delivered_on_the_tick_after_the_server_recovers()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var item = NewItem();
        item.Type = "Implementation";
        var server = new FakeServer(item) { EndpointMissing = true };
        var job = NewJob() with { Status = JobStatus.Running, Cwd = dir.Path };
        var adapter = Adapter(dir, teams, server, () => { }, () => job);
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("legacy", teams.Get(ServerUrl, item.Id)!.AcceptanceState);
        job = job with { Status = JobStatus.Completed, ResultText = "done" };
        server.Intercept = request => request.RequestUri!.AbsolutePath.Contains("/complete/", StringComparison.Ordinal)
            ? Error(HttpStatusCode.ServiceUnavailable, "{}") : null;
        for (var i = 0; i < 4; i++) { await adapter.TickAsync(Machine, CancellationToken.None); }
        Assert.Equal(0, server.Completions);

        server.Intercept = null;
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal(1, server.Completions);
    }

    [Fact]
    public async Task Repeated_server_failures_back_off_only_after_the_first_acceptance()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem()) { PostOverride = HttpStatusCode.ServiceUnavailable };
        var adapter = Adapter(dir, teams, server, () => { });

        for (var i = 0; i < 5; i++) { await adapter.TickAsync(Machine, CancellationToken.None); }

        Assert.Equal(5, server.Posts); // A pending claim can expire, so every tick tries it.
        Assert.Equal("pending", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);

        server.PostOverride = null;
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("accepted", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        server.GetOverride = HttpStatusCode.ServiceUnavailable;
        var before = server.Gets;
        for (var i = 0; i < 5; i++) { await adapter.TickAsync(Machine, CancellationToken.None); }
        Assert.Equal(before + 2, server.Gets); // The failure and the next-tick retry; the third one waits.
        Assert.Equal(TimeSpan.FromSeconds(30), PRFactoryWorkItems.TransportDelay(1000));
    }

    [Fact]
    public async Task Database_that_cannot_be_opened_defers_the_job_submit_and_names_the_path()
    {
        using var dir = new TempStateDir();
        var folder = Directory.CreateDirectory(dir.File("db")).FullName;
        var path = Path.Combine(folder, "jobs.db");
        var unavailable = JobDatabase.Create(path, TimeSpan.FromSeconds(2));
        Directory.Move(folder, folder + "-moved");
        var failure = Assert.Throws<StorageException>(() => unavailable.OpenConnection());
        Assert.Equal(StorageFailure.Unavailable, failure.Failure);
        Assert.Equal(14, Assert.IsType<Microsoft.Data.Sqlite.SqliteException>(failure.InnerException).SqliteErrorCode);
        Assert.Contains(path, failure.Message, StringComparison.Ordinal);

        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem());
        var logs = new List<string>();
        var submit = JobResult.Fail(JobErrors.FromStorage(failure));
        var adapter = Adapter(dir, teams, server, () => { }, log: logs.Add, submit: () => submit);
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("claimed", teams.Get(ServerUrl, server.Item.Id)!.State); // Not reported as failed.
        Assert.Contains(logs, l => l.Contains(teams.DatabasePath, StringComparison.Ordinal));

        submit = JobResult.Ok(new JobView("local-job", JobStatus.Queued, null, null, 0), "accepted");
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("local-job", teams.MemberJob(ServerUrl, server.Item.Id, "lead", 0));
    }

    [Fact]
    public async Task Server_reconciliation_status_fences_existing_local_job()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem());
        var job = NewJob() with { Status = JobStatus.Running };
        var adapter = Adapter(dir, teams, server, () => { }, () => job);
        server.Status = 1;
        await adapter.TickAsync(Machine, CancellationToken.None);
        job = job with { Status = JobStatus.Completed, ResultText = "kept" };
        server.Status = 6;
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("reconciliation_needed", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        Assert.Equal("kept", job.ResultText);
        Assert.Equal(0, server.Uploads);
    }

    [Fact]
    public async Task Server_without_acceptance_routes_uses_legacy_lease_and_logs_once()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem()) { EndpointMissing = true };
        var logs = new List<string>();
        var dispatched = 0;
        var adapter = Adapter(dir, teams, server, () => dispatched++, log: logs.Add);

        await adapter.TickAsync(Machine, CancellationToken.None);
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("legacy", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        Assert.Equal(1, dispatched);
        Assert.Equal(1, server.Posts);
        Assert.Single(logs, line => line.Contains("legacy lease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Missing_work_item_is_fenced_instead_of_legacy_dispatch()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem()) { EndpointMissing = true, LeaseLost = true };
        var dispatched = 0;
        await Adapter(dir, teams, server, () => dispatched++).TickAsync(Machine, CancellationToken.None);
        Assert.Equal(0, dispatched);
        Assert.Equal("reconciliation_needed", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
    }

    [Fact]
    public async Task Release_refuses_an_active_or_unknown_team()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem()) { Status = 1 };
        await Adapter(dir, teams, server, () => { }).TickAsync(Machine, CancellationToken.None);
        Assert.Equal("accepted", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        Assert.Equal(PRFactoryReleaseResult.NotFenced, teams.ReleaseFenced(ServerUrl, server.Item.Id));
        Assert.NotNull(teams.Get(ServerUrl, server.Item.Id));
        Assert.Equal(PRFactoryReleaseResult.NotFound, teams.ReleaseFenced(ServerUrl, Guid.NewGuid()));
    }

    [Fact]
    public async Task Release_forgets_a_fenced_team_and_the_next_poll_claims_it_again()
    {
        using var dir = new TempStateDir();
        var database = JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2));
        var teams = new PRFactoryTeamStore(database);
        var server = new FakeServer(NewItem());
        var adapter = Adapter(dir, teams, server, () => { });
        server.Status = 1;
        await adapter.TickAsync(Machine, CancellationToken.None);
        server.Status = 6;
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal("reconciliation_needed", teams.Get(ServerUrl, server.Item.Id)!.AcceptanceState);
        teams.RecordExternal(ServerUrl, server.Item.Id, "reviewer", "reviewer", "team-1", "t", DateTimeOffset.UtcNow.AddHours(1));
        var authority = new PRFactoryAuthorityStore(database);
        teams.MarkExternalClosed(ServerUrl, server.Item.Id);
        authority.Set(ServerUrl, server.Item.Id, "accepted", null);
        authority.Set(ServerUrl, server.Item.Id, "reconciliation-needed", "test");
        authority.Stopped(ServerUrl, server.Item.Id);
        Assert.NotEmpty(authority.Read(ServerUrl));

        var oldJob = teams.Get(ServerUrl, server.Item.Id)!.AtfJobId;
        Assert.Equal(PRFactoryReleaseResult.Released, teams.ReleaseFenced(ServerUrl, server.Item.Id));
        Assert.Null(teams.Get(ServerUrl, server.Item.Id));
        Assert.Empty(authority.Read(ServerUrl));
        // A stale fenced poll racing the release must not resurrect the authority row.
        authority.Set(ServerUrl, server.Item.Id, "reconciliation-needed", "late");
        Assert.Empty(authority.Read(ServerUrl));

        server.Status = 1;
        await adapter.TickAsync(Machine, CancellationToken.None);
        var reclaimed = teams.Get(ServerUrl, server.Item.Id);
        Assert.NotNull(reclaimed);
        Assert.NotEqual(oldJob, reclaimed.AtfJobId); // A fresh claim with its own acceptance identity.
    }

    [Fact]
    public async Task Release_fails_closed_until_the_stop_is_acknowledged_and_nothing_is_uncertain()
    {
        using var dir = new TempStateDir();
        using var jobs = new JobFixture();
        var teams = new PRFactoryTeamStore(jobs.Database);
        var authority = new PRFactoryAuthorityStore(jobs.Database);
        var server = new FakeServer(NewItem());
        var adapter = RealJobsAdapter(dir, teams, server, jobs);
        var id = server.Item.Id;
        server.Status = 1;
        await adapter.TickAsync(Machine, CancellationToken.None);
        var lead = teams.MemberJob(ServerUrl, id, "lead", 0)!;
        // Fenced, but the authority write has not happened yet (SetAcceptance-to-Observe gap).
        teams.SetAcceptance(ServerUrl, id, "reconciliation_needed");
        MarkJob(jobs, lead, "completed"); // e.g. a completed job that still owns a retained session
        Assert.Equal(PRFactoryReleaseResult.StopNotAcknowledged, teams.ReleaseFenced(ServerUrl, id));
        authority.Set(ServerUrl, id, "accepted", null);
        Assert.Equal(PRFactoryReleaseResult.StopNotAcknowledged, teams.ReleaseFenced(ServerUrl, id));
        authority.Set(ServerUrl, id, "reconciliation-needed", "gap"); // stopping=1 until the daemon acknowledges
        Assert.Equal(PRFactoryReleaseResult.StopNotAcknowledged, teams.ReleaseFenced(ServerUrl, id));
        authority.Stopped(ServerUrl, id);
        MarkJob(jobs, lead, "needs_reconciliation");
        Assert.Equal(PRFactoryReleaseResult.NeedsReconciliation, teams.ReleaseFenced(ServerUrl, id));
        MarkJob(jobs, lead, "completed");
        teams.RecordExternal(ServerUrl, id, "reviewer", "reviewer", "team-1", "t", DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal(PRFactoryReleaseResult.ExternalMemberOpen, teams.ReleaseFenced(ServerUrl, id));
        teams.MarkExternalClosed(ServerUrl, id);
        Assert.Equal(PRFactoryReleaseResult.Released, teams.ReleaseFenced(ServerUrl, id));
    }

    [Fact]
    public async Task Reclaim_after_release_starts_a_fresh_job_and_drops_old_pending_commands()
    {
        using var dir = new TempStateDir();
        using var jobs = new JobFixture();
        var teams = new PRFactoryTeamStore(jobs.Database);
        var authority = new PRFactoryAuthorityStore(jobs.Database);
        var server = new FakeServer(NewItem());
        var adapter = RealJobsAdapter(dir, teams, server, jobs);
        var id = server.Item.Id;
        server.Status = 1;
        await adapter.TickAsync(Machine, CancellationToken.None);
        var oldLead = teams.MemberJob(ServerUrl, id, "lead", 0)!;
        // A stable key within one acceptance: another tick maps the same job.
        await adapter.TickAsync(Machine, CancellationToken.None);
        Assert.Equal(oldLead, teams.MemberJob(ServerUrl, id, "lead", 0));

        server.Status = 6;
        await adapter.TickAsync(Machine, CancellationToken.None);
        MarkJob(jobs, oldLead, "failed");
        authority.Set(ServerUrl, id, "accepted", null);
        authority.Set(ServerUrl, id, "reconciliation-needed", "test");
        authority.Stopped(ServerUrl, id);
        teams.SavePendingCommand(ServerUrl, id, Guid.NewGuid(), "{}", oldLead);
        Assert.Equal(PRFactoryReleaseResult.Released, teams.ReleaseFenced(ServerUrl, id));
        Assert.Empty(teams.PendingCommands(ServerUrl, id));

        server.Status = 1;
        server.AcceptedJobId = null;
        await adapter.TickAsync(Machine, CancellationToken.None);
        var newLead = teams.MemberJob(ServerUrl, id, "lead", 0);
        Assert.NotNull(newLead);
        Assert.NotEqual(oldLead, newLead);
        Assert.Equal(JobStatus.Queued, jobs.Store.GetJob(newLead)!.Status);
        Assert.Equal(JobStatus.Failed, jobs.Store.GetJob(oldLead)!.Status); // Old results are kept untouched.
    }

    static void MarkJob(JobFixture jobs, string jobId, string status)
    {
        using var connection = jobs.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE jobs SET status=$status WHERE job_id=$id";
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$id", jobId);
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task Status_hints_how_to_release_a_fenced_team()
    {
        using var dir = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(2)));
        var server = new FakeServer(NewItem());
        var adapter = Adapter(dir, teams, server, () => { });
        server.Status = 1;
        await adapter.TickAsync(Machine, CancellationToken.None);
        server.Status = 6;
        await adapter.TickAsync(Machine, CancellationToken.None);
        PRFactoryConnection.PublishJoinTickets(StateDirectory.Open(dir.Path), teams, ServerUrl, "fake-token");
        Assert.Contains($"atf prfactory release {server.Item.Id:D}", File.ReadAllText(dir.File("prfactory-joins.json")), StringComparison.Ordinal);
    }

    static PRFactoryAuthority Authority(JobDatabase database, PRFactoryTeamStore teams) => new(ServerUrl,
        new PRFactoryAuthorityStore(database), teams, _ => JobResult.Fail(JobErrors.NotFound), (_, _) => true, _ => true);

    static HttpResponseMessage Error(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    static PRFactoryWorkItem NewItem() => new()
    {
        Id = Guid.NewGuid(),
        RepositoryId = Guid.NewGuid(),
        ReadOnly = true,
        LeaseToken = Guid.NewGuid(),
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Do work"
    };

    static JobRecord NewJob() => new("local-job", "prfactory", "connector", "connector-lead", "local-job", "prompt", "",
        JobStatus.Queued, null, null, 0, "codex", null, null, null);

    static PRFactoryWorkItems Adapter(TempStateDir dir, PRFactoryTeamStore teams, FakeServer server,
        Action onSubmit, Func<JobRecord>? job = null, Action<string>? log = null,
        PRFactoryAuthority? authority = null, Func<JobResult>? submit = null, PRFactoryQuestions? questions = null)
    {
        var local = job ?? NewJob;
        var client = new PRFactoryClient(PRFactoryClient.CreateHttpClient(ServerUrl, "fake-token", new FakeHandler(server.Reply)));
        return new PRFactoryWorkItems(ServerUrl, [new RepositoryMapping(server.Item.RepositoryId!.Value, dir.Path)], teams, client,
            _ => { onSubmit(); return submit?.Invoke() ?? JobResult.Ok(new JobView("local-job", JobStatus.Queued, null, null, 0), "accepted"); },
            _ => local(), () => { }, log: log, authority: authority, questions: questions);
    }

    static PRFactoryWorkItems RealJobsAdapter(TempStateDir dir, PRFactoryTeamStore teams, FakeServer server, JobFixture jobs)
    {
        var accept = new AcceptJob(jobs.Store, JobFixture.Operator, jobs.Limits, jobs.TestProfile, jobs.Admission,
            [BackendCatalog.Fake, BackendCatalog.Codex]);
        var client = new PRFactoryClient(PRFactoryClient.CreateHttpClient(ServerUrl, "fake-token", new FakeHandler(server.Reply)));
        return new PRFactoryWorkItems(ServerUrl, [new RepositoryMapping(server.Item.RepositoryId!.Value, dir.Path)], teams, client,
            accept.Execute, jobs.Store.GetJob, () => { });
    }

    sealed class FakeServer(PRFactoryWorkItem item)
    {
        public PRFactoryWorkItem Item { get; } = item;
        public bool LoseFirstAck { get; set; }
        public bool EndpointMissing { get; set; }
        public bool LeaseLost { get; set; }
        public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }
        public HttpStatusCode? GetOverride { get; set; }
        public HttpStatusCode? PostOverride { get; set; }
        public int Status { get; set; } = 1;
        public string? AcceptedJobId { get; set; }
        public int Posts { get; private set; }
        public int Gets { get; private set; }
        public int Uploads { get; private set; }
        public int Completions { get; private set; }

        public HttpResponseMessage Reply(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (Intercept?.Invoke(request) is { } intercepted) { return intercepted; }
            if (ManagedWire.Reply(request) is { } managed) { return managed; }
            if (path.EndsWith("/poll", StringComparison.Ordinal))
            {
                return Json("{\"workItems\":[" + JsonSerializer.Serialize(Item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem) + "]}");
            }
            if (path.Contains("/claim/", StringComparison.Ordinal))
            {
                return Json("{\"workItem\":" + JsonSerializer.Serialize(Item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem) + "}");
            }
            if (path.EndsWith("/heartbeat", StringComparison.Ordinal))
            {
                return LeaseLost ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json("{\"renewed\":true}");
            }
            if (path.EndsWith("/atf-acceptance", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Get)
                {
                    Gets++;
                    if (EndpointMissing)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }
                    if (GetOverride is { } status)
                    {
                        return new HttpResponseMessage(status);
                    }
                    var query = request.RequestUri.Query;
                    if (AcceptedJobId is null || !query.Contains(Uri.EscapeDataString(AcceptedJobId), StringComparison.Ordinal))
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }
                    return Acceptance();
                }
                Posts++;
                if (EndpointMissing)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                if (PostOverride is { } postStatus)
                {
                    return new HttpResponseMessage(postStatus);
                }
                using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var body = json.RootElement;
                Assert.Equal(Machine, body.GetProperty("machineId").GetGuid());
                Assert.Equal(Item.LeaseToken, body.GetProperty("leaseToken").GetGuid());
                var id = body.GetProperty("jobId").GetString();
                if (AcceptedJobId is not null && AcceptedJobId != id)
                {
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                }
                AcceptedJobId = id;
                if (LoseFirstAck) { LoseFirstAck = false; throw new IOException("ack lost"); }
                return Acceptance();
            }
            if (path.Contains("/artefacts/", StringComparison.Ordinal)) { Uploads++; return Json("{\"accepted\":true}"); }
            if (path.Contains("/complete/", StringComparison.Ordinal)) { Completions++; return Json("{\"accepted\":true}"); }
            throw new InvalidOperationException(path);
        }

        HttpResponseMessage Acceptance() => Json("{\"atfJobId\":\"" + AcceptedJobId + "\",\"status\":" + Status + "}");
        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(reply(request));
    }
}
