using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Load;
using AgentTeamForge.Tests.Support;
using Microsoft.Data.Sqlite;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class SchemaTests
{
    const string UndoV37 = UndoV42 + "DROP TABLE prfactory_workspace_removals; DELETE FROM schema_migrations WHERE version=41; ALTER TABLE prfactory_stream_positions DROP COLUMN result_final; DELETE FROM schema_migrations WHERE version=40; ALTER TABLE prfactory_publications DROP COLUMN documents; DELETE FROM schema_migrations WHERE version=39; DROP TABLE prfactory_messages; DELETE FROM schema_migrations WHERE version=38; DROP INDEX events_run; DROP INDEX jobs_parent; DROP INDEX jobs_requested_parent; DROP INDEX native_claude_child; DELETE FROM schema_migrations WHERE version=37; ";

    const string UndoV43 = "DROP TABLE wake_blocked_notices; DELETE FROM schema_migrations WHERE version=43; ";

    const string UndoV42 = UndoV43 + "DROP INDEX IF EXISTS jobs_status; DROP INDEX IF EXISTS jobs_session; DROP INDEX IF EXISTS jobs_fenced; DELETE FROM schema_migrations WHERE version=42; ";

    [Fact]
    public void Version_42_gets_the_blocked_notice_table_and_keeps_all_rows()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        JobDatabase.Create(path, TimeSpan.FromSeconds(1));
        using (var db = LoadDatabase.Open(path))
        {
            LoadDatabase.Execute(db, UndoV43 + """
                INSERT INTO jobs(job_id,principal,team,target_agent,operation,idempotency_key,fingerprint,instruction,options,status,accepted_at,updated_at)
                    VALUES ('j1','p','t','a','submit','k1','f','work','','queued','now','now');
                """);
        }
        var before = LoadDatabase.Content(path);

        JobDatabase.Open(path, TimeSpan.FromSeconds(1));

        using var check = LoadDatabase.Open(path);
        Assert.Equal(43, LoadDatabase.Scalar(check, "SELECT max(version) FROM schema_migrations"));
        Assert.Equal(0, LoadDatabase.Scalar(check, "SELECT count(*) FROM wake_blocked_notices"));
        Assert.Equal(1, LoadDatabase.Scalar(check, "SELECT count(*) FROM jobs"));
    }

    [Fact]
    public void Version_41_gets_the_job_indexes_and_keeps_all_rows()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        JobDatabase.Create(path, TimeSpan.FromSeconds(1));
        using (var db = LoadDatabase.Open(path))
        {
            LoadDatabase.Execute(db, UndoV42 + """
                INSERT INTO jobs(job_id,principal,team,target_agent,operation,idempotency_key,fingerprint,instruction,options,status,accepted_at,updated_at,session_id,session_fenced,result_text)
                    VALUES ('j1','p','t','a','submit','k1','f','räksmörgås','','completed','now','now',NULL,1,'');
                INSERT INTO jobs(job_id,principal,team,target_agent,operation,idempotency_key,fingerprint,instruction,options,status,accepted_at,updated_at,session_id,parent_job_id)
                    VALUES ('j2','p','t','a','submit','k2','f','work','','queued','now','now','s','j1');
                INSERT INTO runs(run_id,job_id,generation,correlation,state,started_at) VALUES ('r1','j1',1,'c','completed','now');
                INSERT INTO events(job_id,run_id,kind,created_at) VALUES ('j1','r1','completed','now'),('j2',NULL,'accepted','now');
                INSERT INTO wake_targets(target_key,generation,kind,address,secret,home,registered_at) VALUES ('w',1,'pi','a','','','now');
                INSERT INTO wake_jobs(job_id,target_key) VALUES ('j1','w');
                INSERT INTO external_teams(team_id,owner_key,created_at) VALUES ('team','owner','now');
                INSERT INTO external_messages(team_id,sender,recipient,text,created_at) VALUES ('team','m','lead','ett','now'),('team','m','lead','två','now');
                INSERT INTO prfactory_teams(server,work_item_id,claimed_json,created_at,updated_at) VALUES ('s','i','{}','now','now');
                INSERT INTO prfactory_workspaces(workspace_key,snapshot) VALUES ('s|i','{}');
                INSERT INTO prfactory_artefact_delivery(server,work_item_id,payload) VALUES ('s','i','document');
                """);
        }
        var before = LoadDatabase.Content(path);

        JobDatabase.Open(path, TimeSpan.FromSeconds(1));
        JobDatabase.Open(path, TimeSpan.FromSeconds(1));

        using var check = LoadDatabase.Open(path);
        Assert.Equal(43, LoadDatabase.Scalar(check, "SELECT max(version) FROM schema_migrations"));
        Assert.Equal(1, LoadDatabase.Scalar(check, "SELECT count(*) FROM schema_migrations WHERE version=42"));
        Assert.Equal(3, LoadDatabase.Scalar(check, "SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN ('jobs_status','jobs_session','jobs_fenced')"));
        Assert.Equal(1, LoadDatabase.Scalar(check, "SELECT partial FROM pragma_index_list('jobs') WHERE name='jobs_fenced'"));
        Assert.Equal(before, LoadDatabase.Content(path, [.. before.Keys]));
    }

    [Fact]
    public void Version_40_adds_the_workspace_removals_table_and_keeps_the_workspaces()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        var database = JobDatabase.Create(path, TimeSpan.FromSeconds(1));
        var id = Guid.NewGuid();
        new PRFactoryTeamStore(database).CreateIfAbsent("server", id, "{}");
        new PRFactoryWorkspaceStore(database).Save(new WorkspaceSnapshot($"server|{id:D}", null, null, null, null, null, null, null, null,
            "/root", "/root/lead", "/root/documents", false, []));
        new PRFactoryPublicationStore(database).SaveIntent(new("publication", "server", id, id, "machine", "job", "repository",
            $"server|{id:D}", "/root/lead", "remote", "internal", "publish", "base", "head", null));
        string Rows()
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT (SELECT group_concat(work_item_id||state||updated_at) FROM prfactory_teams)
                    ||(SELECT group_concat(workspace_key||snapshot) FROM prfactory_workspaces)
                    ||(SELECT group_concat(publication_id||intent) FROM prfactory_publications)
                """;
            return (string)command.ExecuteScalar()!;
        }
        var before = Rows();
        using (var connection = database.OpenConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = UndoV42 + "DROP TABLE prfactory_workspace_removals; DELETE FROM schema_migrations WHERE version=41;";
            command.ExecuteNonQuery();
        }

        JobDatabase.Open(path, TimeSpan.FromSeconds(1));
        var upgraded = JobDatabase.Open(path, TimeSpan.FromSeconds(1));

        using var check = upgraded.OpenConnection();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT (SELECT max(version) FROM schema_migrations)||'|'||(SELECT count(*) FROM prfactory_workspace_removals)";
        Assert.Equal("43|0", query.ExecuteScalar());
        Assert.Equal(before, Rows());
    }

    [Fact]
    public void Version_17_connector_rows_survive_wave_two_upgrade()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        var database = JobDatabase.Create(path, TimeSpan.FromSeconds(1));
        var teams = new PRFactoryTeamStore(database);
        var id = Guid.NewGuid();
        teams.CreateIfAbsent("server", id, "{\"prompt\":\"kept\"}", Guid.NewGuid());
        teams.SetAcceptance("server", id, "accepted");
        teams.FreezeArtefacts("server", id, "{\"artefacts\":[]}", null);
        var before = teams.Get("server", id);
        using (var connection = database.OpenConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = UndoV37 + """
                DROP INDEX events_job_seq;
                ALTER TABLE jobs DROP COLUMN worktree_common_dir;
                DELETE FROM schema_migrations WHERE version=36;
                ALTER TABLE jobs DROP COLUMN requested_parent_job_id;
                DELETE FROM schema_migrations WHERE version=35;
                ALTER TABLE lead_sessions DROP COLUMN bridge_pid_namespace;
                DELETE FROM schema_migrations WHERE version=34;
                ALTER TABLE lead_sessions DROP COLUMN bridge_pid;
                ALTER TABLE lead_sessions DROP COLUMN bridge_start_token;
                DELETE FROM schema_migrations WHERE version=33;
                ALTER TABLE jobs DROP COLUMN archived_at;
                DELETE FROM schema_migrations WHERE version=32;
                DELETE FROM schema_migrations WHERE version=31;
                ALTER TABLE lead_sessions DROP COLUMN native_kind;
                ALTER TABLE lead_sessions DROP COLUMN native_session_id;
                ALTER TABLE lead_sessions DROP COLUMN native_home;
                DELETE FROM schema_migrations WHERE version=30;
                ALTER TABLE lead_sessions DROP COLUMN display_name;
                DELETE FROM schema_migrations WHERE version=29;
                DROP TABLE prfactory_multi_refresh;
                DROP TABLE prfactory_repository_sets;
                DELETE FROM schema_migrations WHERE version=28;
                DROP TABLE prfactory_wip_releases;
                DROP TABLE prfactory_wip;
                DROP TABLE prfactory_base_refresh;
                DELETE FROM schema_migrations WHERE version=27;
                DROP TABLE native_claude_attempts;
                DELETE FROM schema_migrations WHERE version=26;
                DROP TABLE native_codex_attempts;
                DELETE FROM schema_migrations WHERE version=25;
                DROP TABLE wake_park_acks;
                DELETE FROM schema_migrations WHERE version=24;
                DROP TABLE prfactory_attachments;
                DROP TABLE prfactory_attachment_batches;
                DELETE FROM schema_migrations WHERE version=23;
                DROP TABLE prfactory_human_stream;
                DROP TABLE human_waits;
                DROP TABLE prfactory_publications;
                DROP TABLE account_admission_reservations;
                DROP TABLE account_parks;
                DROP TABLE account_windows;
                DROP TABLE prfactory_workspace_integrations;
                DROP TABLE prfactory_workspaces;
                DROP TABLE prfactory_authority;
                DELETE FROM schema_migrations WHERE version>17;
                """;
            command.ExecuteNonQuery();
        }
        var upgraded = JobDatabase.Open(path, TimeSpan.FromSeconds(1));
        var recovered = new PRFactoryTeamStore(upgraded);
        Assert.Equal(before, recovered.Get("server", id));
        Assert.Equal("{\"artefacts\":[]}", recovered.ArtefactDelivery("server", id)!.Payload);
        using var check = upgraded.OpenConnection();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT max(version) FROM schema_migrations";
        Assert.Equal((long)AgentTeamForge.DAL.Migrations.Schema.CurrentVersion, query.ExecuteScalar());
        query.CommandText = "PRAGMA foreign_key_check";
        using var violations = query.ExecuteReader();
        Assert.False(violations.Read());
    }

    [Fact]
    public void Version_32_adds_a_nullable_archive_mark_and_keeps_existing_jobs_visible()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        var database = JobDatabase.Create(path, TimeSpan.FromSeconds(1));
        using (var connection = database.OpenConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = UndoV37 + "ALTER TABLE jobs DROP COLUMN worktree_common_dir; DELETE FROM schema_migrations WHERE version=36; ALTER TABLE jobs DROP COLUMN requested_parent_job_id; DELETE FROM schema_migrations WHERE version=35; ALTER TABLE lead_sessions DROP COLUMN bridge_pid_namespace; DELETE FROM schema_migrations WHERE version=34; ALTER TABLE lead_sessions DROP COLUMN bridge_pid; ALTER TABLE lead_sessions DROP COLUMN bridge_start_token; DELETE FROM schema_migrations WHERE version=33; ALTER TABLE jobs DROP COLUMN archived_at; DELETE FROM schema_migrations WHERE version=32;";
            command.ExecuteNonQuery();
        }
        var upgraded = JobDatabase.Open(path, TimeSpan.FromSeconds(1));
        using var check = upgraded.OpenConnection();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT max(version) FROM schema_migrations";
        Assert.Equal((long)AgentTeamForge.DAL.Migrations.Schema.CurrentVersion, query.ExecuteScalar());
        query.CommandText = "SELECT type, \"notnull\" FROM pragma_table_info('jobs') WHERE name='archived_at'";
        using var column = query.ExecuteReader();
        Assert.True(column.Read());
        Assert.Equal(("TEXT", 0L), (column.GetString(0), column.GetInt64(1)));
    }

    [Fact]
    public void Version_32_backup_copy_upgrades_through_bridge_and_queue_migrations_without_changing_source()
    {
        using var fixture = new JobFixture();
        using var copyDir = new TempStateDir();
        var root = fixture.Submit("upgrade-root");
        var claim = fixture.Store.BeginNextAttempt()!;
        var run = new RunRef(root.JobId, claim.RunId, claim.Generation, claim.Correlation);
        fixture.Store.RecordSession(run, "upgrade-session");
        fixture.Store.Complete(run, "preserved result");
        var child = new FollowUpJob(fixture.Store, JobFixture.Operator, fixture.Accept())
            .Execute(new FollowUpRequest(root.JobId, "queued child", "upgrade-child") { Defer = true }).Job!;
        // Build a private v32 fixture, then upgrade only its SQLite backup copy.
        using (var source = fixture.Database.OpenConnection())
        using (var downgrade = source.CreateCommand())
        {
            downgrade.CommandText = UndoV37 + """
                ALTER TABLE jobs DROP COLUMN worktree_common_dir;
                DELETE FROM schema_migrations WHERE version=36;
                ALTER TABLE jobs DROP COLUMN requested_parent_job_id;
                DELETE FROM schema_migrations WHERE version=35;
                ALTER TABLE lead_sessions DROP COLUMN bridge_pid_namespace;
                DELETE FROM schema_migrations WHERE version=34;
                ALTER TABLE lead_sessions DROP COLUMN bridge_pid;
                ALTER TABLE lead_sessions DROP COLUMN bridge_start_token;
                DELETE FROM schema_migrations WHERE version=33;
                """;
            downgrade.ExecuteNonQuery();
        }
        var copy = copyDir.File("upgrade-copy.db");
        JobDatabase.Backup(fixture.DatabasePath, copy, TimeSpan.FromSeconds(1));
        var upgraded = JobDatabase.Open(copy, TimeSpan.FromSeconds(1));
        var recovered = new JobStore(upgraded, DurabilityCheckpoints.None);
        Assert.Equal("preserved result", recovered.GetJob(root.JobId)!.ResultText);
        Assert.Equal(JobStatus.Queued, recovered.GetJob(child.JobId)!.Status);
        using (var check = upgraded.OpenConnection())
        using (var query = check.CreateCommand())
        {
            query.CommandText = "SELECT max(version) FROM schema_migrations";
            Assert.Equal((long)AgentTeamForge.DAL.Migrations.Schema.CurrentVersion, query.ExecuteScalar());
            query.CommandText = "SELECT requested_parent_job_id FROM jobs WHERE job_id=$id";
            query.Parameters.AddWithValue("$id", child.JobId);
            Assert.Equal(root.JobId, query.ExecuteScalar());
            query.CommandText = "SELECT bridge_pid,bridge_start_token,bridge_pid_namespace FROM lead_sessions LIMIT 1";
            using (var bridgeColumns = query.ExecuteReader()) { Assert.Equal(3, bridgeColumns.FieldCount); }
            query.CommandText = "PRAGMA foreign_key_check";
            using var violations = query.ExecuteReader();
            Assert.False(violations.Read());
        }
        using var unchanged = fixture.Database.OpenConnection();
        using var original = unchanged.CreateCommand();
        original.CommandText = "SELECT max(version) FROM schema_migrations";
        Assert.Equal(32L, original.ExecuteScalar());
        original.CommandText = "SELECT count(*) FROM pragma_table_info('jobs') WHERE name='requested_parent_job_id'";
        Assert.Equal(0L, original.ExecuteScalar());
    }

    [Fact]
    public void Newer_schema_is_refused_and_left_unchanged()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        JobDatabase.Create(path, TimeSpan.FromSeconds(1));
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO schema_migrations(version, applied_at) VALUES (99, 'future')";
            command.ExecuteNonQuery();
        }

        var before = File.ReadAllBytes(path);
        var ex = Assert.Throws<StorageException>(() => JobDatabase.Open(path, TimeSpan.FromSeconds(1)));

        Assert.Equal(StorageFailure.SchemaTooNew, ex.Failure);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Version_1_database_is_migrated_keeping_its_jobs()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = AgentTeamForge.DAL.Migrations.Schema.V1 + """
                INSERT INTO schema_migrations(version, applied_at) VALUES (1, 'v1');
                INSERT INTO jobs(job_id, principal, team, target_agent, operation, idempotency_key, fingerprint,
                                 instruction, options, status, result_text, accepted_at, updated_at)
                VALUES ('job_old', 'local-operator', 'spike-team', 'fake-agent', 'job_submit', 'k', 'fp',
                        'hi', 'behavior=complete;hold=0', 'completed', 'kept', 'a', 'a');
                INSERT INTO runs(run_id, job_id, generation, correlation, state, started_at, finished_at)
                VALUES ('run_old', 'job_old', 1, 'corr_old', 'completed', 'a', 'a');
                INSERT INTO events(job_id, run_id, kind, created_at)
                VALUES ('job_old', 'run_old', 'completed', 'a');
                """;
            command.ExecuteNonQuery();
        }

        var store = new JobStore(JobDatabase.Open(path, TimeSpan.FromSeconds(1)), DurabilityCheckpoints.None);

        var job = store.GetJob("job_old")!;
        Assert.Equal(("kept", "fake", null, null), (job.ResultText, job.Backend, job.SessionId, job.ParentJobId));
        Assert.Equal("completed", Assert.Single(store.GetRuns("job_old")).State);
        using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        check.Open();
        using var version = check.CreateCommand();
        version.CommandText = "SELECT max(version) FROM schema_migrations";
        Assert.Equal((long)AgentTeamForge.DAL.Migrations.Schema.CurrentVersion, (long)version.ExecuteScalar()!);
        version.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='events_job_seq'";
        Assert.Equal(1L, (long)version.ExecuteScalar()!);
        version.CommandText = "PRAGMA foreign_key_check";
        using var violations = version.ExecuteReader();
        Assert.False(violations.Read());
    }

    [Fact]
    public void Version_3_database_rebuild_keeps_runs_and_wake_rows_and_allows_cancelled()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = AgentTeamForge.DAL.Migrations.Schema.V1 + AgentTeamForge.DAL.Migrations.Schema.V2 + AgentTeamForge.DAL.Migrations.Schema.V3 + """
                INSERT INTO schema_migrations(version, applied_at) VALUES (3, 'v3');
                INSERT INTO jobs(job_id, principal, team, target_agent, operation, idempotency_key, fingerprint,
                                 instruction, options, status, accepted_at, updated_at, session_id)
                VALUES ('job_old', 'local-operator', 'spike-team', 'fake-agent', 'job_submit', 'k', 'fp',
                        'hi', 'behavior=complete;hold=0', 'running', 'a', 'a', 's1');
                INSERT INTO runs(run_id, job_id, generation, correlation, state, started_at)
                VALUES ('run_old', 'job_old', 1, 'corr_old', 'started', 'a');
                INSERT INTO wake_targets(target_key, generation, kind, address, secret, home, registered_at)
                VALUES ('t', 1, 'codex', 'a', '', '/tmp', 'a');
                INSERT INTO wake_jobs(job_id, target_key) VALUES ('job_old', 't');
                """;
            command.ExecuteNonQuery();
        }

        var store = new JobStore(JobDatabase.Open(path, TimeSpan.FromSeconds(1)), DurabilityCheckpoints.None);
        Assert.Equal(JobStatus.Cancelled, store.Cancel("job_old", "local-operator", "spike-team").Job!.Status);
        Assert.Equal(JobStatus.Cancelled, Assert.Single(store.GetRuns("job_old")).State);

        using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        check.Open();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT count(*) FROM wake_jobs WHERE job_id='job_old'";
        Assert.Equal(1L, (long)query.ExecuteScalar()!);
        query.CommandText = "PRAGMA foreign_key_check";
        using var violations = query.ExecuteReader();
        Assert.False(violations.Read());
    }

    [Fact]
    public void Version_5_database_migrates_to_6_without_losing_jobs_or_runs()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        var database = JobDatabase.Create(path, TimeSpan.FromSeconds(1));
        var store = new JobStore(database, DurabilityCheckpoints.None);
        var accepted = store.AcceptOrGet(new NewJob("principal", "team", "agent", "job_submit", "key", "original-fingerprint", "instruction", "options"), 10);
        if (accepted is not Accepted acceptedCase)
        {
            throw new InvalidOperationException("expected acceptance");
        }
        var jobId = acceptedCase.Job.JobId;
        var claim = store.BeginNextAttempt()!;
        Assert.True(store.Complete(new RunRef(jobId, claim.RunId, claim.Generation, claim.Correlation), "kept"));

        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = UndoV37 + """
                DROP INDEX events_job_seq;
                ALTER TABLE jobs DROP COLUMN worktree_common_dir;
                DELETE FROM schema_migrations WHERE version=36;
                ALTER TABLE jobs DROP COLUMN requested_parent_job_id;
                DELETE FROM schema_migrations WHERE version=35;
                ALTER TABLE lead_sessions DROP COLUMN bridge_pid_namespace;
                DELETE FROM schema_migrations WHERE version=34;
                ALTER TABLE lead_sessions DROP COLUMN bridge_pid;
                ALTER TABLE lead_sessions DROP COLUMN bridge_start_token;
                DELETE FROM schema_migrations WHERE version=33;
                ALTER TABLE jobs DROP COLUMN archived_at;
                DELETE FROM schema_migrations WHERE version=32;
                DELETE FROM schema_migrations WHERE version=31;
                ALTER TABLE lead_sessions DROP COLUMN native_kind;
                ALTER TABLE lead_sessions DROP COLUMN native_session_id;
                ALTER TABLE lead_sessions DROP COLUMN native_home;
                DELETE FROM schema_migrations WHERE version=30;
                ALTER TABLE lead_sessions DROP COLUMN display_name;
                DELETE FROM schema_migrations WHERE version=29;
                DROP TABLE prfactory_multi_refresh;
                DROP TABLE prfactory_repository_sets;
                DELETE FROM schema_migrations WHERE version=28;
                DROP TABLE prfactory_wip_releases;
                DROP TABLE prfactory_wip;
                DROP TABLE prfactory_base_refresh;
                DELETE FROM schema_migrations WHERE version=27;
                DROP TABLE native_claude_attempts;
                DELETE FROM schema_migrations WHERE version=26;
                DROP TABLE native_codex_attempts;
                DELETE FROM schema_migrations WHERE version=25;
                DROP TABLE wake_park_acks;
                DELETE FROM schema_migrations WHERE version=24;
                DROP TABLE prfactory_attachments;
                DROP TABLE prfactory_attachment_batches;
                DELETE FROM schema_migrations WHERE version=23;
                DROP TABLE prfactory_human_stream;
                DROP INDEX human_waits_open_member;
                DROP TABLE human_waits;
                DELETE FROM schema_migrations WHERE version=22;
                DROP TABLE prfactory_publications;
                DELETE FROM schema_migrations WHERE version=21;
                DROP TABLE account_admission_reservations;
                DROP INDEX account_parks_due;
                DROP TABLE account_parks;
                DROP TABLE account_windows;
                DELETE FROM schema_migrations WHERE version=20;
                DROP TABLE prfactory_workspace_integrations;
                DROP TABLE prfactory_workspaces;
                DELETE FROM schema_migrations WHERE version=19;
                DROP TABLE prfactory_authority;
                DELETE FROM schema_migrations WHERE version=18;
                DROP TABLE prfactory_artefact_delivery;
                DELETE FROM schema_migrations WHERE version=17;
                DROP TABLE prfactory_pending_commands;
                DROP TABLE prfactory_stream_positions;
                DROP TABLE prfactory_killed_members;
                DELETE FROM schema_migrations WHERE version=16;
                ALTER TABLE wake_targets DROP COLUMN active;
                DELETE FROM schema_migrations WHERE version=15;
                ALTER TABLE runs DROP COLUMN ready_at;
                ALTER TABLE runs DROP COLUMN submitted_at;
                ALTER TABLE runs DROP COLUMN acknowledged_at;
                DELETE FROM schema_migrations WHERE version=14;
                ALTER TABLE jobs DROP COLUMN session_fenced;
                DELETE FROM schema_migrations WHERE version=13;
                DELETE FROM schema_migrations WHERE version=12;
                DROP TABLE external_sender_cursors;
                DROP INDEX external_messages_sender_position;
                ALTER TABLE external_messages DROP COLUMN sender_seq;
                DELETE FROM schema_migrations WHERE version=11;
                DROP TABLE prfactory_command_receipts;
                DROP TABLE external_delivery_keys;
                DROP TABLE prfactory_external;
                DELETE FROM schema_migrations WHERE version=10;
                DROP TABLE external_messages;
                DROP TABLE external_members;
                DROP TABLE external_teams;
                ALTER TABLE wake_targets DROP COLUMN external_notified_seq;
                ALTER TABLE wake_targets DROP COLUMN last_external_success;
                ALTER TABLE lead_sessions DROP COLUMN closed_at;
                DELETE FROM schema_migrations WHERE version=9;
                DROP TABLE prfactory_members;
                DROP TABLE prfactory_teams;
                DELETE FROM schema_migrations WHERE version=8;
                DROP INDEX jobs_lead_session;
                ALTER TABLE jobs DROP COLUMN lead_session_id;
                DROP TABLE lead_sessions;
                DELETE FROM schema_migrations WHERE version=7;
                ALTER TABLE jobs DROP COLUMN queue_deadline;
                ALTER TABLE jobs DROP COLUMN timeout_s;
                DELETE FROM schema_migrations WHERE version=6;
                """;
            command.ExecuteNonQuery();
        }

        var migrated = new JobStore(JobDatabase.Open(path, TimeSpan.FromSeconds(1)), DurabilityCheckpoints.None);
        Assert.Equal((JobStatus.Completed, "kept", null),
            (migrated.GetJob(jobId)!.Status, migrated.GetJob(jobId)!.ResultText, migrated.GetJob(jobId)!.TimeoutSeconds));
        Assert.Equal("completed", Assert.Single(migrated.GetRuns(jobId)).State);
        Assert.True(migrated.AcceptOrGet(new NewJob("principal", "team", "agent", "job_submit", "key", "original-fingerprint", "instruction", "options"), 10) is Existing);
        using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        check.Open();
        using var query = check.CreateCommand();
        query.CommandText = "PRAGMA foreign_key_check";
        using var violations = query.ExecuteReader();
        Assert.False(violations.Read());
    }

    [Fact]
    public void Version_10_external_messages_gain_stable_sender_positions_and_cursor()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");
        JobDatabase.Create(path, TimeSpan.FromSeconds(1));
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = UndoV37 + """
                DROP INDEX events_job_seq;
                ALTER TABLE jobs DROP COLUMN worktree_common_dir;
                DELETE FROM schema_migrations WHERE version=36;
                ALTER TABLE jobs DROP COLUMN requested_parent_job_id;
                DELETE FROM schema_migrations WHERE version=35;
                ALTER TABLE lead_sessions DROP COLUMN bridge_pid_namespace;
                DELETE FROM schema_migrations WHERE version=34;
                ALTER TABLE lead_sessions DROP COLUMN bridge_pid;
                ALTER TABLE lead_sessions DROP COLUMN bridge_start_token;
                DELETE FROM schema_migrations WHERE version=33;
                ALTER TABLE jobs DROP COLUMN archived_at;
                DELETE FROM schema_migrations WHERE version=32;
                DELETE FROM schema_migrations WHERE version=31;
                ALTER TABLE lead_sessions DROP COLUMN native_kind;
                ALTER TABLE lead_sessions DROP COLUMN native_session_id;
                ALTER TABLE lead_sessions DROP COLUMN native_home;
                DELETE FROM schema_migrations WHERE version=30;
                ALTER TABLE lead_sessions DROP COLUMN display_name;
                DELETE FROM schema_migrations WHERE version=29;
                DROP TABLE prfactory_multi_refresh;
                DROP TABLE prfactory_repository_sets;
                DELETE FROM schema_migrations WHERE version=28;
                DROP TABLE prfactory_wip_releases;
                DROP TABLE prfactory_wip;
                DROP TABLE prfactory_base_refresh;
                DELETE FROM schema_migrations WHERE version=27;
                DROP TABLE native_claude_attempts;
                DELETE FROM schema_migrations WHERE version=26;
                DROP TABLE native_codex_attempts;
                DELETE FROM schema_migrations WHERE version=25;
                DROP TABLE wake_park_acks;
                DELETE FROM schema_migrations WHERE version=24;
                DROP TABLE prfactory_attachments;
                DROP TABLE prfactory_attachment_batches;
                DELETE FROM schema_migrations WHERE version=23;
                DROP TABLE prfactory_human_stream;
                DROP INDEX human_waits_open_member;
                DROP TABLE human_waits;
                DELETE FROM schema_migrations WHERE version=22;
                DROP TABLE prfactory_publications;
                DELETE FROM schema_migrations WHERE version=21;
                DROP TABLE account_admission_reservations;
                DROP INDEX account_parks_due;
                DROP TABLE account_parks;
                DROP TABLE account_windows;
                DELETE FROM schema_migrations WHERE version=20;
                DROP TABLE prfactory_workspace_integrations;
                DROP TABLE prfactory_workspaces;
                DELETE FROM schema_migrations WHERE version=19;
                DROP TABLE prfactory_authority;
                DELETE FROM schema_migrations WHERE version=18;
                DROP TABLE prfactory_artefact_delivery;
                DELETE FROM schema_migrations WHERE version=17;
                DROP TABLE prfactory_pending_commands;
                DROP TABLE prfactory_stream_positions;
                DROP TABLE prfactory_killed_members;
                DELETE FROM schema_migrations WHERE version=16;
                ALTER TABLE wake_targets DROP COLUMN active;
                DELETE FROM schema_migrations WHERE version=15;
                ALTER TABLE runs DROP COLUMN ready_at;
                ALTER TABLE runs DROP COLUMN submitted_at;
                ALTER TABLE runs DROP COLUMN acknowledged_at;
                DELETE FROM schema_migrations WHERE version=14;
                ALTER TABLE jobs DROP COLUMN session_fenced;
                DELETE FROM schema_migrations WHERE version=13;
                ALTER TABLE prfactory_teams DROP COLUMN acceptance_state;
                ALTER TABLE prfactory_teams DROP COLUMN atf_job_id;
                ALTER TABLE prfactory_teams DROP COLUMN machine_id;
                DELETE FROM schema_migrations WHERE version=12;
                DROP TABLE external_sender_cursors;
                DROP INDEX external_messages_sender_position;
                ALTER TABLE external_messages DROP COLUMN sender_seq;
                DELETE FROM schema_migrations WHERE version=11;
                INSERT INTO external_teams(team_id,owner_key,created_at) VALUES ('team','owner','old');
                INSERT INTO external_messages(team_id,sender,recipient,text,created_at,read_at)
                VALUES ('team','agent','lead','one','old','old'),
                       ('team','agent','lead','two','old',NULL);
                """;
            command.ExecuteNonQuery();
        }

        JobDatabase.Open(path, TimeSpan.FromSeconds(1));
        using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        check.Open();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT group_concat(sender_seq, ',') FROM (SELECT sender_seq FROM external_messages ORDER BY seq)";
        Assert.Equal("1,2", query.ExecuteScalar());
        query.CommandText = "SELECT high_water || ',' || cursor FROM external_sender_cursors WHERE team_id='team' AND recipient='lead' AND sender='agent'";
        Assert.Equal("2,1", query.ExecuteScalar());
    }

    [Fact]
    public void Missing_database_is_an_error_not_new_empty_state()
    {
        using var dir = new TempStateDir();
        var path = dir.File("jobs.db");

        Assert.Throws<StorageException>(() => JobDatabase.Open(path, TimeSpan.FromSeconds(1)));
        Assert.False(File.Exists(path));
    }
}
