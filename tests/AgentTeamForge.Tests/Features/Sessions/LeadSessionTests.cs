using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.External;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.External;
using AgentTeamForge.DAL.Features.Sessions;
using AgentTeamForge.DAL.Features.Wake;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.Jobs;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Sessions;

public sealed class LeadSessionTests
{
    [Fact]
    public void Rename_is_durable_workspace_scoped_and_rejects_closed_sessions()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var lead = sessions.Start("/workspace/shared", "parent=1");
        Assert.True(sessions.Rename(lead.SessionId, lead.Workspace, "planner"));
        Assert.Equal("planner", new LeadSessionStore(f.Database).Info(lead.SessionId, lead.Workspace)!.Name);
        Assert.False(sessions.Rename(lead.SessionId, "/workspace/other", "other"));
        Assert.True(sessions.Close(lead.SessionId, lead.Workspace));
        Assert.False(sessions.Rename(lead.SessionId, lead.Workspace, "closed"));
    }

    [Fact]
    public void Session_info_renames_validates_and_clears_name()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var lead = sessions.Start("/workspace/shared", "parent=1");
        var endpoint = Endpoint(f, sessions);
        var request = new IpcRequest { Op = IpcProtocol.SessionInfo, LeadSessionId = lead.SessionId, Workspace = lead.Workspace };
        Assert.Equal("planner", endpoint.Handle(request with { SessionName = " planner " }).Session!.Name);
        Assert.Equal("planner", endpoint.Handle(request).Session!.Name);
        Assert.Equal("invalid_request", endpoint.Handle(request with { SessionName = new string('x', 65) }).Error);
        Assert.Equal("invalid_request", endpoint.Handle(request with { SessionName = "bad\nname" }).Error);
        Assert.Null(endpoint.Handle(request with { SessionName = "" }).Session!.Name);
    }

    [Fact]
    public void Two_leads_in_one_folder_list_only_their_own_jobs_by_default()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var first = sessions.Start("/workspace/shared", "parent=1");
        var second = sessions.Start("/workspace/shared", "parent=2");
        var endpoint = Endpoint(f, sessions);
        var a = Submit(endpoint, first, "same-key");
        var b = Submit(endpoint, second, "same-key");

        Assert.Equal([a], List(endpoint, first).Page!.Jobs.Select(j => j.JobId));
        Assert.Equal([b], List(endpoint, second).Page!.Jobs.Select(j => j.JobId));
        Assert.Equal(2, endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobList,
            LeadSessionId = first.SessionId,
            Workspace = first.Workspace,
            AllWorkspace = true
        }).Page!.Jobs.Count);
        // Listing the workspace does not establish native ownership for adopting a sibling's jobs.
        Assert.Equal("owned_by_previous_session", endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobGet,
            LeadSessionId = second.SessionId,
            Workspace = second.Workspace,
            JobId = a
        }).Error);
        Assert.Equal("owned_by_previous_session", endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobStop,
            LeadSessionId = second.SessionId,
            Workspace = second.Workspace,
            JobId = a
        }).Error);
        var other = sessions.Start("/workspace/other", "parent=3");
        Assert.Equal("owned_by_previous_session", endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobGet,
            LeadSessionId = other.SessionId,
            Workspace = other.Workspace,
            JobId = a
        }).Error);
    }

    [Fact]
    public void Bridge_restart_after_resume_readopts_the_resumed_session()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = sessions.Start("/workspace/shared", "parent=old");
        Submit(Endpoint(f, sessions), old, "task");
        var fresh = sessions.Start("/workspace/shared", "parent=new");
        Assert.NotNull(sessions.Resume(old.SessionId, "/workspace/shared", "parent=new").Session);

        Assert.Equal(old.SessionId, sessions.Start("/workspace/shared", "parent=new").SessionId);
        Assert.NotEqual(fresh.SessionId, old.SessionId);
    }

    [Fact]
    public void Resume_refuses_a_session_owned_by_another_live_native_unless_forced()
    {
        using var f = new JobFixture();
        var live = new HashSet<string> { "native-a" };
        var sessions = new LeadSessionStore(f.Database) { OwnerLive = owner => live.Contains(owner.NativeId) };
        var endpoint = Endpoint(f, sessions);
        var owned = sessions.Start("/workspace/shared", "parent=1", "claude", "native-a", "/home/.claude");
        Submit(endpoint, owned, "task");
        var caller = sessions.Start("/workspace/shared", "parent=2", "claude", "native-b", "/home/.claude");
        Assert.DoesNotContain(caller.RecoverableSessions, s => s.SessionId == owned.SessionId);
        var resume = new IpcRequest
        {
            Op = IpcProtocol.SessionResume,
            LeadSessionId = owned.SessionId,
            Workspace = owned.Workspace,
            BindingKey = "parent=2",
            NativeKind = "claude",
            NativeSessionId = "native-b",
            NativeHome = "/home/.claude"
        };

        var refused = endpoint.Handle(resume);
        Assert.Equal(JobErrors.SessionOwned, refused.Error);
        Assert.Contains("native-a", refused.ErrorDetail);
        // The refusal leaves the owner's binding untouched.
        Assert.Equal(owned.SessionId, sessions.Start("/workspace/shared", "parent=1", "claude", "native-a", "/home/.claude").SessionId);
        // The owner's own native session may always re-adopt it.
        Assert.True(endpoint.Handle(resume with { BindingKey = "parent=3", NativeSessionId = "native-a" }).Ok);

        var forced = endpoint.Handle(resume with { Force = true });
        Assert.True(forced.Ok, forced.Error);
        Assert.Equal(owned.SessionId, forced.Session!.SessionId);
    }

    [Fact]
    public void Dead_owner_is_listed_with_owner_and_can_be_resumed()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database) { OwnerLive = owner => owner.NativeId == "native-b" };
        var endpoint = Endpoint(f, sessions);
        var dead = sessions.Start("/workspace/shared", "parent=1", "claude", "native-a", "/home/.claude");
        Submit(endpoint, dead, "dead");
        var mine = sessions.Start("/workspace/shared", "parent=old", "claude", "native-b", "/home/.claude");
        Submit(endpoint, mine, "mine");
        var caller = sessions.Start("/workspace/shared", "parent=2", "claude", "native-b", "/home/.claude");

        var listedDead = Assert.Single(caller.RecoverableSessions, s => s.SessionId == dead.SessionId);
        Assert.Equal(("native-a", false, false), (listedDead.OwnerNativeId, listedDead.OwnerLive, listedDead.IsCurrent));
        // A session of this same native session stays listed even though its owner is live.
        var listedMine = Assert.Single(caller.RecoverableSessions, s => s.SessionId == mine.SessionId);
        Assert.Equal(("native-b", true, true), (listedMine.OwnerNativeId, listedMine.OwnerLive, listedMine.IsCurrent));
        var resumed = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionResume,
            LeadSessionId = dead.SessionId,
            Workspace = dead.Workspace,
            BindingKey = "parent=2",
            NativeKind = "claude",
            NativeSessionId = "native-b",
            NativeHome = "/home/.claude"
        });
        Assert.True(resumed.Ok, resumed.Error);
    }

    [Fact]
    public void Pi_lead_is_owned_through_its_live_pi_wake_target()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database)
        {
            OwnerLive = owner => AgentTeamForge.Business.Features.Wake.LeadOwnerLiveness.IsLive(owner, new AgentTeamForge.Business.Features.Wake.ClaudeWakeMailbox())
        };
        var endpoint = Endpoint(f, sessions);
        var wake = new WakeStore(f.Database);
        var livePi = "pi:" + Environment.ProcessId;
        var deadPi = "pi:" + int.MaxValue;
        var live = sessions.Start("/workspace/shared", "parent=1");
        Submit(endpoint, live, "live");
        var liveTarget = wake.Register(livePi, "pi", "/state/pi-wake-live.jsonl", "", "");
        sessions.BindWake(live.SessionId, liveTarget.Key, liveTarget.Generation);
        var dead = sessions.Start("/workspace/shared", "parent=2");
        Submit(endpoint, dead, "dead");
        var deadTarget = wake.Register(deadPi, "pi", "/state/pi-wake-dead.jsonl", "", "");
        sessions.BindWake(dead.SessionId, deadTarget.Key, deadTarget.Generation);
        var caller = sessions.Start("/workspace/shared", "parent=3");
        var info = sessions.Info(caller.SessionId, caller.Workspace)!;
        Assert.DoesNotContain(info.RecoverableSessions, s => s.SessionId == live.SessionId);
        var listedDead = Assert.Single(info.RecoverableSessions, s => s.SessionId == dead.SessionId);
        Assert.Equal((deadPi, false), (listedDead.OwnerNativeId, listedDead.OwnerLive));
        var resume = new IpcRequest { Op = IpcProtocol.SessionResume, LeadSessionId = live.SessionId, Workspace = live.Workspace, BindingKey = "parent=3", WakeKey = "pi:1" };

        Assert.Equal(JobErrors.SessionOwned, endpoint.Handle(resume).Error);
        Assert.True(endpoint.Handle(resume with { LeadSessionId = dead.SessionId }).Ok);
        // The same Pi process, identified by its wake target, may re-adopt its own session.
        Assert.True(endpoint.Handle(resume with { BindingKey = "parent=4", WakeKey = livePi }).Ok);
    }

    [Fact]
    public void Late_wake_binding_covers_jobs_still_running()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var lead = sessions.Start("/workspace/shared", "parent=1");
        var id = Submit(Endpoint(f, sessions), lead, "task");
        var wake = new WakeStore(f.Database);
        var target = wake.Register("codex:late", "codex", "late", "", "/tmp");
        sessions.BindWake(lead.SessionId, target.Key, target.Generation);

        var claim = f.Store.BeginNextAttempt()!;
        Assert.Equal(id, claim.Job.JobId);
        Assert.True(f.Store.Complete(new AgentTeamForge.DAL.Features.Jobs.RunRef(claim.Job.JobId,
            claim.RunId, claim.Generation, claim.Correlation), "done"));
        Assert.Equal(target.Key, Assert.Single(wake.Pending()).Target.Key);
    }

    [Fact]
    public void Restarted_lead_resumes_jobs_and_moves_unread_wake_to_new_bridge()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var workspace = Path.GetFullPath(Path.GetDirectoryName(f.DatabasePath)!);
        var old = sessions.Start(workspace, "parent=old");
        var wake = new WakeStore(f.Database);
        var oldTarget = wake.Register("codex:old", "codex", "old", "", "/tmp");
        var endpoint = Endpoint(f, sessions, wake);
        var accepted = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobSubmit,
            LeadSessionId = old.SessionId,
            Workspace = old.Workspace,
            Backend = "fake",
            IdempotencyKey = "task",
            Instruction = "hello",
            WakeKey = oldTarget.Key,
            WakeGeneration = oldTarget.Generation
        });
        Assert.True(accepted.Ok);

        var fresh = sessions.Start(workspace, "parent=new");
        Assert.NotEqual(old.SessionId, fresh.SessionId);
        Assert.Contains(fresh.RecoverableSessions, candidate => candidate.SessionId == old.SessionId);
        var resumed = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionResume,
            LeadSessionId = old.SessionId,
            Workspace = old.Workspace,
            BindingKey = "parent=new"
        });
        Assert.True(resumed.Ok, resumed.Error);
        Assert.Equal(accepted.Job!.JobId, Assert.Single(List(endpoint, resumed.Session!).Page!.Jobs).JobId);
        var newTarget = wake.Register("codex:new", "codex", "new", "", "/tmp");
        sessions.BindWake(old.SessionId, newTarget.Key, newTarget.Generation);
        using var connection = f.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT target_key FROM wake_jobs WHERE job_id=$id";
        command.Parameters.AddWithValue("$id", accepted.Job.JobId);
        Assert.Equal(newTarget.Key, command.ExecuteScalar());
        var claim = f.Store.BeginNextAttempt()!;
        Assert.Equal(accepted.Job.JobId, claim.Job.JobId);
        Assert.True(f.Store.Complete(new AgentTeamForge.DAL.Features.Jobs.RunRef(claim.Job.JobId,
            claim.RunId, claim.Generation, claim.Correlation), "done"));
        Assert.Equal(newTarget.Key, Assert.Single(wake.Pending()).Target.Key);
    }

    [Fact]
    public void Spawned_lead_cannot_register_another_leads_valid_native_thread()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var parent = sessions.Start("/workspace/shared", "parent=1");
        var endpoint = Endpoint(f, sessions, new WakeStore(f.Database));
        var firstJob = Submit(endpoint, parent, "first");
        var secondJob = Submit(endpoint, parent, "second");
        var firstThread = Guid.NewGuid().ToString("D");
        var secondThread = Guid.NewGuid().ToString("D");
        using (var connection = f.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE jobs SET backend='codex',session_id=$thread WHERE job_id=$job";
            command.Parameters.AddWithValue("$thread", firstThread);
            command.Parameters.AddWithValue("$job", firstJob);
            command.ExecuteNonQuery();
            command.Parameters["$thread"].Value = secondThread;
            command.Parameters["$job"].Value = secondJob;
            command.ExecuteNonQuery();
        }
        var first = sessions.Start("/workspace/shared", "managed-child:" + firstJob);
        var second = sessions.Start("/workspace/shared", "managed-child:" + secondJob);
        var request = new IpcRequest
        {
            Op = IpcProtocol.WakeRegister,
            LeadSessionId = second.SessionId,
            Workspace = second.Workspace,
            JobId = secondJob,
            WakeKey = "codex:" + firstThread,
            WakeKind = "codex",
            WakeAddress = firstThread,
            WakeHome = "/tmp"
        };
        Assert.False(endpoint.Handle(request).Ok);
        Assert.True(endpoint.Handle(request with { WakeKey = "codex:" + secondThread, WakeAddress = secondThread }).Ok);
        Assert.False(endpoint.Handle(request with { LeadSessionId = first.SessionId }).Ok);
        // A managed Claude child's socket comes from its host process, not a self-reported thread.
        Assert.True(endpoint.Handle(request with
        {
            LeadSessionId = first.SessionId,
            JobId = firstJob,
            WakeKey = "claude:/tmp/child.sock",
            WakeKind = "claude",
            WakeAddress = "/tmp/child.sock",
            WakeSecret = "token",
            WakeHome = null
        }).Ok);
    }

    [Fact]
    public void Other_folders_are_not_recoverable_or_visible()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var a = sessions.Start("/workspace/a", "parent=1");
        var b = sessions.Start("/workspace/b", "parent=1");
        var endpoint = Endpoint(f, sessions);
        var id = Submit(endpoint, a, "task");
        Assert.Empty(b.RecoverableSessions);
        Assert.Empty(List(endpoint, b).Page!.Jobs);
        Assert.False(endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.SessionResume,
            LeadSessionId = a.SessionId,
            Workspace = b.Workspace,
            BindingKey = "parent=2"
        }).Ok);
        Assert.DoesNotContain(List(endpoint, b).Page!.Jobs, job => job.JobId == id);
    }

    const string First = "/workspace/first", Second = "/workspace/second", Home = "/home/.claude";

    static LeadSessionInfo Lead(LeadSessionStore sessions, string workspace, string binding,
        string? kind = "claude", string? native = "native-a", string? home = Home) =>
        sessions.Start(workspace, binding, kind, native, home);

    static IpcRequest ResumeFrom(string sessionId, string workspace, string binding = "new",
        string? kind = "claude", string? native = "native-a", string? home = Home) => new()
        {
            Op = IpcProtocol.SessionResume,
            LeadSessionId = sessionId,
            Workspace = workspace,
            BindingKey = binding,
            NativeKind = kind,
            NativeSessionId = native,
            NativeHome = home
        };

    static IpcResponse Call(JobsEndpoint endpoint, string op, string sessionId, string workspace) =>
        endpoint.Handle(new IpcRequest { Op = op, LeadSessionId = sessionId, Workspace = workspace });

    static string[] Jobs(JobsEndpoint endpoint, string sessionId, string workspace, bool all = false) =>
        [.. endpoint.Handle(new IpcRequest { Op = IpcProtocol.JobList, LeadSessionId = sessionId, Workspace = workspace, AllWorkspace = all })
            .Page!.Jobs.Select(j => j.JobId).Order(StringComparer.Ordinal)];

    static void Moved(JobsEndpoint endpoint, IpcRequest resume)
    {
        var response = endpoint.Handle(resume);
        Assert.True(response.Ok, response.Error);
        Assert.Equal(resume.LeadSessionId, response.Session!.SessionId);
    }

    static string Row(JobFixture f, string sql)
    {
        using var connection = f.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(string.Join('|', values));
        }
        return string.Join('\n', rows);
    }

    [Fact]
    public void Session_info_lists_the_same_native_session_from_another_folder()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "old");
        var endpoint = Endpoint(f, sessions);
        Submit(endpoint, old, "job");
        var caller = Lead(sessions, Second, "new");

        var listed = Assert.Single(Call(endpoint, IpcProtocol.SessionInfo, caller.SessionId, Second).Session!.RecoverableSessions);

        Assert.Equal((old.SessionId, true, 1), (listed.SessionId, listed.IsCurrent, listed.JobCount));
    }

    [Fact]
    public void Moved_session_keeps_unread_external_messages()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "old");
        var team = new ExternalTeam(new ExternalMemberStore(f.Database), new WakeStore(f.Database));
        var ticket = team.CreateTicket(old.SessionId, First, "worker", null).Ticket!;
        var token = team.Join(old.SessionId, ticket.Token).Member!.MemberToken;
        Assert.True(team.Send(token, "prior report").Ok);
        var endpoint = Endpoint(f, sessions, external: team);

        Moved(endpoint, ResumeFrom(old.SessionId, Second));
        var read = Call(endpoint, IpcProtocol.ExternalLeadRead, old.SessionId, Second);

        Assert.Equal("prior report", Assert.Single(read.Inbox!.Messages).Text);
    }

    [Fact]
    public async Task Moved_session_accepts_submit_follow_up_rename_and_list()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "old");
        var endpoint = Endpoint(f, sessions);
        var earlier = Submit(endpoint, old, "earlier");
        var backend = new ScriptedBackend(r => [new BackendEvidence.Ack(r.Correlation), new BackendEvidence.Session(r.Correlation, "child-native"),
            new BackendEvidence.Result(r.Correlation, "done")]);
        using (var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, new AdmissionGate(), _ => { }))
        {
            await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        }

        Moved(endpoint, ResumeFrom(old.SessionId, Second));
        var moved = new IpcRequest { Op = IpcProtocol.JobSubmit, LeadSessionId = old.SessionId, Workspace = Second };
        var submitted = endpoint.Handle(moved with { Op = IpcProtocol.JobSubmit, Backend = "fake", IdempotencyKey = "later", Instruction = "hello" });
        Assert.True(submitted.Ok, submitted.Error);
        var followed = endpoint.Handle(moved with { Op = IpcProtocol.JobFollowUp, JobId = earlier, IdempotencyKey = "follow", Instruction = "again" });
        Assert.True(followed.Ok, followed.Error);
        var renamed = endpoint.Handle(moved with { Op = IpcProtocol.SessionInfo, SessionName = "planner" });
        Assert.Equal((old.SessionId, "planner"), (renamed.Session!.SessionId, renamed.Session.Name));

        string[] expected = [earlier, submitted.Job!.JobId, followed.Job!.JobId];
        Assert.Equal(expected.Distinct().Order(StringComparer.Ordinal), Jobs(endpoint, old.SessionId, Second));
        Assert.Equal(JobErrors.InvalidRequest, Call(endpoint, IpcProtocol.JobList, old.SessionId, First).Error);
    }

    [Fact]
    public void Moved_session_lists_its_jobs_only_in_the_new_folder()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "old");
        var other = Lead(sessions, First, "other", native: "native-b");
        var endpoint = Endpoint(f, sessions);
        var mine = Submit(endpoint, old, "mine");
        var theirs = Submit(endpoint, other, "theirs");
        var row = $"SELECT * FROM lead_sessions WHERE session_id='{other.SessionId}'";
        var before = Row(f, row);

        Moved(endpoint, ResumeFrom(old.SessionId, Second));

        Assert.Equal([mine], Jobs(endpoint, old.SessionId, Second, all: true));
        Assert.Equal([theirs], Jobs(endpoint, other.SessionId, First, all: true));
        Assert.Equal(before, Row(f, row));
    }

    [Fact]
    public void Same_native_session_can_move_back_to_the_first_folder()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "old");
        var endpoint = Endpoint(f, sessions);
        var job = Submit(endpoint, old, "job");

        Moved(endpoint, ResumeFrom(old.SessionId, Second));
        Lead(sessions, First, "again");
        Moved(endpoint, ResumeFrom(old.SessionId, First, "again"));

        Assert.Equal([job], Jobs(endpoint, old.SessionId, First));
    }

    [Fact]
    public void Recovery_keeps_the_new_session_and_its_jobs_recoverable()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "old");
        var caller = Lead(sessions, Second, "new");
        var endpoint = Endpoint(f, sessions);
        Submit(endpoint, old, "old");
        var own = Submit(endpoint, caller, "own");

        Moved(endpoint, ResumeFrom(old.SessionId, Second));
        var listed = Assert.Single(Call(endpoint, IpcProtocol.SessionInfo, old.SessionId, Second).Session!.RecoverableSessions);
        Assert.Equal((caller.SessionId, 1), (listed.SessionId, listed.JobCount));
        Moved(endpoint, ResumeFrom(caller.SessionId, Second));

        Assert.Equal([own], Jobs(endpoint, caller.SessionId, Second));
    }

    [Theory]
    [InlineData("codex", "native-a", Home, false)]
    [InlineData("codex", "native-a", Home, true)]
    [InlineData("claude", "native-b", Home, false)]
    [InlineData("claude", "native-b", Home, true)]
    [InlineData("claude", "native-a", "/other/.claude", false)]
    [InlineData("claude", "native-a", "/other/.claude", true)]
    public void Different_identity_cannot_move_a_session(string kind, string native, string home, bool force)
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "old");
        var wake = new WakeStore(f.Database);
        var target = wake.Register("codex:old", "codex", "old", "", "/tmp");
        sessions.BindWake(old.SessionId, target.Key, target.Generation);
        var team = new ExternalTeam(new ExternalMemberStore(f.Database), wake);
        var ticket = team.CreateTicket(old.SessionId, First, "worker", null).Ticket!;
        Assert.True(team.Send(team.Join(old.SessionId, ticket.Token).Member!.MemberToken, "prior report").Ok);
        var endpoint = Endpoint(f, sessions, wake, team);
        Submit(endpoint, old, "job");
        var caller = Lead(sessions, Second, "new", kind, native, home);
        string[] queries =
        [
            $"SELECT * FROM lead_sessions WHERE session_id='{old.SessionId}'",
            "SELECT * FROM jobs", "SELECT * FROM wake_jobs", "SELECT * FROM external_messages"
        ];
        var before = queries.Select(q => Row(f, q)).ToArray();

        var response = endpoint.Handle(ResumeFrom(old.SessionId, Second, kind: kind, native: native, home: home) with { Force = force });

        Assert.Equal(JobErrors.SessionNotRecoverable, response.Error);
        Assert.Equal(LeadSessionBarrier.DifferentNative,
            sessions.Resume(old.SessionId, Second, "new", kind, native, home, force).Denial?.Reason);
        Assert.Equal(before, queries.Select(q => Row(f, q)));
        Assert.Equal(caller.SessionId, Lead(sessions, Second, "new", kind, native, home).SessionId);
    }

    [Theory]
    [InlineData("codex", "native-a", Home)]
    [InlineData("claude", "native-b", Home)]
    [InlineData("claude", "native-a", "/other/.claude")]
    public void Different_identity_does_not_list_the_session(string kind, string native, string home)
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "old");
        var endpoint = Endpoint(f, sessions);
        Submit(endpoint, old, "job");

        var same = Lead(sessions, Second, "same");
        Assert.Contains(Call(endpoint, IpcProtocol.SessionInfo, same.SessionId, Second).Session!.RecoverableSessions,
            s => s.SessionId == old.SessionId);
        var caller = Lead(sessions, Second, "different", kind, native, home);
        Assert.DoesNotContain(Call(endpoint, IpcProtocol.SessionInfo, caller.SessionId, Second).Session!.RecoverableSessions,
            s => s.SessionId == old.SessionId);
    }

    [Theory]
    [InlineData("malformed", LeadSessionBarrier.Missing)]
    [InlineData("unknown", LeadSessionBarrier.Missing)]
    [InlineData(Second, LeadSessionBarrier.Closed)]
    [InlineData(First, LeadSessionBarrier.Closed)]
    public void Resume_distinguishes_missing_from_closed(string target, LeadSessionBarrier reason)
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        Lead(sessions, Second, "new");
        var id = target switch { "malformed" => "nope", "unknown" => Guid.NewGuid().ToString("D"), _ => Lead(sessions, target, "old").SessionId };
        if (reason == LeadSessionBarrier.Closed) { Assert.True(sessions.Close(id, target)); }

        var response = Endpoint(f, sessions).Handle(ResumeFrom(id, Second));
        TestContext.Current.TestOutputHelper!.WriteLine($"{target}: {response.ErrorDetail}");

        Assert.Equal(reason, sessions.Resume(id, Second, "new", "claude", "native-a", Home).Denial?.Reason);
        Assert.Equal(JobErrors.NotFound, response.Error);
        Assert.NotNull(response.ErrorDetail);
        Assert.Null(response.Recovery);
        var other = Endpoint(f, sessions).Handle(ResumeFrom(reason == LeadSessionBarrier.Missing ? ClosedSession(sessions) : "nope", Second));
        Assert.NotEqual(other.ErrorDetail, response.ErrorDetail);
        if (reason == LeadSessionBarrier.Closed) { Assert.False(sessions.Exists(id, target)); }

        static string ClosedSession(LeadSessionStore sessions)
        {
            var closed = Lead(sessions, Second, "closed").SessionId;
            Assert.True(sessions.Close(closed, Second));
            return closed;
        }
    }

    [Theory]
    [InlineData(IpcProtocol.SessionResume, "native-a", false)]
    [InlineData(IpcProtocol.SessionResume, "native-b", false)]
    [InlineData(IpcProtocol.SessionResume, "native-a", true)]
    [InlineData(IpcProtocol.JobStop, "native-a", false)]
    [InlineData(IpcProtocol.JobStop, "native-b", false)]
    public void Managed_session_in_another_folder_is_refused(string op, string native, bool force)
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "managed-child:job");
        var endpoint = Endpoint(f, sessions);
        var job = Submit(endpoint, old, "job");
        var caller = Lead(sessions, Second, "new", native: native);
        var row = $"SELECT binding_key,workspace FROM lead_sessions WHERE session_id='{old.SessionId}'";
        var before = Row(f, row);

        var resume = op == IpcProtocol.SessionResume;
        var response = endpoint.Handle(resume
            ? ResumeFrom(old.SessionId, Second, native: native) with { Force = force }
            : new IpcRequest { Op = op, JobId = job, LeadSessionId = caller.SessionId, Workspace = Second });
        TestContext.Current.TestOutputHelper!.WriteLine($"managed agent {op}: {response.ErrorDetail}");

        Assert.Equal(LeadSessionBarrier.ManagedAgent, resume
            ? sessions.Resume(old.SessionId, Second, "new", "claude", native, Home, force).Denial?.Reason
            : sessions.ReachJob(job, caller.SessionId, Second, DateTimeOffset.UtcNow).Denial?.Reason);
        Assert.Equal(resume ? JobErrors.SessionNotRecoverable : "owned_by_previous_session", response.Error);
        Assert.Null(response.Recovery);
        Assert.Equal(before, Row(f, row));
    }

    [Fact]
    public void Same_native_session_moves_while_the_old_bridge_is_live()
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database) { OwnerLive = _ => true, BridgeLive = _ => true };
        var old = sessions.Start(First, "old", "claude", "native-a", Home, new BridgeProcessIdentity(1, 1));
        var endpoint = Endpoint(f, sessions);
        Submit(endpoint, old, "job");
        var bridge = new BridgeProcessIdentity(2, 2);

        Moved(endpoint, ResumeFrom(old.SessionId, Second) with { BridgeProcess = bridge });

        Assert.Equal(old.SessionId, sessions.Start(Second, "new", "claude", "native-a", Home, bridge).SessionId);
    }

    [Theory]
    [InlineData(IpcProtocol.SessionResume, false)]
    [InlineData(IpcProtocol.SessionResume, true)]
    [InlineData(IpcProtocol.JobStop, false)]
    public void Managed_caller_cannot_recover_a_session_from_another_folder(string op, bool force)
    {
        using var f = new JobFixture();
        var sessions = new LeadSessionStore(f.Database);
        var old = Lead(sessions, First, "old");
        var endpoint = Endpoint(f, sessions);
        var job = Submit(endpoint, old, "job");
        var caller = Lead(sessions, Second, "managed-child:caller");

        var resume = op == IpcProtocol.SessionResume;
        var response = endpoint.Handle(resume
            ? ResumeFrom(old.SessionId, Second, "managed-child:caller") with { Force = force }
            : new IpcRequest { Op = op, JobId = job, LeadSessionId = caller.SessionId, Workspace = Second });
        TestContext.Current.TestOutputHelper!.WriteLine($"managed caller {op}: {response.ErrorDetail}");

        Assert.Equal(LeadSessionBarrier.ManagedCaller, resume
            ? sessions.Resume(old.SessionId, Second, "managed-child:caller", "claude", "native-a", Home, force).Denial?.Reason
            : sessions.ReachJob(job, caller.SessionId, Second, DateTimeOffset.UtcNow).Denial?.Reason);
        Assert.Null(response.Recovery);
        Assert.Empty(Call(endpoint, IpcProtocol.SessionInfo, caller.SessionId, Second).Session!.RecoverableSessions);
        Assert.True(sessions.Exists(old.SessionId, First));
    }

    static JobsEndpoint Endpoint(JobFixture f, LeadSessionStore sessions, WakeStore? wake = null, ExternalTeam? external = null)
    {
        var accept = f.Accept();
        return new JobsEndpoint(accept, f.Get(), new FollowUpJob(f.Store, JobFixture.Operator, accept), f.List(),
            new StopJob(f.Store, JobFixture.Operator, _ => { }), new DurabilityCheckpoints(null),
            () => { }, wake, jobStore: f.Store, sessions: sessions, external: external);
    }

    static string Submit(JobsEndpoint endpoint, LeadSessionInfo session, string key)
    {
        var result = endpoint.Handle(new IpcRequest
        {
            Op = IpcProtocol.JobSubmit,
            LeadSessionId = session.SessionId,
            Workspace = session.Workspace,
            Backend = "fake",
            IdempotencyKey = key,
            Instruction = "hello"
        });
        Assert.True(result.Ok);
        return result.Job!.JobId;
    }

    static IpcResponse List(JobsEndpoint endpoint, LeadSessionInfo session) => endpoint.Handle(new IpcRequest
    {
        Op = IpcProtocol.JobList,
        LeadSessionId = session.SessionId,
        Workspace = session.Workspace
    });
}
