using AgentTeamForge.DAL.Sqlite;
using Microsoft.Data.Sqlite;

namespace AgentTeamForge.DAL.Features.Jobs;

/// <summary>
/// Atomic job persistence. Every write operation is one BEGIN IMMEDIATE
/// transaction containing its lookups, checks and writes; nothing opts into
/// deferred mode and no transaction handle leaves this class.
/// </summary>
public sealed class JobStore(JobDatabase database, DurabilityCheckpoints checkpoints)
{
    public (string SessionId, string Workspace, string BindingKey)? LeadForJob(string jobId)
    {
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT s.session_id,s.workspace,s.binding_key FROM jobs j JOIN lead_sessions s ON s.session_id=j.lead_session_id WHERE j.job_id=$id AND s.closed_at IS NULL";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
    }

    const string JobColumns = """
        j.job_id, j.principal, j.team, j.target_agent, j.idempotency_key, j.instruction, j.options,
        j.status, j.reason_code, j.result_text,
        (SELECT count(*) FROM runs r WHERE r.job_id = j.job_id),
        j.backend, j.cwd, j.parent_job_id, j.session_id, j.worktree_path, j.worktree_branch, j.worktree_base, j.timeout_s,
        (SELECT coalesce(max(e.seq),0) FROM events e WHERE e.job_id=j.job_id), j.worktree_common_dir
        """;

    // CROSS JOIN fixes the join order: the planner otherwise builds a temporary index over all jobs on each call.
    internal const string SessionPeers = """
        WITH RECURSIVE ancestors(id,parent) AS (
            SELECT job_id,parent_job_id FROM jobs WHERE job_id=$id
            UNION SELECT j.job_id,j.parent_job_id FROM ancestors a CROSS JOIN jobs j ON j.job_id=a.parent
                WHERE j.backend=(SELECT backend FROM jobs WHERE job_id=$id)),
        peers(id) AS (
            SELECT id FROM ancestors
            UNION SELECT j.job_id FROM ancestors a CROSS JOIN jobs j ON j.session_id=(SELECT session_id FROM jobs WHERE job_id=a.id)
                AND j.backend=(SELECT backend FROM jobs WHERE job_id=$id)
            UNION SELECT j.job_id FROM peers p CROSS JOIN jobs j ON j.parent_job_id=p.id
                WHERE j.backend=(SELECT backend FROM jobs WHERE job_id=$id))
        SELECT id FROM peers
        """;

    // The SQL of the queries that run on a timer or a poll is internal, so a test can read their query plans.
    internal const string SessionFencedSql = $"SELECT count(*) FROM jobs WHERE session_fenced=1 AND job_id IN ({SessionPeers})";

    internal const string RunningPeerCountSql = $"SELECT count(*) FROM jobs WHERE status='running' AND job_id IN ({SessionPeers})";

    internal const string ExpiredQueuedSql = "SELECT job_id FROM jobs WHERE status='queued' AND queue_deadline IS NOT NULL AND queue_deadline <= $now";

    /// <summary>The queued native follow-ups of one backend, told apart by their option.</summary>
    internal static string NativeCandidatesSql(string option) =>
        $"SELECT {JobColumns} FROM jobs j JOIN dispatch_intents i ON i.job_id=j.job_id WHERE i.state='unattempted' AND j.status='queued' AND (j.queue_deadline IS NULL OR j.queue_deadline>$now) AND instr(j.options,';{option}=1')>0 ORDER BY i.created_at,i.rowid";

    /// <summary>An earlier ordinary resume or native turn of the same session.</summary>
    internal const string EarlierTurnSql = """
        SELECT count(*) FROM jobs k LEFT JOIN jobs q ON q.job_id=k.parent_job_id
        WHERE k.job_id<>$id AND k.status IN ('queued','running')
          AND (k.session_id=$session OR q.session_id=$session)
          AND k.rowid < (SELECT rowid FROM jobs WHERE job_id=$id)
        """;

    /// <summary><paramref name="settling"/> names the parameters of the jobs whose turns the dispatcher still owns.</summary>
    internal static string ClaimCandidatesSql(IReadOnlyList<string> settling) => $"""
        SELECT i.job_id, p.job_id, p.status, p.session_id, j.options
        FROM dispatch_intents i JOIN jobs j ON j.job_id = i.job_id
        LEFT JOIN jobs p ON p.job_id = j.parent_job_id
        WHERE i.state='unattempted' AND j.status='queued'
          AND NOT EXISTS (SELECT 1 FROM jobs p WHERE p.job_id=j.parent_job_id AND p.status='queued')
          AND NOT EXISTS (SELECT 1 FROM jobs p JOIN native_codex_attempts n ON n.thread_id=p.session_id
              WHERE p.job_id=j.parent_job_id AND n.state IN ('sent','received'))
          AND NOT EXISTS (SELECT 1 FROM jobs p JOIN native_claude_attempts n ON n.session_id=p.session_id
              WHERE p.job_id=j.parent_job_id AND n.state IN ('posting','posted','received'))
          AND (j.queue_deadline IS NULL OR j.queue_deadline > $now) AND NOT EXISTS (
            SELECT 1 FROM jobs p CROSS JOIN jobs k
            WHERE p.job_id = j.parent_job_id
              -- The jobs that can hold a session, found through the indexes and not through a read of every job.
              AND k.job_id IN (SELECT job_id FROM jobs WHERE status='running'
                  UNION ALL SELECT job_id FROM jobs WHERE session_fenced=1{(settling.Count == 0 ? "" :
                      " UNION ALL SELECT job_id FROM jobs WHERE job_id IN (" + string.Join(",", settling) + ")")})
              AND k.backend=p.backend AND (k.job_id = p.job_id OR k.session_id = p.session_id OR EXISTS (
                  SELECT 1 FROM jobs q WHERE q.job_id = k.parent_job_id AND q.session_id = p.session_id)))
        ORDER BY i.created_at, i.rowid
        """;

    /// <summary>The turns of one session that run, hold the session or wait; the running ones first.</summary>
    internal const string QueuePlaceSql = $"""
        SELECT j.job_id, j.status, j.parent_job_id
        FROM jobs j JOIN dispatch_intents i ON i.job_id=j.job_id
        WHERE j.job_id IN ({SessionPeers})
          AND (j.status IN ('queued','running') OR (j.status='needs_reconciliation' AND j.session_fenced=1))
        ORDER BY j.status='queued', i.created_at, i.rowid
        """;

    /// <summary>Null: no turn of the same agent is in front of the job, or the job is not queued.</summary>
    public QueuePlace? ReadQueuePlace(string jobId)
    {
        try
        {
            return Read(connection => ReadQueuePlace(connection, null, jobId));
        }
        catch (StorageException)
        {
            return QueuePlace.Unknown;
        }
    }

    // A failed read returns Unknown and does not throw: it must not cancel an acceptance in the same transaction.
    QueuePlace? ReadQueuePlace(SqliteConnection connection, SqliteTransaction? tx, string jobId)
    {
        var inFront = new List<string>();
        var queued = new List<(string JobId, string? Parent)>();
        try
        {
            checkpoints.Hit(DurabilityCheckpoints.QueuePlaceRead);
            using var command = Command(connection, tx, QueuePlaceSql, ("$id", jobId));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetString(1) == JobStatus.Queued) { queued.Add((reader.GetString(0), NullableText(reader, 2))); }
                else { inFront.Add(reader.GetString(0)); }
            }
        }
        catch (SqliteException)
        {
            return QueuePlace.Unknown;
        }

        if (!queued.Exists(turn => turn.JobId == jobId))
        {
            return null;
        }

        // The dispatcher's rule: the oldest queued turn whose parent does not wait runs next.
        while (true)
        {
            var next = queued.FindIndex(turn => !queued.Exists(parent => parent.JobId == turn.Parent));
            if (next < 0)
            {
                return QueuePlace.Unknown;
            }
            if (queued[next].JobId == jobId)
            {
                return inFront.Count == 0 ? null : new QueuePlace(inFront.Count, inFront[^1]);
            }
            inFront.Add(queued[next].JobId);
            queued.RemoveAt(next);
        }
    }

    static bool SessionFenced(SqliteConnection connection, SqliteTransaction? tx, string jobId) =>
        Scalar(connection, tx, SessionFencedSql, ("$id", jobId)) > 0;

    public IReadOnlyList<string> GetSessionJobs(string jobId) => Read(connection =>
    {
        using var command = Command(connection, null, SessionPeers, ("$id", jobId));
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) { ids.Add(reader.GetString(0)); }
        return (IReadOnlyList<string>)ids;
    });

    /// <summary>A job read while needs_reconciliation that later settles or reattaches must wake its lead again.</summary>
    static void RearmWake(SqliteConnection connection, SqliteTransaction tx, string jobId) =>
        Execute(connection, tx, "UPDATE wake_jobs SET read_at=NULL WHERE job_id=$id AND read_at IS NOT NULL AND EXISTS (SELECT 1 FROM jobs WHERE job_id=$id AND status='needs_reconciliation')",
            ("$id", jobId));

    /// <summary>The first session peer holding the fence, so a refusal can name the job to stop.</summary>
    public (string JobId, string Status, string? ReasonCode)? FencingPeer(string jobId) => Read(connection =>
    {
        using var command = Command(connection, null,
            $"SELECT job_id,status,reason_code FROM jobs WHERE session_fenced=1 AND job_id IN ({SessionPeers}) ORDER BY job_id LIMIT 1", ("$id", jobId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1), NullableText(reader, 2)) : ((string, string, string?)?)null;
    });

    public bool IsSessionFenced(string jobId) => Read(connection => SessionFenced(connection, null, jobId));

    static NativeInterruptIntent? NativeInterrupt(SqliteConnection connection, SqliteTransaction? tx, string jobId)
    {
        using var command = Command(connection, tx, """
            SELECT r.run_id,r.correlation,e.kind,e.created_at,
                (SELECT kind FROM events p WHERE p.run_id=r.run_id AND p.kind IN
                    ('native_interrupt_requested','native_turn_interrupt_requested','native_interrupt_dispatching','native_interrupt_sent') ORDER BY p.seq DESC LIMIT 1)
            FROM runs r JOIN events e ON e.run_id=r.run_id
            WHERE r.job_id=$id AND e.kind IN ('native_interrupt_requested','native_turn_interrupt_requested')
                AND NOT EXISTS (SELECT 1 FROM events d WHERE d.run_id=r.run_id AND d.seq>e.seq
                    AND d.kind IN ('native_interrupt_resolved','native_interrupt_released','native_interrupt_closed'))
            ORDER BY e.seq DESC LIMIT 1
            """, ("$id", jobId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1), reader.GetString(2) == "native_turn_interrupt_requested",
            DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture), reader.IsDBNull(4) ? "native_turn_interrupt_requested" : reader.GetString(4)) : null;
    }

    public NativeInterruptIntent? PendingNativeInterrupt(string jobId) => Read(connection => NativeInterrupt(connection, null, jobId));

    public bool NativeInterruptResolved(string jobId) => Read(connection => Scalar(connection, null, """
        SELECT count(*) FROM events WHERE job_id=$id AND kind='native_interrupt_resolved'
          AND run_id=(SELECT run_id FROM runs WHERE job_id=$id ORDER BY generation DESC LIMIT 1)
        """, ("$id", jobId)) > 0);

    static bool NativeClosePending(SqliteConnection connection, SqliteTransaction tx, string jobId, NativeInterruptIntent intent) =>
        Scalar(connection, tx, $"""
            SELECT count(*) FROM events WHERE kind='stop_fenced' AND job_id IN ({SessionPeers})
              AND seq>(SELECT min(seq) FROM events WHERE run_id=$run AND kind IN ('native_interrupt_requested','native_turn_interrupt_requested'))
            """, ("$id", jobId), ("$run", intent.RunId)) > 0;

    public bool HasPendingNativeInterruptForWake(string kind, string address, string home)
    {
        if (kind == "codex")
        {
            return UnresolvedNativeAttempts().Any(attempt => attempt.ThreadId == address && attempt.CodexHome == home
                && PendingNativeInterrupt(attempt.JobId) is not null);
        }
        if (kind != "claude") { return false; }
        return UnresolvedNativeClaudeAttempts().Any(attempt => PendingNativeInterrupt(attempt.JobId) is not null
            && ManagedClaudeChannel(attempt.JobId) is { } channel && channel.Address == address && channel.Host == home);
    }

    /// <summary>Linearizes queued cancellation or a run-correlated stop fence against native admission.</summary>
    public bool RequestNativeInterrupt(string jobId, bool interrupt) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var job = GetJob(connection, tx, jobId);
        if (job is null) { return false; }
        if (NativeInterrupt(connection, tx, jobId) is not null) { return true; }
        var unresolved = Scalar(connection, tx, """
            SELECT (SELECT count(*) FROM native_claude_attempts WHERE job_id=$id AND state IN ('posting','posted','received'))
                 + (SELECT count(*) FROM native_codex_attempts WHERE job_id=$id AND state IN ('sent','received'))
            """, ("$id", jobId)) > 0;
        if (!unresolved)
        {
            if (job.Status != JobStatus.Queued || job.ParentJobId is null
                || !(job.Options.Contains(";native_claude=1", StringComparison.Ordinal) || job.Options.Contains(";native_codex=1", StringComparison.Ordinal))) { return false; }
            CancelInTransaction(connection, tx, job, interrupt ? "interrupted" : "stopped");
            if (!interrupt) { CancelDeferredChildren(connection, tx, jobId); }
            tx.Commit();
            return true;
        }
        Execute(connection, tx, """
            UPDATE jobs SET session_fenced=1,reason_code='native_interrupt_pending' WHERE job_id=$id;
            INSERT INTO events(job_id,run_id,kind,created_at)
                SELECT $id,run_id,$kind,$now FROM runs WHERE job_id=$id ORDER BY generation DESC LIMIT 1;
            """, ("$id", jobId), ("$kind", interrupt ? "native_turn_interrupt_requested" : "native_interrupt_requested"), ("$now", Now()));
        tx.Commit();
        return true;
    });

    public bool AdvanceNativeInterrupt(string jobId, string runId, string expected, string phase) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (NativeInterrupt(connection, tx, jobId) is not { } intent || intent.RunId != runId || intent.Phase != expected) { return false; }
        if (NativeClosePending(connection, tx, jobId, intent)) { return false; }
        if (Scalar(connection, tx, "SELECT count(*) FROM events WHERE run_id=$run AND kind=$kind AND seq=(SELECT max(seq) FROM events WHERE run_id=$run)",
            ("$run", runId), ("$kind", phase)) > 0) { return false; }
        Execute(connection, tx, "INSERT INTO events(job_id,run_id,kind,created_at) VALUES ($id,$run,$kind,$now)",
            ("$id", jobId), ("$run", runId), ("$kind", phase), ("$now", Now()));
        if (phase is "native_interrupt_unconfirmed" or "native_interrupt_unsupported" or "native_interrupt_misdirected")
        {
            Execute(connection, tx, "UPDATE jobs SET status='needs_reconciliation',reason_code=$reason,session_fenced=1,updated_at=$now WHERE job_id=$id AND status IN ('running','needs_reconciliation')",
                ("$id", jobId), ("$reason", phase), ("$now", Now()));
        }
        tx.Commit();
        return true;
    });

    static void ResolveNativeInterrupt(SqliteConnection connection, SqliteTransaction tx, string jobId, string disposition)
    {
        if (NativeInterrupt(connection, tx, jobId) is not { } intent) { return; }
        if (!intent.Interrupt) { CancelDeferredChildren(connection, tx, jobId); }
        Execute(connection, tx, "INSERT INTO events(job_id,run_id,kind,created_at) VALUES ($id,$run,$kind,$now)",
            ("$id", jobId), ("$run", intent.RunId), ("$kind", disposition), ("$now", Now()));
    }

    public void FenceSession(string jobId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        Execute(connection, tx, "UPDATE jobs SET session_fenced=1 WHERE job_id=$id", ("$id", jobId));
        tx.Commit();
        return 0;
    });

    // Prevent a queued sibling from claiming between ownership verification and stop.
    const string NewestStopEvent = """
        SELECT kind FROM events WHERE job_id=$id AND (kind='stop_verified' OR substr(kind,1,16)='stop_incomplete:') ORDER BY seq DESC LIMIT 1
        """;

    static string? StopEvent(SqliteConnection connection, SqliteTransaction? tx, string jobId)
    {
        using var command = Command(connection, tx, NewestStopEvent, ("$id", jobId));
        return command.ExecuteScalar() as string;
    }

    static void RecordStopVerified(SqliteConnection connection, SqliteTransaction tx, string jobId)
    {
        if (StopEvent(connection, tx, jobId)?.StartsWith("stop_incomplete:", StringComparison.Ordinal) == true)
        {
            Execute(connection, tx, "INSERT INTO events(job_id,kind,created_at) VALUES ($id,'stop_verified',$now)",
                ("$id", jobId), ("$now", Now()));
        }
    }

    /// <summary>
    /// A stop left these processes. An unfinished or cancelled turn goes to reconciliation; a completed or failed turn keeps its
    /// result and only fences its session.
    /// </summary>
    public void MarkStopIncomplete(string jobId, string names) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var changed = Execute(connection, tx, """
            UPDATE jobs SET session_fenced=1,
                reason_code=CASE WHEN status IN ('running','cancelled','needs_reconciliation') THEN $incomplete ELSE reason_code END,
                status=CASE WHEN status IN ('running','cancelled','needs_reconciliation') THEN 'needs_reconciliation' ELSE status END,
                updated_at=$now
            WHERE job_id=$id AND status<>'queued'
            """, ("$id", jobId), ("$incomplete", JobReasons.StopIncomplete), ("$now", Now()));
        var kind = "stop_incomplete:" + names;
        if (changed > 0 && StopEvent(connection, tx, jobId) != kind)
        {
            Execute(connection, tx, "INSERT INTO events(job_id,kind,created_at) VALUES ($id,$kind,$now)",
                ("$id", jobId), ("$kind", kind), ("$now", Now()));
        }
        tx.Commit();
        return 0;
    });

    /// <summary>The processes an incomplete stop named, while the session is still fenced for it.</summary>
    public string? StopSurvivors(string jobId) => Read(connection =>
        Scalar(connection, null, "SELECT session_fenced FROM jobs WHERE job_id=$id", ("$id", jobId)) == 1
            && StopEvent(connection, null, jobId) is { } kind && kind.StartsWith("stop_incomplete:", StringComparison.Ordinal)
            ? kind["stop_incomplete:".Length..] : null);

    public bool TryFenceSessionForStop(string jobId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (Scalar(connection, tx, $"SELECT count(*) FROM jobs WHERE status='running' AND job_id IN ({SessionPeers})", ("$id", jobId)) > 0)
        {
            return false;
        }
        // Recorded so restart recovery never mistakes this fence for its own record fence.
        Execute(connection, tx, """
            UPDATE jobs SET session_fenced=1 WHERE job_id=$id;
            INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'stop_fenced', $now);
            """, ("$id", jobId), ("$now", Now()));
        tx.Commit();
        return true;
    });

    public void FenceSessionForClose(string jobId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        Execute(connection, tx, """
            UPDATE jobs SET session_fenced=1 WHERE job_id=$id;
            INSERT INTO events(job_id,kind,created_at) VALUES ($id,'stop_fenced',$now);
            """, ("$id", jobId), ("$now", Now()));
        tx.Commit();
        return 0;
    });

    /// <summary>Called after the same verified logical stop (possibly deferred cleanup) accepted by stop_agent.</summary>
    public void ConfirmSessionClosed(string jobId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var peers = new List<string>();
        using (var command = Command(connection, tx, SessionPeers, ("$id", jobId)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) { peers.Add(reader.GetString(0)); }
        }
        foreach (var peer in peers)
        {
            CancelDeferredChildren(connection, tx, peer);
            var job = GetJob(connection, tx, peer)!;
            CancelInTransaction(connection, tx, job, "stopped");
            ResolveNativeInterrupt(connection, tx, peer, "native_interrupt_closed");
            Execute(connection, tx, """
                UPDATE native_claude_attempts SET state='released' WHERE job_id=$id AND state IN ('posting','posted','received');
                UPDATE native_codex_attempts SET state='released' WHERE job_id=$id AND state IN ('sent','received');
                UPDATE jobs SET status=CASE WHEN status='needs_reconciliation' THEN 'cancelled' ELSE status END,
                    reason_code=CASE WHEN status='needs_reconciliation' THEN 'stopped' ELSE reason_code END,session_fenced=0 WHERE job_id=$id;
                UPDATE runs SET state='cancelled',reason_code='stopped',finished_at=$now WHERE job_id=$id AND state IN ('started','needs_reconciliation');
                """, ("$id", peer), ("$now", Now()));
            RecordStopVerified(connection, tx, peer);
        }
        tx.Commit();
        return 0;
    });

    /// <summary>
    /// Bulk-cleanup fence: in one immediate transaction, refuses a session that has any queued, running or
    /// needs_reconciliation peer (or is already fenced) and otherwise installs the fence, before anything is cancelled or closed.
    /// </summary>
    public bool TryFenceSessionForBulkStop(string jobId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (Scalar(connection, tx, $"SELECT count(*) FROM jobs WHERE status NOT IN ('completed','failed','cancelled') AND job_id IN ({SessionPeers})", ("$id", jobId)) > 0
            || SessionFenced(connection, tx, jobId))
        {
            return false;
        }
        // No stop_fenced event: that marks a committed stop. A reservation that is skipped (or lost in a crash) must leave
        // nothing behind, so a later restart fence of the same job can still be released by recovery.
        Execute(connection, tx, "UPDATE jobs SET session_fenced=1 WHERE job_id=$id", ("$id", jobId));
        tx.Commit();
        return true;
    });

    public void ReconcileStoppedJob(string jobId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        // An incomplete stop keeps its fence until a stop is proven.
        if (Execute(connection, tx, "UPDATE jobs SET session_fenced=0 WHERE job_id=$id AND reason_code IS NOT $incomplete",
            ("$id", jobId), ("$incomplete", JobReasons.StopIncomplete)) > 0)
        {
            RecordStopVerified(connection, tx, jobId);
        }
        tx.Commit();
        return 0;
    });

    /// <summary>
    /// An idle, verified interactive pane proves its acknowledged turn was interrupted.
    /// Only an acknowledged turn qualifies: an unconfirmed delivery may still sit in the editor.
    /// </summary>
    public bool SettleInterrupted(string jobId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var changed = Execute(connection, tx, """
            UPDATE jobs SET status='failed', reason_code='interactive_turn_interrupted', session_fenced=0, updated_at=$now
            WHERE job_id=$id AND status='needs_reconciliation' AND reason_code='interactive_completion_unobserved'
            """, ("$id", jobId), ("$now", Now()));
        if (changed != 1) { return false; }
        Execute(connection, tx, """
            UPDATE runs SET state='failed', reason_code='interactive_turn_interrupted'
            WHERE job_id=$id AND state='needs_reconciliation';
            INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'failed', $now);
            """, ("$id", jobId), ("$now", Now()));
        tx.Commit();
        return true;
    });

    public void ReconcileStoppedSession(string jobId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        List<string> peers = [];
        using (var command = Command(connection, tx, SessionPeers, ("$id", jobId)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) { peers.Add(reader.GetString(0)); }
        }
        Execute(connection, tx, $"UPDATE jobs SET session_fenced=0 WHERE job_id IN ({SessionPeers})", ("$id", jobId));
        foreach (var peer in peers) { RecordStopVerified(connection, tx, peer); }
        tx.Commit();
        return 0;
    });

    public bool HasAcceptedKey(string principal, string team, string operation, string key) => Read(connection =>
        Scalar(connection, null, "SELECT count(*) FROM jobs WHERE principal=$p AND team=$t AND operation=$o AND idempotency_key=$k",
            ("$p", principal), ("$t", team), ("$o", operation), ("$k", key)) > 0);

    public string? LastTurnActivity(string jobId) => Read(connection =>
    {
        using var command = Command(connection, null,
            "SELECT created_at FROM events WHERE job_id=$id AND kind='turn_activity' ORDER BY seq DESC LIMIT 1", ("$id", jobId));
        return command.ExecuteScalar() as string;
    });

    public bool ObserveTurn(string jobId, string correlation, DateTimeOffset activity, string? waiting) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (Scalar(connection, tx, "SELECT count(*) FROM runs r JOIN jobs j ON j.job_id=r.job_id WHERE r.job_id=$id AND r.correlation=$corr AND r.state='started' AND j.status='running'",
            ("$id", jobId), ("$corr", correlation)) == 0) { return false; }
        var at = activity.ToUniversalTime().ToString("O");
        Execute(connection, tx, "INSERT INTO events(job_id,kind,created_at) SELECT $id,'turn_activity',$at WHERE NOT EXISTS (SELECT 1 FROM events WHERE job_id=$id AND kind='turn_activity' AND created_at=$at)",
            ("$id", jobId), ("$at", at));
        var changed = Execute(connection, tx,
            "UPDATE jobs SET reason_code=$waiting WHERE job_id=$id AND reason_code IS NOT $waiting AND (reason_code IS NULL OR reason_code IN ('awaiting_turn_end','awaiting_native_receipt'))",
            ("$id", jobId), ("$waiting", waiting)) > 0;
        if (changed)
        {
            Execute(connection, tx, "INSERT INTO events(job_id,kind,created_at) VALUES ($id,$kind,$now)",
                ("$id", jobId), ("$kind", waiting ?? "turn_active"), ("$now", Now()));
        }
        tx.Commit();
        return changed;
    });

    public string WorktreeRoot => Path.Combine(Path.GetDirectoryName(database.Path)!, "worktrees");

    /// <summary>
    /// Stores job + scoped key/fingerprint + unattempted intent + acceptance event
    /// in one commit, or returns the existing job, a conflict, or queue-full.
    /// The unique scoped-key constraint is the final arbiter.
    /// </summary>
    public AcceptOutcome AcceptOrGet(NewJob job, int queueLimit) => Write<AcceptOutcome>(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var existing = QuerySingle(connection, tx,
            $"SELECT {JobColumns}, j.fingerprint FROM jobs j WHERE j.principal=$p AND j.team=$t AND j.operation=$o AND j.idempotency_key=$k",
            ("$p", job.Principal), ("$t", job.Team), ("$o", job.Operation), ("$k", job.IdempotencyKey));
        if (existing is not null)
        {
            if (existing.Value.Fingerprint != job.Fingerprint)
            {
                return new Conflict();
            }
            var found = existing.Value.Job;
            return new Existing(found, found is { Status: JobStatus.Queued, ParentJobId: not null }
                ? ReadQueuePlace(connection, tx, found.JobId) : null);
        }

        // Exempt only this session's durable queue. Other agents' uncertain native
        // submissions remain fenced. The tail is chosen inside this transaction.
        var deferredOn = job.DeferParent ? job.ParentJobId : null;
        var deferredPeers = SessionPeers;
        if (Scalar(connection, tx, $"""
            SELECT count(*) FROM native_codex_attempts n JOIN jobs j ON j.job_id=n.job_id
            WHERE n.state IN ('sent','received') AND j.principal=$p AND j.team=$t AND j.target_agent=$a AND n.job_id NOT IN ({deferredPeers})
            """, ("$p", job.Principal), ("$t", job.Team), ("$a", job.TargetAgent), ("$id", deferredOn)) > 0)
        {
            return new ParentNotReady();
        }
        if (Scalar(connection, tx, $"""
            SELECT count(*) FROM native_claude_attempts n JOIN jobs j ON j.job_id=n.job_id
            WHERE n.state IN ('posting','posted','received') AND j.principal=$p AND j.team=$t AND j.target_agent=$a AND n.job_id NOT IN ({deferredPeers})
            """, ("$p", job.Principal), ("$t", job.Team), ("$a", job.TargetAgent), ("$id", deferredOn)) > 0)
        {
            return new ParentNotReady();
        }

        var active = Scalar(connection, tx, "SELECT count(*) FROM jobs WHERE status IN ('queued','running')");
        if (active >= queueLimit)
        {
            return new QueueFull();
        }

        JobRecord? parent = null;
        if (job.ParentJobId is { } parentId)
        {
            parent = GetJob(connection, tx, parentId);
            if (parent is null || parent.Principal != job.Principal || parent.Team != job.Team)
            {
                return new ParentNotFound();
            }

            // Failed/needs_reconciliation parents were checked idle by the caller while
            // already terminal; an interrupt saw a running parent, so its later end is unchecked.
            var deferred = job.DeferParent && parent.Status is JobStatus.Queued or JobStatus.Running;
            if ((!deferred && parent.SessionId is null) || SessionFenced(connection, tx, parent.JobId) || !(deferred || parent.Status is JobStatus.Completed or JobStatus.Cancelled
                || (job.InterruptParent ? parent.Status == JobStatus.Running : parent.Status is JobStatus.Failed or JobStatus.NeedsReconciliation)))
            {
                return new ParentNotReady();
            }
            // N5 is checked in the acceptance transaction, including replacements and
            // ordinary resume attempts. An uncertain queue call may still present later.
            if (parent.SessionId is { } thread && Scalar(connection, tx,
                $"SELECT count(*) FROM native_codex_attempts WHERE thread_id=$thread AND state IN ('sent','received') AND job_id NOT IN ({deferredPeers})",
                ("$thread", thread), ("$id", deferredOn)) > 0)
            {
                return new ParentNotReady();
            }
            if (parent.SessionId is { } claudeSession && Scalar(connection, tx,
                $"SELECT count(*) FROM native_claude_attempts WHERE session_id=$session AND state IN ('posting','posted','received') AND job_id NOT IN ({deferredPeers})",
                ("$session", claudeSession), ("$id", deferredOn)) > 0)
            {
                return new ParentNotReady();
            }
        }

        var requestedParent = job.ParentJobId;
        var relinkHead = new List<string>();
        if (job.DeferParent && parent is not null)
        {
            string? Pick(string where) => TextValue(connection, tx,
                $"SELECT job_id FROM jobs WHERE job_id IN ({SessionPeers}) AND {where} ORDER BY rowid DESC LIMIT 1", ("$id", parent.JobId));
            var tail = Pick("(status IN ('queued','running') OR session_id IS NOT NULL)") ?? parent.JobId;
            if (job.QueueFirst)
            {
                // Behind an earlier priority turn, or a turn that is not a message, else in front of the queue.
                var anchor = Pick("status='queued' AND instr(options,';queue_first=1')>0")
                    ?? Pick("status='queued' AND instr(options,';defer=1')=0")
                    ?? Pick("status='running'")
                    ?? TextValue(connection, tx, $"""
                        SELECT parent_job_id FROM jobs WHERE job_id IN ({SessionPeers}) AND status='queued'
                            AND parent_job_id NOT IN (SELECT job_id FROM jobs WHERE status='queued')
                        ORDER BY rowid LIMIT 1
                        """, ("$id", parent.JobId))
                    ?? tail;
                // The head of the ordinary waiting messages moves behind the new turn.
                using (var heads = Command(connection, tx, $"""
                    SELECT w.job_id FROM jobs w WHERE w.job_id IN ({SessionPeers}) AND w.status='queued'
                        AND instr(w.options,';defer=1')>0 AND instr(w.options,';queue_first=1')=0
                        AND NOT EXISTS (SELECT 1 FROM jobs p WHERE p.job_id=w.parent_job_id AND p.status='queued'
                            AND instr(p.options,';defer=1')>0 AND instr(p.options,';queue_first=1')=0)
                    """, ("$id", parent.JobId)))
                using (var reader = heads.ExecuteReader())
                {
                    while (reader.Read()) { relinkHead.Add(reader.GetString(0)); }
                }
                requestedParent = anchor;
                job = job with { ParentJobId = anchor };
            }
            else
            {
                // A priority turn can have the highest rowid without being the end of the queue: the end is the
                // queued turn that no queued turn waits behind, else the turn that runs.
                var last = TextValue(connection, tx, $"""
                    SELECT w.job_id FROM jobs w WHERE w.job_id IN ({SessionPeers}) AND w.status='queued'
                        AND NOT EXISTS (SELECT 1 FROM jobs c WHERE c.parent_job_id=w.job_id AND c.status='queued')
                    ORDER BY w.rowid DESC LIMIT 1
                    """, ("$id", parent.JobId))
                    ?? Pick("status='running'");
                job = job with { ParentJobId = last ?? tail };
            }
        }

        var jobId = "job_" + Guid.CreateVersion7().ToString("N");
        var worktreePath = job.CreateWorktree ? Path.Combine(WorktreeRoot, jobId) : job.WorktreePath;
        var worktreeBranch = job.CreateWorktree ? $"atf/job-{jobId}" : job.WorktreeBranch;
        var acceptedAt = DateTimeOffset.UtcNow;
        var now = acceptedAt.ToString("O");
        var queueDeadline = job.QueueTtlSeconds is int ttl ? acceptedAt.AddSeconds(ttl).ToString("O") : null;
        Execute(connection, tx, """
            INSERT INTO jobs(job_id, principal, team, target_agent, operation, idempotency_key, fingerprint,
                             instruction, options, backend, cwd, parent_job_id, requested_parent_job_id, worktree_path, worktree_branch, worktree_base, worktree_common_dir, timeout_s, queue_deadline, lead_session_id, status, accepted_at, updated_at)
            VALUES ($id, $p, $t, $a, $o, $k, $f, $i, $opt, $b, $cwd, $parent, $requestedParent, $wtpath, $wtbranch, $wtbase, $wtcommon, $timeout, $deadline, $lead, 'queued', $now, $now);
            INSERT INTO dispatch_intents(job_id, state, created_at) VALUES ($id, 'unattempted', $now);
            INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'accepted', $now);
            """,
            ("$id", jobId), ("$p", job.Principal), ("$t", job.Team), ("$a", job.TargetAgent),
            ("$o", job.Operation), ("$k", job.IdempotencyKey), ("$f", job.Fingerprint),
            ("$i", job.Instruction), ("$opt", job.Options), ("$b", job.Backend), ("$cwd", job.Cwd),
            ("$parent", job.ParentJobId), ("$requestedParent", requestedParent), ("$wtpath", worktreePath), ("$wtbranch", worktreeBranch),
            ("$wtbase", job.WorktreeBase), ("$wtcommon", job.WorktreeCommonDir), ("$timeout", job.TimeoutSeconds),
            ("$deadline", queueDeadline), ("$lead", job.LeadSessionId), ("$now", now));
        RecordManagedRoot(connection, tx, jobId, job.LeadSessionId, job.ParentJobId, now);
        if (job.WakeTargetKey is not null && job.WakeGeneration is not null)
        {
            Execute(connection, tx, """
                INSERT INTO wake_jobs(job_id, target_key)
                SELECT $id, target_key FROM wake_targets
                WHERE target_key=$key AND generation=$generation AND active=1
                """, ("$id", jobId), ("$key", job.WakeTargetKey), ("$generation", job.WakeGeneration.Value));
        }
        foreach (var head in relinkHead)
        {
            Execute(connection, tx, "UPDATE jobs SET parent_job_id=$parent WHERE job_id=$id", ("$parent", jobId), ("$id", head));
        }
        if (job.ParentJobId is { } chained) { UnarchiveChain(connection, tx, chained); }
        var interrupted = job.InterruptParent && parent?.Status == JobStatus.Running ? parent.JobId : null;
        if (interrupted is not null)
        {
            // The child intent and stop_job's cancellation commit together. A
            // racing completion wins before this transaction or is fenced out.
            CancelInTransaction(connection, tx, parent!, "interrupted");
        }
        // After the cancellation, so an interrupted turn is not counted.
        var queue = job.ParentJobId is null ? null : ReadQueuePlace(connection, tx, jobId);
        checkpoints.Hit(DurabilityCheckpoints.AcceptBeforeCommit);
        tx.Commit();

        // The committed row as written, without a post-commit read: a read failure
        // here would otherwise be reported as a storage error for an accepted job.
        return new Accepted(new JobRecord(jobId, job.Principal, job.Team, job.TargetAgent,
            job.IdempotencyKey, job.Instruction, job.Options, JobStatus.Queued, null, null, 0,
            job.Backend, job.Cwd, job.ParentJobId, null)
        {
            WorktreePath = worktreePath,
            WorktreeBranch = worktreeBranch,
            WorktreeBase = job.WorktreeBase,
            WorktreeCommonDir = job.WorktreeCommonDir,
            TimeoutSeconds = job.TimeoutSeconds,
        }, interrupted, queue);
    });

    /// <summary>
    /// Claims the oldest unattempted intent and commits the attempt-start
    /// (generation + correlation) before the caller may cause any effect.
    /// A follow-up is skipped while any job on its parent's native session is
    /// running (the parent itself, a job holding that session, or another
    /// follow-up of a job holding it), so turns on one session never overlap.
    /// </summary>
    public AttemptClaim? BeginNextAttempt(IReadOnlyCollection<string>? settlingJobs = null,
        Func<string[], int[], bool>? hasMarkedProcess = null, Func<string, bool>? eligible = null) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        // A terminal commit can precede backend disposal (retaining an interactive
        // tab or reaping a headless child). The dispatcher still owns those turns.
        var settling = settlingJobs?.Select((id, index) => ("$settling" + index, (object?)id)).ToArray() ?? [];
        var candidates = new List<(string JobId, string? ParentId, string? ParentStatus, string? ParentSession, string Options)>();
        using (var command = Command(connection, tx, ClaimCandidatesSql([.. settling.Select(p => p.Item1)]), [("$now", Now()), .. settling]))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                candidates.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4)));
            }
        }
        string? jobId = null;
        foreach (var (candidateJobId, parentId, parentStatus, parentSession, options) in candidates)
        {
            // Skipped intents stay queued: an owner gate (authority, account window) may reopen later.
            if (eligible is not null && !eligible(candidateJobId)) { continue; }
            if (parentStatus == JobStatus.Failed && options.Contains(";defer=1", StringComparison.Ordinal)
                && Scalar(connection, tx, "SELECT count(*) FROM events WHERE job_id=$id AND kind='turn_ended'", ("$id", parentId)) == 0
                && Scalar(connection, tx, "SELECT count(*) FROM native_codex_attempts WHERE job_id=$id AND state='settled'", ("$id", parentId)) == 0
                && Scalar(connection, tx, "SELECT count(*) FROM native_claude_attempts WHERE job_id=$id AND state='settled'", ("$id", parentId)) == 0)
            {
                if (parentSession is null || hasMarkedProcess is null) { continue; }
                using var runs = Command(connection, tx, "SELECT correlation, backend_pid FROM runs WHERE job_id=$id", ("$id", parentId));
                using var reader = runs.ExecuteReader();
                var correlations = new List<string>();
                var pids = new List<int>();
                while (reader.Read())
                {
                    correlations.Add(reader.GetString(0));
                    if (!reader.IsDBNull(1)) { pids.Add(reader.GetInt32(1)); }
                }
                if (correlations.Count == 0 || hasMarkedProcess([.. correlations], [.. pids])) { continue; }
            }
            jobId = candidateJobId;
            break;
        }
        if (jobId is null)
        {
            return null;
        }

        var claimed = Execute(connection, tx,
            "UPDATE dispatch_intents SET state='attempted' WHERE job_id=$id AND state='unattempted'", ("$id", jobId));
        if (claimed != 1)
        {
            return null;
        }

        var generation = Scalar(connection, tx, "SELECT coalesce(max(generation), 0) + 1 FROM runs WHERE job_id=$id", ("$id", jobId));
        var runId = "run_" + Guid.CreateVersion7().ToString("N");
        var correlation = Guid.NewGuid().ToString("N");
        var now = Now();
        var moved = Execute(connection, tx, """
            INSERT INTO runs(run_id, job_id, generation, correlation, state, started_at)
            VALUES ($run, $id, $gen, $corr, 'started', $now);
            UPDATE jobs SET status='running', updated_at=$now WHERE job_id=$id AND status='queued';
            INSERT INTO events(job_id, run_id, kind, created_at) VALUES ($id, $run, 'attempt_started', $now);
            """,
            ("$run", runId), ("$id", jobId), ("$gen", generation), ("$corr", correlation), ("$now", now));
        if (moved != 3)
        {
            throw new StorageException(StorageFailure.Unavailable, "job was not in queued state for its unattempted intent");
        }

        tx.Commit();
        return new AttemptClaim(GetJob(connection, null, jobId)!, runId, generation, correlation);
    });

    /// <summary>Commit the native fence and run before invoking codex queue.</summary>
    public AttemptClaim? BeginNativeCodexAttempt(Func<JobRecord, bool> live, string codexHome, Func<string, bool>? eligible = null) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var candidates = new List<JobRecord>();
        using (var command = Command(connection, tx, NativeCandidatesSql("native_codex"), ("$now", Now())))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) { candidates.Add(ReadJob(reader)); }
        }
        foreach (var job in candidates)
        {
            if (eligible is not null && !eligible(job.JobId)) { continue; }
            // A held turn stays in ATF's queue while any turn of its session runs, so a priority turn can still pass it.
            if (job.Options.Contains(";hold_native=1", StringComparison.Ordinal)
                && Scalar(connection, tx, RunningPeerCountSql, ("$id", job.JobId)) > 0) { continue; }
            if (job.ParentJobId is not { } parentId || GetJob(connection, tx, parentId) is not { SessionId: { } thread } parent
                || parent.Status == JobStatus.Queued
                || parent.Backend != "codex" || SessionFenced(connection, tx, parentId)
                || Scalar(connection, tx, "SELECT count(*) FROM native_codex_attempts WHERE thread_id=$thread AND state IN ('sent','received')", ("$thread", thread)) > 0
                || Scalar(connection, tx, """
                    SELECT count(*) FROM native_codex_attempts n JOIN jobs k ON k.job_id=n.job_id
                    WHERE n.state IN ('sent','received') AND k.principal=$p AND k.team=$t AND k.target_agent=$a
                    """, ("$p", job.Principal), ("$t", job.Team), ("$a", job.TargetAgent)) > 0
                || !live(parent)) { continue; }
            var runId = "run_" + Guid.CreateVersion7().ToString("N");
            var correlation = Guid.NewGuid().ToString("N");
            var now = Now();
            Execute(connection, tx, "UPDATE dispatch_intents SET state='attempted' WHERE job_id=$id", ("$id", job.JobId));
            Execute(connection, tx, "INSERT INTO runs(run_id,job_id,generation,correlation,state,started_at) VALUES ($run,$id,1,$corr,'started',$now)",
                ("$run", runId), ("$id", job.JobId), ("$corr", correlation), ("$now", now));
            Execute(connection, tx, "UPDATE jobs SET status='running',session_id=$thread,updated_at=$now WHERE job_id=$id",
                ("$id", job.JobId), ("$thread", thread), ("$now", now));
            Execute(connection, tx, "INSERT INTO native_codex_attempts(job_id,thread_id,codex_home,correlation,state,created_at) VALUES ($id,$thread,$home,$corr,'sent',$now)",
                ("$id", job.JobId), ("$thread", thread), ("$home", codexHome), ("$corr", correlation), ("$now", now));
            Execute(connection, tx, "INSERT INTO events(job_id,run_id,kind,created_at) VALUES ($id,$run,'attempt_started',$now)",
                ("$id", job.JobId), ("$run", runId), ("$now", now));
            tx.Commit();
            return new AttemptClaim(GetJob(connection, null, job.JobId)!, runId, 1, correlation);
        }
        return null;
    });

    /// <summary>The child's bridge takes one durable offer. The posting fence commits before any socket write.</summary>
    public AttemptClaim? BeginNativeClaudeAttempt(string childJobId, string claudeHome, Func<string, bool> idle) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var candidates = new List<JobRecord>();
        using (var command = Command(connection, tx, NativeCandidatesSql("native_claude"), ("$now", Now())))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) { candidates.Add(ReadJob(reader)); }
        }
        foreach (var job in candidates)
        {
            if (job.ParentJobId is not { } parentId || GetJob(connection, tx, parentId) is not { SessionId: { } session } parent
                || parent.Backend != "claude"
                || (parent.Status is not (JobStatus.Completed or JobStatus.Cancelled)
                    && !(parent.Status == JobStatus.Failed && (Scalar(connection, tx, "SELECT count(*) FROM native_claude_attempts WHERE job_id=$id AND state='settled'", ("$id", parentId)) > 0
                        || Scalar(connection, tx, "SELECT count(*) FROM events WHERE job_id=$id AND kind='turn_ended'", ("$id", parentId)) > 0)))
                || SessionFenced(connection, tx, parentId)
                || Scalar(connection, tx, "SELECT count(*) FROM native_claude_attempts WHERE session_id=$session AND state IN ('posting','posted','received')", ("$session", session)) > 0
                || Scalar(connection, tx, "SELECT count(*) FROM native_codex_attempts WHERE thread_id=$session AND state IN ('sent','received')", ("$session", session)) > 0)
            {
                continue;
            }
            // An earlier ordinary resume or native turn owns the session first.
            if (Scalar(connection, tx, EarlierTurnSql, ("$id", job.JobId), ("$session", session)) > 0)
            {
                continue;
            }
            var root = parent;
            while (root.ParentJobId is { } ancestor)
            {
                root = GetJob(connection, tx, ancestor)!;
            }
            if (root.JobId != childJobId || !idle(session)) { continue; }
            var runId = "run_" + Guid.CreateVersion7().ToString("N");
            var correlation = Guid.NewGuid().ToString("N");
            var now = Now();
            Execute(connection, tx, "UPDATE dispatch_intents SET state='attempted' WHERE job_id=$id", ("$id", job.JobId));
            Execute(connection, tx, "INSERT INTO runs(run_id,job_id,generation,correlation,state,started_at) VALUES ($run,$id,1,$corr,'started',$now)",
                ("$run", runId), ("$id", job.JobId), ("$corr", correlation), ("$now", now));
            Execute(connection, tx, "UPDATE jobs SET status='running',session_id=$session,updated_at=$now WHERE job_id=$id",
                ("$id", job.JobId), ("$session", session), ("$now", now));
            Execute(connection, tx, "INSERT INTO native_claude_attempts(job_id,child_job_id,session_id,claude_home,correlation,state,created_at) VALUES ($id,$child,$session,$home,$corr,'posting',$now)",
                ("$id", job.JobId), ("$child", childJobId), ("$session", session), ("$home", claudeHome), ("$corr", correlation), ("$now", now));
            Execute(connection, tx, "INSERT INTO events(job_id,run_id,kind,created_at) VALUES ($id,$run,'attempt_started',$now)",
                ("$id", job.JobId), ("$run", runId), ("$now", now));
            tx.Commit();
            return new AttemptClaim(GetJob(connection, null, job.JobId)!, runId, 1, correlation);
        }
        return null;
    });

    public NativeClaudeAttempt? NativeClaudeAttempt(string jobId) => Read(connection =>
    {
        using var command = Command(connection, null, "SELECT job_id,child_job_id,session_id,claude_home,correlation,state FROM native_claude_attempts WHERE job_id=$id", ("$id", jobId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new NativeClaudeAttempt(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5)) : null;
    });

    public (string Address, string Secret, string Host)? ManagedClaudeChannel(string jobId) => Read<(string Address, string Secret, string Host)?>(connection =>
    {
        var root = GetJob(connection, null, jobId);
        while (root?.ParentJobId is { } parent) { root = GetJob(connection, null, parent); }
        if (root is null) { return null; }
        using var command = Command(connection, null, """
            SELECT t.address,t.secret,t.home FROM lead_sessions s JOIN wake_targets t ON t.target_key=s.wake_key
            WHERE s.binding_key=$binding AND s.closed_at IS NULL AND t.active=1 AND t.kind='claude'
            ORDER BY s.updated_at DESC LIMIT 1
            """, ("$binding", "managed-child:" + root.JobId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
    });

    public IReadOnlyList<NativeClaudeAttempt> UnresolvedNativeClaudeAttempts() => Read(connection =>
    {
        using var command = Command(connection, null, "SELECT job_id,child_job_id,session_id,claude_home,correlation,state FROM native_claude_attempts WHERE state IN ('posting','posted','received')");
        using var reader = command.ExecuteReader();
        var rows = new List<NativeClaudeAttempt>();
        while (reader.Read()) { rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5))); }
        return rows;
    });

    public void RecordNativeClaudePost(string jobId, string correlation) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        Execute(connection, tx, "UPDATE native_claude_attempts SET state='posted' WHERE job_id=$id AND correlation=$corr AND state='posting'",
            ("$id", jobId), ("$corr", correlation));
        Execute(connection, tx, "UPDATE runs SET submitted_at=coalesce(submitted_at,$now) WHERE job_id=$id AND correlation=$corr",
            ("$id", jobId), ("$corr", correlation), ("$now", Now()));
        tx.Commit();
        return 0;
    });

    public void RecordNativeClaudeReceipt(string jobId, string correlation) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (Execute(connection, tx, "UPDATE native_claude_attempts SET state='received' WHERE job_id=$id AND correlation=$corr AND state IN ('posting','posted')",
            ("$id", jobId), ("$corr", correlation)) == 1)
        {
            Execute(connection, tx, "UPDATE runs SET acked=1,acknowledged_at=coalesce(acknowledged_at,$now) WHERE job_id=$id AND correlation=$corr",
                ("$id", jobId), ("$corr", correlation), ("$now", Now()));
        }
        tx.Commit();
        return 0;
    });

    public bool SettleNativeClaudeAttempt(string jobId, string correlation, string result, string status = JobStatus.Completed, string? reason = null, string? interruptRun = null, bool retainFence = false) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (NativeInterrupt(connection, tx, jobId) is { } intent
            && (NativeClosePending(connection, tx, jobId, intent) || interruptRun != intent.RunId)) { return false; }
        if (Scalar(connection, tx, "SELECT count(*) FROM jobs WHERE job_id=$id AND status IN ('running','needs_reconciliation')", ("$id", jobId)) != 1) { return false; }
        if (Execute(connection, tx, "UPDATE native_claude_attempts SET state='settled' WHERE job_id=$id AND correlation=$corr AND state IN ('posting','posted','received')",
            ("$id", jobId), ("$corr", correlation)) != 1) { return false; }
        var now = Now();
        RearmWake(connection, tx, jobId);
        Execute(connection, tx, "UPDATE runs SET state=$status,reason_code=$reason,acked=1,acknowledged_at=coalesce(acknowledged_at,$now),finished_at=$now WHERE job_id=$id AND correlation=$corr",
            ("$id", jobId), ("$corr", correlation), ("$now", now), ("$status", status), ("$reason", reason));
        Execute(connection, tx, "UPDATE jobs SET status=$status,session_fenced=$fence,reason_code=$reason,result_text=$result,updated_at=$now WHERE job_id=$id",
            ("$id", jobId), ("$result", result), ("$now", now), ("$status", status), ("$reason", reason), ("$fence", retainFence ? 1 : 0));
        Execute(connection, tx, "INSERT INTO events(job_id,kind,created_at) VALUES ($id,$status,$now)", ("$id", jobId), ("$now", now), ("$status", status), ("$reason", reason));
        ResolveNativeInterrupt(connection, tx, jobId, "native_interrupt_resolved");
        tx.Commit();
        return true;
    });

    /// <summary>Only a proven pre-write failure can return to the resume carrier.</summary>
    public bool RevertNativeClaudeAttempt(RunRef run) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (NativeInterrupt(connection, tx, run.JobId) is not null) { return false; }
        if (Execute(connection, tx, "UPDATE native_claude_attempts SET state='released' WHERE job_id=$id AND correlation=$corr AND state='posting'",
            ("$id", run.JobId), ("$corr", run.Correlation)) != 1) { return false; }
        var now = Now();
        Execute(connection, tx, "UPDATE runs SET state='failed',reason_code='native_not_started',finished_at=$now WHERE run_id=$run AND state='started'",
            ("$run", run.RunId), ("$now", now));
        Execute(connection, tx, "UPDATE jobs SET status='queued',session_id=NULL,options=replace(options,';native_claude=1',''),updated_at=$now WHERE job_id=$id AND status='running'",
            ("$id", run.JobId), ("$now", now));
        Execute(connection, tx, "UPDATE dispatch_intents SET state='unattempted' WHERE job_id=$id", ("$id", run.JobId));
        tx.Commit();
        return true;
    });

    /// <summary>
    /// An ordinary attempt that ended before any backend effect (a workspace check did not finish) queues the job again, at most
    /// <paramref name="maxTries"/> times for the same reason. False when the limit is reached or the job is no longer running.
    /// </summary>
    public bool RequeueUnstarted(RunRef run, string reason, int maxTries) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (Scalar(connection, tx, "SELECT count(*) FROM runs WHERE job_id=$id AND reason_code=$reason", ("$id", run.JobId), ("$reason", reason)) + 1 >= maxTries)
        {
            return false;
        }
        var now = Now();
        if (Execute(connection, tx, "UPDATE runs SET state='failed',reason_code=$reason,finished_at=$now WHERE run_id=$run AND state='started'",
                ("$run", run.RunId), ("$reason", reason), ("$now", now)) != 1
            || Execute(connection, tx, "UPDATE jobs SET status='queued',updated_at=$now WHERE job_id=$id AND status='running'",
                ("$id", run.JobId), ("$now", now)) != 1)
        {
            return false;
        }
        Execute(connection, tx, """
            UPDATE dispatch_intents SET state='unattempted' WHERE job_id=$id;
            INSERT INTO events(job_id, run_id, kind, created_at) VALUES ($id, $run, 'attempt_requeued', $now);
            """, ("$id", run.JobId), ("$run", run.RunId), ("$now", now));
        tx.Commit();
        return true;
    });

    /// <summary>The job's native attempt in any state, including a released one.</summary>
    public NativeCodexAttempt? NativeAttempt(string jobId) => Read(connection =>
    {
        using var command = Command(connection, null, "SELECT job_id,thread_id,codex_home,correlation,submission_id,state FROM native_codex_attempts WHERE job_id=$id", ("$id", jobId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new NativeCodexAttempt(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5)) : null;
    });

    public string? NativeSubmissionId(string jobId) => Read(connection =>
    {
        using var command = Command(connection, null, "SELECT submission_id FROM native_codex_attempts WHERE job_id=$id", ("$id", jobId));
        return command.ExecuteScalar() as string;
    });

    public IReadOnlyList<NativeCodexAttempt> UnresolvedNativeAttempts() => Read(connection =>
    {
        using var command = Command(connection, null, "SELECT job_id,thread_id,codex_home,correlation,submission_id FROM native_codex_attempts WHERE state IN ('sent','received')");
        using var reader = command.ExecuteReader();
        var rows = new List<NativeCodexAttempt>();
        while (reader.Read()) { rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4))); }
        return (IReadOnlyList<NativeCodexAttempt>)rows;
    });

    public void RecordNativeSubmission(string jobId, string correlation, string submissionId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        Execute(connection, tx, "UPDATE native_codex_attempts SET submission_id=coalesce(submission_id,$ref) WHERE job_id=$id AND correlation=$corr",
            ("$ref", submissionId), ("$id", jobId), ("$corr", correlation));
        tx.Commit();
        return 0;
    });

    /// <summary>The native user record proves presentation and releases N5.</summary>
    public void RecordNativeReceipt(string jobId, string correlation) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (Execute(connection, tx, "UPDATE native_codex_attempts SET state='received' WHERE job_id=$id AND correlation=$corr AND state='sent'",
            ("$id", jobId), ("$corr", correlation)) == 1)
        {
            Execute(connection, tx, "UPDATE runs SET acked=1,acknowledged_at=coalesce(acknowledged_at,$now) WHERE job_id=$id AND correlation=$corr",
                ("$id", jobId), ("$corr", correlation), ("$now", Now()));
        }
        tx.Commit();
        return 0;
    });

    public bool SettleNativeAttempt(string jobId, string correlation, string result, string status = JobStatus.Completed, string? reason = null, string? interruptRun = null, bool retainFence = false) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (NativeInterrupt(connection, tx, jobId) is { } intent
            && (NativeClosePending(connection, tx, jobId, intent) || interruptRun != intent.RunId)) { return false; }
        var now = Now();
        RearmWake(connection, tx, jobId);
        // An interrupt may have cancelled the job while the completion record was
        // being read. A quarantined native turn can still complete after restart.
        if (Execute(connection, tx, "UPDATE jobs SET status=$status,session_fenced=$fence,reason_code=$reason,result_text=$result,updated_at=$now WHERE job_id=$id AND status IN ('running','needs_reconciliation')",
            ("$id", jobId), ("$result", result), ("$now", now), ("$status", status), ("$reason", reason), ("$fence", retainFence ? 1 : 0)) != 1) { return false; }
        if (Execute(connection, tx, "UPDATE native_codex_attempts SET state='settled' WHERE job_id=$id AND correlation=$corr AND state IN ('sent','received')",
            ("$id", jobId), ("$corr", correlation)) != 1) { return false; }
        Execute(connection, tx, "UPDATE runs SET state=$status,reason_code=$reason,acked=1,acknowledged_at=coalesce(acknowledged_at,$now),finished_at=$now WHERE job_id=$id AND correlation=$corr",
            ("$id", jobId), ("$corr", correlation), ("$now", now), ("$status", status), ("$reason", reason));
        Execute(connection, tx, "INSERT INTO events(job_id,kind,created_at) VALUES ($id,$status,$now)", ("$id", jobId), ("$now", now), ("$status", status), ("$reason", reason));
        ResolveNativeInterrupt(connection, tx, jobId, "native_interrupt_resolved");
        tx.Commit();
        return true;
    });

    /// <summary>
    /// No codex process ever ran, so nothing can be presented: drop the fence and
    /// requeue the turn for the ordinary resume carrier.
    /// </summary>
    public bool RevertNativeAttempt(RunRef run) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (NativeInterrupt(connection, tx, run.JobId) is not null) { return false; }
        if (Execute(connection, tx, "UPDATE native_codex_attempts SET state='released' WHERE job_id=$id AND correlation=$corr AND state='sent'",
            ("$id", run.JobId), ("$corr", run.Correlation)) != 1) { return false; }
        var now = Now();
        if (Execute(connection, tx, "UPDATE runs SET state='failed',reason_code='native_not_started',finished_at=$now WHERE run_id=$run AND state='started'",
            ("$run", run.RunId), ("$now", now)) != 1
            || Execute(connection, tx, "UPDATE jobs SET status='queued',session_id=NULL,options=replace(options,';native_codex=1',''),updated_at=$now WHERE job_id=$id AND status='running'",
                ("$id", run.JobId), ("$now", now)) != 1)
        {
            return false;
        }
        Execute(connection, tx, """
            UPDATE dispatch_intents SET state='unattempted' WHERE job_id=$id;
            INSERT INTO events(job_id, run_id, kind, created_at) VALUES ($id, $run, 'native_reverted', $now);
            """, ("$id", run.JobId), ("$run", run.RunId), ("$now", now));
        tx.Commit();
        return true;
    });

    /// <summary>
    /// Operator escape from N5: an unresolved native attempt stops holding its
    /// thread and agent name. Its queued message may still be presented later.
    /// </summary>
    public CancelOutcome ReleaseNativeAttempt(string jobId, string principal, string team) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var job = GetJob(connection, tx, jobId);
        if (job is null || job.Principal != principal || job.Team != team
            || Execute(connection, tx, "UPDATE native_codex_attempts SET state='released' WHERE job_id=$id AND state IN ('sent','received')", ("$id", jobId))
               + Execute(connection, tx, "UPDATE native_claude_attempts SET state='released' WHERE job_id=$id AND state IN ('posting','posted','received')", ("$id", jobId)) != 1)
        {
            return new CancelOutcome(job, false, false);
        }
        var now = Now();
        if (job.Status is JobStatus.Running or JobStatus.NeedsReconciliation)
        {
            Execute(connection, tx, "UPDATE runs SET state='cancelled', reason_code='stopped', finished_at=$now WHERE job_id=$id AND state IN ('started','needs_reconciliation')",
                ("$id", jobId), ("$now", now));
            Execute(connection, tx, "INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'cancelled', $now)", ("$id", jobId), ("$now", now));
        }
        Execute(connection, tx, """
            UPDATE jobs SET status=CASE WHEN status IN ('running','needs_reconciliation') THEN 'cancelled' ELSE status END,
                reason_code=CASE WHEN status IN ('running','needs_reconciliation') THEN 'stopped' ELSE reason_code END,
                session_fenced=0, updated_at=$now WHERE job_id=$id;
            INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'native_released', $now);
            """, ("$id", jobId), ("$now", now));
        CancelDeferredChildren(connection, tx, jobId);
        ResolveNativeInterrupt(connection, tx, jobId, "native_interrupt_released");
        tx.Commit();
        return new CancelOutcome(GetJob(connection, null, jobId), false, true);
    });

    /// <summary>Diagnostic evidence only; never changes job state.</summary>
    public void RecordBackendEvidence(RunRef run, int? pid, bool acked) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        Execute(connection, tx, """
            UPDATE runs SET backend_pid=coalesce($pid, backend_pid), acked=max(acked, $acked), acknowledged_at=CASE WHEN $acked=1 THEN coalesce(acknowledged_at, $at) ELSE acknowledged_at END
            WHERE run_id=$run AND job_id=$id AND generation=$gen AND correlation=$corr AND state='started'
            """,
            ("$at", DateTimeOffset.UtcNow.ToString("O")), ("$pid", pid), ("$acked", acked ? 1 : 0), ("$run", run.RunId), ("$id", run.JobId),
            ("$gen", run.Generation), ("$corr", run.Correlation));
        tx.Commit();
        return 0;
    });

    /// <summary>
    /// Records that the prompt of a turn is about to be written (<paramref name="sent"/> false), or was written.
    /// A run without the first record has provably not received its prompt.
    /// </summary>
    public void RecordPrompt(RunRef run, bool sent) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        Execute(connection, tx, "INSERT INTO events(job_id, run_id, kind, created_at) VALUES ($id, $run, $kind, $now)",
            ("$id", run.JobId), ("$run", run.RunId), ("$kind", sent ? "prompt_sent" : "prompt_sending"), ("$now", Now()));
        tx.Commit();
        return 0;
    });

    /// <summary>Records proof that the prompt of this run was not sent.</summary>
    public void RecordPromptNotSent(RunRef run) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        Execute(connection, tx, "INSERT INTO events(job_id, run_id, kind, created_at) VALUES ($id, $run, 'prompt_not_sent', $now)",
            ("$id", run.JobId), ("$run", run.RunId), ("$now", Now()));
        tx.Commit();
        return 0;
    });

    public bool PromptNotSent(string runId) => Read(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM events WHERE run_id=$run AND kind='prompt_not_sent')";
        command.Parameters.AddWithValue("$run", runId);
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
    });

    /// <summary>The job accepted under this scoped key, if any.</summary>
    public JobRecord? FindByKey(string principal, string team, string operation, string key) => Read(connection =>
        QuerySingle(connection, null,
            $"SELECT {JobColumns}, j.fingerprint FROM jobs j WHERE j.principal=$p AND j.team=$t AND j.operation=$o AND j.idempotency_key=$k",
            ("$p", principal), ("$t", team), ("$o", operation), ("$k", key))?.Job);

    /// <summary>Records the backend's native session on the job, fenced to the current started run.</summary>
    public bool RecordSession(RunRef run, string sessionId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var updated = Execute(connection, tx, """
            UPDATE jobs SET session_id=$sid, updated_at=$now
            WHERE job_id=$id AND status='running' AND EXISTS (
                SELECT 1 FROM runs WHERE run_id=$run AND job_id=$id AND generation=$gen AND correlation=$corr AND state='started')
            """,
            ("$sid", sessionId), ("$now", Now()), ("$id", run.JobId), ("$run", run.RunId),
            ("$gen", run.Generation), ("$corr", run.Correlation));
        tx.Commit();
        return updated == 1;
    });

    /// <summary>Records a live turn waiting on an account limit without ending its run.</summary>
    public bool RecordAccountLimit(RunRef run, string details) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var updated = Execute(connection, tx, """
            UPDATE jobs SET reason_code='agent_rate_limited', result_text=$details, updated_at=$now
            WHERE job_id=$id AND status='running' AND EXISTS (
                SELECT 1 FROM runs WHERE run_id=$run AND job_id=$id AND generation=$gen AND correlation=$corr AND state='started')
            """,
            ("$details", details), ("$now", Now()), ("$id", run.JobId), ("$run", run.RunId),
            ("$gen", run.Generation), ("$corr", run.Correlation));
        tx.Commit();
        return updated == 1;
    });

    /// <summary>Marks (or clears) a live turn waiting on an interactive prompt without ending its run.</summary>
    public bool RecordBlocked(RunRef run, bool blocked) => RecordWaiting(run, "interactive_agent_blocked", blocked);

    /// <summary>
    /// Marks (or clears) an informational wait on a live turn as its reason_code: an interactive prompt or a
    /// background task the agent ended its turn on. Interactive prompts take precedence over background waits;
    /// other reasons are preserved, and clearing touches only this reason.
    /// </summary>
    public bool RecordWaiting(RunRef run, string reason, bool waiting) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var updated = Execute(connection, tx, """
            UPDATE jobs SET reason_code=CASE WHEN $waiting THEN $reason ELSE NULL END, updated_at=$now
            WHERE job_id=$id AND status='running'
              AND (CASE WHEN $waiting THEN reason_code IS NULL OR reason_code=$reason
                       OR ($reason='interactive_agent_blocked' AND reason_code='waiting_background_task')
                   ELSE reason_code=$reason END)
              AND EXISTS (SELECT 1 FROM runs WHERE run_id=$run AND job_id=$id AND generation=$gen AND correlation=$corr AND state='started')
            """,
            ("$waiting", waiting), ("$reason", reason), ("$now", Now()), ("$id", run.JobId), ("$run", run.RunId),
            ("$gen", run.Generation), ("$corr", run.Correlation));
        tx.Commit();
        return updated == 1;
    });

    /// <summary>
    /// Fenced completion: only the current started run with matching
    /// generation/correlation can store result + terminal status + event, together.
    /// </summary>
    public bool Complete(RunRef run, string resultText) =>
        Finish(run, "completed", JobStatus.Completed, null, resultText, "completed", DurabilityCheckpoints.CompleteBeforeCommit);

    /// <summary>
    /// Fenced non-success end of an attempted run. Never recreates a dispatch intent.
    /// </summary>
    public bool EndUnsuccessfully(RunRef run, string terminalStatus, string reasonCode, string? message = null, bool turnEnded = false)
    {
        if (terminalStatus is not (JobStatus.Failed or JobStatus.NeedsReconciliation))
        {
            throw new ArgumentOutOfRangeException(nameof(terminalStatus));
        }

        return Finish(run, terminalStatus, terminalStatus, reasonCode, message, terminalStatus, null, turnEnded);
    }

    /// <summary>Atomically cancels queued or running work; terminal jobs are unchanged.</summary>
    public CancelOutcome Cancel(string jobId, string principal, string team, bool interrupt = false) => Cancel(jobId, principal, team, interrupt ? "interrupted" : "stopped");

    /// <summary>The daemon's own cancellation (a job timeout), through the same path as a stop.</summary>
    public CancelOutcome CancelOwned(string jobId, string reason) => Cancel(jobId, null, null, reason);

    CancelOutcome Cancel(string jobId, string? principal, string? team, string reason) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var job = GetJob(connection, tx, jobId);
        if (job is null || (principal is not null && (job.Principal != principal || job.Team != team)))
        {
            return new CancelOutcome(null, false, false);
        }

        var running = job.Status == JobStatus.Running;
        var changed = CancelInTransaction(connection, tx, job, reason);
        // Only an operator stop ends the agent; an interrupt or a timeout keeps queued deferred turns.
        var childrenChanged = reason != "stopped" ? 0 : CancelDeferredChildren(connection, tx, jobId);
        if (changed || childrenChanged > 0)
        {
            tx.Commit();
            job = GetJob(connection, null, jobId)!;
        }

        return new CancelOutcome(job, running, changed);
    });

    /// <summary>Stops queued deferred turns of an idle agent before its session is closed.</summary>
    public void CancelDeferredChildren(string parentJobId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        CancelDeferredChildren(connection, tx, parentJobId);
        tx.Commit();
        return 0;
    });

    static int CancelDeferredChildren(SqliteConnection connection, SqliteTransaction tx, string parentJobId)
    {
        var ids = new List<string>();
        using (var command = Command(connection, tx,
            """
            WITH RECURSIVE children(id) AS (
                SELECT job_id FROM jobs WHERE requested_parent_job_id=$id
                UNION SELECT j.job_id FROM jobs j JOIN children c ON j.requested_parent_job_id=c.id)
            SELECT job_id FROM jobs WHERE job_id IN (SELECT id FROM children)
                AND status='queued' AND instr(options, ';defer=1')>0
            """, ("$id", parentJobId)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) { ids.Add(reader.GetString(0)); }
        }
        foreach (var id in ids)
        {
            CancelInTransaction(connection, tx, GetJob(connection, tx, id)!, "parent_stopped");
        }
        // Queue predecessors are ordering edges, not cancellation ancestry. Skip
        // stopped queued predecessors without skipping a live native session.
        Execute(connection, tx, """
            WITH RECURSIVE skipped(id,parent) AS (
                SELECT j.job_id,p.parent_job_id FROM jobs j JOIN jobs p ON j.parent_job_id=p.job_id
                WHERE j.status='queued' AND p.status='cancelled' AND p.session_id IS NULL
                UNION ALL
                SELECT s.id,p.parent_job_id FROM skipped s JOIN jobs p ON s.parent=p.job_id
                WHERE p.status='cancelled' AND p.session_id IS NULL)
            UPDATE jobs SET parent_job_id=(SELECT s.parent FROM skipped s WHERE s.id=jobs.job_id
                AND NOT EXISTS (SELECT 1 FROM jobs p WHERE p.job_id=s.parent AND p.status='cancelled' AND p.session_id IS NULL))
            WHERE job_id IN (SELECT id FROM skipped)
            """);
        return ids.Count;
    }

    /// <summary>
    /// Records a verified stop of an uncertain run and releases its session fence. With <paramref name="requireIdlePeers"/>
    /// the cancel is refused, in the same transaction, while a session peer is queued or running, so a concurrently
    /// admitted follow-up is never left behind it. With <paramref name="requireIdlePeersIfUnfenced"/> the same check runs
    /// only when the job's fence was already cleared (a follow-up could have been admitted since the owned stop).
    /// Its own deferred children do not count: they are cancelled with it.
    /// </summary>
    public CancelOutcome CancelReconciled(string jobId, string principal, string team, bool requireIdlePeers = false,
        bool requireIdlePeersIfUnfenced = false) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var job = GetJob(connection, tx, jobId);
        if (job is null || job.Principal != principal || job.Team != team)
        {
            return new CancelOutcome(null, false, false);
        }
        if (job.Status != JobStatus.NeedsReconciliation)
        {
            return new CancelOutcome(job, false, false);
        }
        var checkPeers = requireIdlePeers || requireIdlePeersIfUnfenced
            && Scalar(connection, tx, "SELECT session_fenced FROM jobs WHERE job_id=$id", ("$id", jobId)) == 0;
        if (checkPeers && Scalar(connection, tx,
            $"""
            SELECT count(*) FROM jobs WHERE status IN ('queued','running') AND job_id IN ({SessionPeers})
              AND NOT (parent_job_id=$id AND instr(options, ';defer=1')>0)
            """, ("$id", jobId)) > 0)
        {
            return new CancelOutcome(job, false, false, PeerActive: true);
        }
        var now = Now();
        Execute(connection, tx, "UPDATE runs SET state='cancelled', reason_code='stopped', finished_at=$now WHERE job_id=$id AND generation=(SELECT max(generation) FROM runs WHERE job_id=$id)",
            ("$id", jobId), ("$now", now));
        Execute(connection, tx, """
            UPDATE jobs SET status='cancelled', session_fenced=0, reason_code='stopped', updated_at=$now WHERE job_id=$id;
            INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'cancelled', $now);
            """, ("$id", jobId), ("$now", now));
        RecordStopVerified(connection, tx, jobId);
        CancelDeferredChildren(connection, tx, jobId);
        tx.Commit();
        return new CancelOutcome(GetJob(connection, null, jobId), false, true);
    });

    static bool CancelInTransaction(SqliteConnection connection, SqliteTransaction tx, JobRecord job, string reason)
    {
        if (job.Status is not (JobStatus.Queued or JobStatus.Running))
        {
            return false;
        }

        var now = Now();
        if (job.Status == JobStatus.Running)
        {
            Execute(connection, tx, "UPDATE runs SET state='cancelled', reason_code=$reason, finished_at=$now WHERE job_id=$id AND state='started'",
                ("$id", job.JobId), ("$now", now), ("$reason", reason));
        }
        else
        {
            Execute(connection, tx, "UPDATE dispatch_intents SET state='attempted' WHERE job_id=$id AND state='unattempted'", ("$id", job.JobId));
        }

        Execute(connection, tx, """
            UPDATE jobs SET session_fenced=max(session_fenced, status='running'), status='cancelled', reason_code=$reason, updated_at=$now WHERE job_id=$id;
            INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'cancelled', $now);
            """, ("$id", job.JobId), ("$now", now), ("$reason", reason));
        return true;
    }

    /// <summary>Cancels every queued job whose queue deadline has passed; returns their ids.</summary>
    public IReadOnlyList<string> ExpireQueued() => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var now = Now();
        var expired = new List<string>();
        using (var select = Command(connection, tx, ExpiredQueuedSql, ("$now", now)))
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                expired.Add(reader.GetString(0));
            }
        }

        foreach (var jobId in expired)
        {
            Execute(connection, tx, """
                UPDATE dispatch_intents SET state='attempted' WHERE job_id=$id AND state='unattempted';
                UPDATE jobs SET status='cancelled', reason_code='queue_ttl', updated_at=$now WHERE job_id=$id;
                INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'cancelled', $now);
                """, ("$id", jobId), ("$now", now));
        }

        tx.Commit();
        return (IReadOnlyList<string>)expired;
    });

    bool Finish(RunRef run, string runState, string jobStatus, string? reason, string? result, string eventKind, string? checkpoint, bool turnEnded = false) =>
        Write(connection =>
        {
            using var tx = connection.BeginTransaction(deferred: false);
            var now = Now();
            var runUpdated = Execute(connection, tx, """
                UPDATE runs SET state=$state, reason_code=$reason, finished_at=$now
                WHERE run_id=$run AND job_id=$id AND generation=$gen AND correlation=$corr AND state='started'
                  AND generation = (SELECT max(generation) FROM runs WHERE job_id=$id)
                """,
                ("$state", runState), ("$reason", reason), ("$now", now), ("$run", run.RunId),
                ("$id", run.JobId), ("$gen", run.Generation), ("$corr", run.Correlation));
            if (runUpdated != 1)
            {
                return false;
            }

            var jobUpdated = Execute(connection, tx, """
                UPDATE jobs SET status=$status, session_fenced=max(session_fenced, $status='needs_reconciliation'), reason_code=$reason, result_text=$result, updated_at=$now
                WHERE job_id=$id AND status='running';
                """,
                ("$status", jobStatus), ("$reason", reason), ("$result", result), ("$now", now), ("$id", run.JobId));
            if (jobUpdated != 1)
            {
                return false;
            }

            Execute(connection, tx,
                "INSERT INTO events(job_id, run_id, kind, created_at) VALUES ($id, $run, $kind, $now)",
                ("$id", run.JobId), ("$run", run.RunId), ("$kind", eventKind), ("$now", now));
            if (turnEnded)
            {
                Execute(connection, tx, "INSERT INTO events(job_id,run_id,kind,created_at) VALUES ($id,$run,'turn_ended',$now)",
                    ("$id", run.JobId), ("$run", run.RunId), ("$now", now));
            }
            if (checkpoint is not null)
            {
                checkpoints.Hit(checkpoint);
            }

            tx.Commit();
            return true;
        });

    /// <summary>
    /// Startup recovery: every started attempt without committed completion is
    /// uncertain and is quarantined; nothing is re-queued.
    /// </summary>
    public IReadOnlyList<string> QuarantineUncertainAttempts() => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var jobs = new List<string>();
        using (var select = Command(connection, tx, "SELECT job_id FROM runs WHERE state='started'"))
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                jobs.Add(reader.GetString(0));
            }
        }

        var now = Now();
        foreach (var jobId in jobs)
        {
            Execute(connection, tx, """
                UPDATE runs SET state='needs_reconciliation', reason_code='daemon_restart_uncertain', finished_at=$now
                WHERE job_id=$id AND state='started';
                UPDATE jobs SET status='needs_reconciliation', session_fenced=1, reason_code='daemon_restart_uncertain', updated_at=$now
                WHERE job_id=$id AND status='running';
                INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'needs_reconciliation', $now);
                """,
                ("$id", jobId), ("$now", now));
        }

        tx.Commit();
        return (IReadOnlyList<string>)jobs;
    });

    /// <summary>Includes attempts quarantined by an earlier startup that died before reattachment.</summary>
    public IReadOnlyList<string> RestartCandidates() => Read(connection =>
    {
        using var command = Command(connection, null, """
            SELECT job_id FROM jobs WHERE status='needs_reconciliation' AND reason_code='daemon_restart_uncertain'
            ORDER BY accepted_at, job_id
            """);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) { ids.Add(reader.GetString(0)); }
        return (IReadOnlyList<string>)ids;
    });

    /// <summary>Terminal jobs still fenced, e.g. by the ownership record of a pane retained across restart.</summary>
    public IReadOnlyList<string> FencedTerminalJobs() => Read(connection =>
    {
        using var command = Command(connection, null,
            "SELECT job_id FROM jobs WHERE session_fenced=1 AND status IN ('completed','cancelled','failed') ORDER BY accepted_at, job_id");
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) { ids.Add(reader.GetString(0)); }
        return (IReadOnlyList<string>)ids;
    });

    /// <summary>
    /// Release a terminal job's restart fence after its pane was verified idle or proven gone.
    /// Refused if the job or its session changed, any turn in that session is unresolved, or
    /// stop_agent ever fenced the job: only the ownership-record fence of a restart is released.
    /// </summary>
    public bool ReleaseRestartFence(string jobId, string? sessionId) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        if (Scalar(connection, tx, $"SELECT count(*) FROM jobs WHERE status IN ('running','needs_reconciliation') AND job_id IN ({SessionPeers})",
                ("$id", jobId)) > 0
            || Scalar(connection, tx, "SELECT count(*) FROM events WHERE job_id=$id AND kind='stop_fenced'", ("$id", jobId)) > 0
            || sessionId is not null && Scalar(connection, tx, """
                SELECT (SELECT count(*) FROM native_claude_attempts WHERE session_id=$session AND state IN ('posting','posted','received'))
                     + (SELECT count(*) FROM native_codex_attempts WHERE thread_id=$session AND state IN ('sent','received'))
                """, ("$session", sessionId)) > 0)
        {
            return false;
        }
        var updated = Execute(connection, tx, """
            UPDATE jobs SET session_fenced=0 WHERE job_id=$id AND session_fenced=1
              AND status IN ('completed','cancelled','failed') AND session_id IS $session
            """, ("$id", jobId), ("$session", sessionId));
        if (updated != 1) { return false; }
        tx.Commit();
        return true;
    });

    /// <summary>
    /// Restore one verified live interactive attempt without replaying its prompt.
    /// A native follow-up turn runs in <paramref name="paneOwner"/>'s pane; its rebound record no longer fences that job.
    /// </summary>
    public bool ReattachQuarantined(RunRef run, string? paneOwner = null) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var updated = Execute(connection, tx, """
            UPDATE runs SET state='started', reason_code=NULL, finished_at=NULL
            WHERE run_id=$run AND job_id=$id AND generation=$gen AND correlation=$corr
              AND state='needs_reconciliation' AND reason_code='daemon_restart_uncertain'
            """, ("$run", run.RunId), ("$id", run.JobId), ("$gen", run.Generation), ("$corr", run.Correlation));
        if (updated != 1) { return false; }
        RearmWake(connection, tx, run.JobId);
        updated = Execute(connection, tx, """
            UPDATE jobs SET status='running', session_fenced=0, reason_code=NULL, updated_at=$now
            WHERE job_id=$id AND status='needs_reconciliation' AND reason_code='daemon_restart_uncertain'
            """, ("$id", run.JobId), ("$now", Now()));
        if (updated != 1) { return false; }
        if (NativeInterrupt(connection, tx, run.JobId) is not null)
        {
            Execute(connection, tx, "UPDATE jobs SET session_fenced=1,reason_code='native_interrupt_pending' WHERE job_id=$id", ("$id", run.JobId));
        }
        Execute(connection, tx, "INSERT INTO events(job_id, run_id, kind, created_at) VALUES ($id, $run, 'running', $now)",
            ("$id", run.JobId), ("$run", run.RunId), ("$now", Now()));
        if (paneOwner is not null)
        {
            Execute(connection, tx, "UPDATE jobs SET session_fenced=0 WHERE job_id=$owner AND status IN ('completed','cancelled','failed')",
                ("$owner", paneOwner));
        }
        tx.Commit();
        return true;
    });

    /// <summary>
    /// No owned agent could be rebound after restart; release this job's fence. With
    /// <paramref name="releaseNative"/>, a native turn whose pane is proven gone can no longer
    /// be presented, so its attempt stops holding the session and cannot settle later.
    /// </summary>
    public bool FailUnattached(string jobId, bool releaseNative = false) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var pending = releaseNative && NativeInterrupt(connection, tx, jobId) is not null;
        // A ticket-page message whose prompt was provably never written is queued again, one time.
        if (!releaseNative && Execute(connection, tx, """
                UPDATE jobs SET status='queued', session_fenced=0, reason_code=NULL, updated_at=$now
                WHERE job_id=$id AND status='needs_reconciliation' AND reason_code='daemon_restart_uncertain'
                  AND instr(options,';hold_native=1')>0
                  AND NOT EXISTS (SELECT 1 FROM runs WHERE job_id=$id AND acked=1)
                  AND NOT EXISTS (SELECT 1 FROM events WHERE job_id=$id AND kind IN ('prompt_sending','prompt_requeued'))
                  AND NOT EXISTS (SELECT 1 FROM native_claude_attempts WHERE job_id=$id)
                  AND NOT EXISTS (SELECT 1 FROM native_codex_attempts WHERE job_id=$id)
                """, ("$id", jobId), ("$now", Now())) == 1)
        {
            Execute(connection, tx, """
                UPDATE runs SET state='failed', reason_code='daemon_restart_agent_gone'
                WHERE job_id=$id AND state='needs_reconciliation';
                UPDATE dispatch_intents SET state='unattempted' WHERE job_id=$id;
                INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'prompt_requeued', $now);
                """, ("$id", jobId), ("$now", Now()));
            RearmWake(connection, tx, jobId);
            tx.Commit();
            return true;
        }
        var updated = Execute(connection, tx, """
            UPDATE jobs SET status='failed', session_fenced=0, reason_code='daemon_restart_agent_gone', result_text=NULL, updated_at=$now
            WHERE job_id=$id AND status='needs_reconciliation' AND (reason_code='daemon_restart_uncertain' OR $pending=1)
            """, ("$id", jobId), ("$now", Now()), ("$pending", pending ? 1 : 0));
        if (updated != 1) { return false; }
        Execute(connection, tx, """
            UPDATE runs SET state='failed', reason_code='daemon_restart_agent_gone'
            WHERE job_id=$id AND state='needs_reconciliation' AND reason_code='daemon_restart_uncertain';
            INSERT INTO events(job_id, kind, created_at) VALUES ($id, 'failed', $now);
            """, ("$id", jobId), ("$now", Now()));
        if (releaseNative)
        {
            ResolveNativeInterrupt(connection, tx, jobId, "native_interrupt_closed");
            Execute(connection, tx, """
                UPDATE native_claude_attempts SET state='released' WHERE job_id=$id AND state IN ('posting','posted','received');
                UPDATE native_codex_attempts SET state='released' WHERE job_id=$id AND state IN ('sent','received');
                """, ("$id", jobId));
        }
        tx.Commit();
        return true;
    });

    /// <summary>
    /// Run markers whose backend processes may have outlived daemon death,
    /// including runs that died before their PID was recorded.
    /// </summary>
    public IReadOnlyList<string> GetInterruptedRunCorrelations() => Read(connection =>
    {
        using var command = Command(connection, null, """
            SELECT correlation FROM runs
            WHERE state IN ('started','cancelled') OR (state='needs_reconciliation' AND reason_code='daemon_restart_uncertain')
            """);
        using var reader = command.ExecuteReader();
        var correlations = new List<string>();
        while (reader.Read())
        {
            correlations.Add(reader.GetString(0));
        }

        return (IReadOnlyList<string>)correlations;
    });

    public JobRecord? GetJob(string jobId) => Read(connection => GetJob(connection, null, jobId));

    /// <summary>
    /// A job that an agent started through its nested bridge keeps the id of the top job in the event
    /// <c>managed_root:&lt;id&gt;</c>. The binding key of the lead session loses it when the nested team closes.
    /// </summary>
    static void RecordManagedRoot(SqliteConnection connection, SqliteTransaction tx, string jobId, string? leadSessionId,
        string? parentJobId, string now)
    {
        const string prefix = "managed_root:";
        string? RootOf(string id) => TextValue(connection, tx,
            "SELECT substr(kind, 14) FROM events WHERE job_id=$id AND kind LIKE 'managed_root:%' LIMIT 1", ("$id", id));
        var binding = leadSessionId is null ? null
            : TextValue(connection, tx, "SELECT binding_key FROM lead_sessions WHERE session_id=$id", ("$id", leadSessionId));
        var root = binding is not null && binding.StartsWith("managed-child:", StringComparison.Ordinal)
            ? RootOf(binding["managed-child:".Length..]) ?? binding["managed-child:".Length..]
            : parentJobId is null ? null : RootOf(parentJobId);
        if (root is null) { return; }
        Execute(connection, tx, "INSERT INTO events(job_id, kind, created_at) VALUES ($id, $kind, $now)",
            ("$id", jobId), ("$kind", prefix + root), ("$now", now));
    }

    /// <summary>Used after an interrupt to catch a queued child stopped before Esc finished.</summary>
    public bool HasQueuedFollowUp(string parentJobId) => Read(connection =>
        Scalar(connection, null, "SELECT count(*) FROM jobs WHERE parent_job_id=$id AND status='queued'", ("$id", parentJobId)) > 0);

    /// <summary>Newest first, scoped to one principal/team.</summary>
    static readonly string[] FinishedStatuses = ["completed", "failed", "cancelled"];

    /// <summary>
    /// Console "clear finished": marks archived every job of a follow-up chain whose members are all
    /// completed/failed/cancelled. A chain with any queued, running or needs_reconciliation member stays visible.
    /// Returns the number of jobs newly archived (or that would be, for a dry run).
    /// </summary>
    public int ArchiveFinished(string principal, string team, bool dryRun) => Write(connection =>
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var rows = new List<(string Id, string? Parent, string Status, bool Archived)>();
        using (var command = Command(connection, tx, """
            SELECT job_id, parent_job_id, status, archived_at IS NOT NULL FROM jobs
            WHERE (principal=$p AND team=$t) OR (principal='prfactory' AND team='connector')
            """, ("$p", principal), ("$t", team)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) { rows.Add((reader.GetString(0), NullableText(reader, 1), reader.GetString(2), reader.GetBoolean(3))); }
        }
        var parents = rows.ToDictionary(r => r.Id, r => r.Parent);
        string RootOf(string id)
        {
            for (var hops = 0; hops < 10_000 && parents.TryGetValue(id, out var parent) && parent is not null && parents.ContainsKey(parent); hops++) { id = parent; }
            return id;
        }
        var chains = rows.GroupBy(r => RootOf(r.Id)).Where(g => g.All(r => FinishedStatuses.Contains(r.Status)));
        var ids = chains.SelectMany(g => g).Where(r => !r.Archived).Select(r => r.Id).ToArray();
        if (!dryRun && ids.Length > 0)
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            foreach (var id in ids) { Execute(connection, tx, "UPDATE jobs SET archived_at=$now WHERE job_id=$id AND archived_at IS NULL", ("$now", now), ("$id", id)); }
        }
        tx.Commit();
        return ids.Length;
    });

    /// <summary>A new follow-up un-archives its whole chain, so a revived conversation reappears with its history.</summary>
    static void UnarchiveChain(SqliteConnection connection, SqliteTransaction tx, string jobId) => Execute(connection, tx, """
        WITH RECURSIVE up(id, parent) AS (
            SELECT job_id, parent_job_id FROM jobs WHERE job_id=$id
            UNION SELECT j.job_id, j.parent_job_id FROM jobs j JOIN up ON j.job_id=up.parent),
        down(id) AS (
            SELECT id FROM up WHERE parent IS NULL
            UNION SELECT j.job_id FROM jobs j JOIN down ON j.parent_job_id=down.id)
        UPDATE jobs SET archived_at=NULL WHERE archived_at IS NOT NULL AND job_id IN (SELECT id FROM down)
        """, ("$id", jobId));

    public IReadOnlyList<JobRecord> ListJobs(string principal, string team, int limit) => Read(connection =>
    {
        using var command = Command(connection, null,
            $"SELECT {JobColumns} FROM jobs j WHERE j.principal=$p AND j.team=$t ORDER BY j.accepted_at DESC, j.rowid DESC LIMIT $n",
            ("$p", principal), ("$t", team), ("$n", limit));
        using var reader = command.ExecuteReader();
        var jobs = new List<JobRecord>();
        while (reader.Read())
        {
            jobs.Add(ReadJob(reader));
        }

        return (IReadOnlyList<JobRecord>)jobs;
    });

    /// <summary>The jobs whose cwd is this directory or is below it.</summary>
    public IReadOnlyList<JobRecord> GetJobsUnder(string directory) => Read(connection =>
    {
        using var command = Command(connection, null,
            $"SELECT {JobColumns} FROM jobs j WHERE j.cwd=$d OR substr(j.cwd,1,length($d)+1)=$d||$s",
            ("$d", directory), ("$s", Path.DirectorySeparatorChar.ToString()));
        using var reader = command.ExecuteReader();
        var jobs = new List<JobRecord>();
        while (reader.Read()) { jobs.Add(ReadJob(reader)); }
        return (IReadOnlyList<JobRecord>)jobs;
    });

    public IReadOnlyList<JobRecord> GetJobsByWorktreePath(string path) => Read(connection =>
    {
        using var command = Command(connection, null, $"SELECT {JobColumns} FROM jobs j WHERE j.worktree_path=$p", ("$p", path));
        using var reader = command.ExecuteReader();
        var jobs = new List<JobRecord>();
        while (reader.Read()) { jobs.Add(ReadJob(reader)); }
        return (IReadOnlyList<JobRecord>)jobs;
    });

    /// <summary>Worktree and origin checkout of every job that was accepted as effectively sandboxed (ADR 0013), for daemon git hardening after a restart.</summary>
    public IReadOnlyList<(string WorktreePath, string? Cwd)> SandboxedWorktrees() => Read(connection =>
    {
        using var command = Command(connection, null,
            "SELECT DISTINCT worktree_path, cwd FROM jobs WHERE worktree_path IS NOT NULL AND options LIKE '%;sandbox_effective=1%'");
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string?)>();
        while (reader.Read()) { rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1))); }
        return (IReadOnlyList<(string, string?)>)rows;
    });

    public IReadOnlyList<EventRecord> GetEvents(string jobId) => Read(connection =>
    {
        using var command = Command(connection, null, "SELECT seq, job_id, run_id, kind FROM events WHERE job_id=$id ORDER BY seq", ("$id", jobId));
        using var reader = command.ExecuteReader();
        var events = new List<EventRecord>();
        while (reader.Read())
        {
            events.Add(new EventRecord(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3)));
        }

        return (IReadOnlyList<EventRecord>)events;
    });

    public void RecordStartup(RunRef run, string phase) => Write(connection =>
    {
        var column = phase switch { "ready" => "ready_at", "submitted" => "submitted_at", _ => throw new ArgumentOutOfRangeException(nameof(phase)) };
        using var tx = connection.BeginTransaction(deferred: false);
        Execute(connection, tx, $"UPDATE runs SET {column}=coalesce({column}, $at) WHERE run_id=$run AND job_id=$id AND generation=$gen AND correlation=$corr AND state='started'",
            ("$at", DateTimeOffset.UtcNow.ToString("O")), ("$run", run.RunId), ("$id", run.JobId), ("$gen", run.Generation), ("$corr", run.Correlation));
        tx.Commit();
        return 0;
    });

    public IReadOnlyList<RunRecord> GetRuns(string jobId) => Read(connection =>
    {
        using var command = Command(connection, null,
            "SELECT run_id, generation, correlation, state, acked, backend_pid, reason_code, started_at, ready_at, submitted_at, acknowledged_at, finished_at FROM runs WHERE job_id=$id ORDER BY generation", ("$id", jobId));
        using var reader = command.ExecuteReader();
        var runs = new List<RunRecord>();
        while (reader.Read())
        {
            runs.Add(new RunRecord(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4) != 0, reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6))
            {
                StartedAt = reader.GetString(7),
                ReadyAt = reader.IsDBNull(8) ? null : reader.GetString(8),
                SubmittedAt = reader.IsDBNull(9) ? null : reader.GetString(9),
                AcknowledgedAt = reader.IsDBNull(10) ? null : reader.GetString(10),
                FinishedAt = reader.IsDBNull(11) ? null : reader.GetString(11),
            });
        }

        return (IReadOnlyList<RunRecord>)runs;
    });

    /// <summary>
    /// One output-bounded keyset page of a principal/team's jobs, newest job ID first
    /// by default, or newest activity first for the web overview.
    /// A single read-only statement: it takes no write lock and changes no row,
    /// intent, event or cursor. Each call is an independent committed read (live
    /// keyset, not a snapshot). No `(principal, team, job_id)` index exists, so DB
    /// work still grows with the caller's total jobs; only the returned rows are capped.
    /// </summary>
    public IReadOnlyList<JobSummaryRecord> ListJobs(string principal, string team, string? status, string? backend, string? since, string? beforeJobId, int take,
        string? leadSessionId = null, string? workspace = null, bool orderByActivity = false, bool includeConnector = false, bool unreadOnly = false, bool excludeArchived = false) => Read(connection =>
    {
        using var command = Command(connection, null, """
            SELECT j.job_id, j.status, j.reason_code, (SELECT count(*) FROM runs r WHERE r.job_id = j.job_id), j.accepted_at, j.updated_at, j.worktree_path, j.worktree_branch,
                   j.backend, j.session_id, j.parent_job_id, j.lead_session_id, j.target_agent, j.options,
                   (SELECT s.workspace FROM lead_sessions s WHERE s.session_id=j.lead_session_id AND s.closed_at IS NULL), j.cwd, j.principal='prfactory' AND j.team='connector',
                   (SELECT s.display_name FROM lead_sessions s WHERE s.session_id=j.lead_session_id AND s.closed_at IS NULL),
                   (SELECT m.work_item_id FROM prfactory_members m WHERE m.job_id=j.job_id LIMIT 1),
                   j.status IN ('completed','failed','needs_reconciliation','cancelled')
                       AND EXISTS (SELECT 1 FROM wake_jobs w WHERE w.job_id=j.job_id AND w.read_at IS NULL),
                   (SELECT coalesce(max(e.seq),0) FROM events e WHERE e.job_id=j.job_id),
                   j.archived_at IS NOT NULL
            FROM jobs j
            WHERE ((j.principal=$p AND j.team=$t) OR ($connector=1 AND j.principal='prfactory' AND j.team='connector'))
              AND ($archived=0 OR j.archived_at IS NULL)
              -- A malformed pre-release row must not break this page or its cursor.
              AND typeof(j.job_id)='text' AND typeof(j.status)='text'
              AND typeof(j.accepted_at)='text' AND typeof(j.updated_at)='text'
              AND typeof(j.backend)='text' AND typeof(j.target_agent)='text'
              AND typeof(j.options)='text'
              AND ($lead IS NULL OR j.lead_session_id=$lead OR ($workspace IS NOT NULL AND j.lead_session_id IN (SELECT session_id FROM lead_sessions WHERE workspace=$workspace)))
              AND ($status IS NULL OR j.status=$status)
              AND ($backend IS NULL OR j.backend=$backend)
              AND ($since IS NULL OR j.accepted_at >= $since)
              AND ($unread=0 OR (j.status IN ('completed','failed','needs_reconciliation','cancelled')
                   AND EXISTS (SELECT 1 FROM wake_jobs w WHERE w.job_id=j.job_id AND w.read_at IS NULL)))
              AND ($before IS NULL OR ($activity=0 AND j.job_id < $before)
                OR ($activity=1 AND (j.updated_at < (SELECT updated_at FROM jobs WHERE job_id=$before)
                  OR (j.updated_at = (SELECT updated_at FROM jobs WHERE job_id=$before) AND j.job_id < $before))))
            ORDER BY CASE WHEN $activity=1 THEN j.updated_at ELSE j.job_id END DESC, j.job_id DESC
            LIMIT $take
            """,
            ("$p", principal), ("$t", team), ("$connector", includeConnector ? 1 : 0), ("$lead", leadSessionId), ("$workspace", workspace), ("$status", status), ("$backend", backend), ("$since", since), ("$unread", unreadOnly ? 1 : 0), ("$archived", excludeArchived ? 1 : 0), ("$before", beforeJobId), ("$activity", orderByActivity ? 1 : 0), ("$take", take));
        using var reader = command.ExecuteReader();
        var jobs = new List<JobSummaryRecord>();
        while (reader.Read())
        {
            jobs.Add(new JobSummaryRecord(reader.GetString(0), reader.GetString(1), NullableText(reader, 2),
                reader.GetInt32(3), reader.GetString(4), reader.GetString(5))
            {
                WorktreePath = NullableText(reader, 6),
                WorktreeBranch = NullableText(reader, 7),
                Backend = reader.GetString(8),
                SessionId = NullableText(reader, 9),
                ParentJobId = NullableText(reader, 10),
                LeadSessionId = NullableText(reader, 11),
                TargetAgent = reader.GetString(12),
                Options = NullableText(reader, 13),
                LeadWorkspace = NullableText(reader, 14),
                Cwd = NullableText(reader, 15),
                Connector = reader.GetBoolean(16),
                LeadName = NullableText(reader, 17),
                WorkItemId = NullableText(reader, 18),
                Unread = reader.GetBoolean(19),
                Revision = reader.GetInt64(20),
                Archived = reader.GetBoolean(21),
            });
        }

        return (IReadOnlyList<JobSummaryRecord>)jobs;
    });

    /// <summary>Whether a lead owns this job for scoped wake acknowledgments.</summary>
    public bool LeadOwnsJob(string jobId, string leadSessionId) => Read(connection =>
        Scalar(connection, null, "SELECT count(*) FROM jobs WHERE job_id=$id AND lead_session_id=$lead",
            ("$id", jobId), ("$lead", leadSessionId)) == 1);

    public long CountUnattemptedIntents() => Read(connection => Scalar(connection, null, "SELECT count(*) FROM dispatch_intents WHERE state='unattempted'"));

    static JobRecord? GetJob(SqliteConnection connection, SqliteTransaction? tx, string jobId) =>
        QuerySingle(connection, tx, $"SELECT {JobColumns}, j.fingerprint FROM jobs j WHERE j.job_id=$id", ("$id", jobId))?.Job;

    static (JobRecord Job, string Fingerprint)? QuerySingle(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        using var command = Command(connection, tx, sql, parameters);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return (ReadJob(reader), reader.GetString(21));
    }

    static JobRecord ReadJob(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
        reader.GetString(5), reader.GetString(6), reader.GetString(7),
        NullableString(reader, 8), NullableString(reader, 9), reader.GetInt32(10),
        reader.GetString(11), NullableString(reader, 12), NullableString(reader, 13), NullableString(reader, 14))
    {
        WorktreePath = NullableString(reader, 15),
        WorktreeBranch = NullableString(reader, 16),
        WorktreeBase = NullableString(reader, 17),
        TimeoutSeconds = reader.IsDBNull(18) ? null : reader.GetInt32(18),
        Revision = reader.GetInt64(19),
        WorktreeCommonDir = NullableString(reader, 20),
    };

    static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    static string? NullableText(SqliteDataReader reader, int ordinal) => !reader.IsDBNull(ordinal) && reader.GetFieldType(ordinal) == typeof(string)
        ? reader.GetString(ordinal) : null;

    static long Scalar(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        using var command = Command(connection, tx, sql, parameters);
        return (long)command.ExecuteScalar()!;
    }

    static string? TextValue(SqliteConnection connection, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, tx, sql, parameters);
        return command.ExecuteScalar() as string;
    }

    static int Execute(SqliteConnection connection, SqliteTransaction tx, string sql, params (string, object?)[] parameters)
    {
        using var command = Command(connection, tx, sql, parameters);
        return command.ExecuteNonQuery();
    }

    static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    static string Now() => DateTimeOffset.UtcNow.ToString("O");

    T Write<T>(Func<SqliteConnection, T> operation) => Run(operation);

    T Read<T>(Func<SqliteConnection, T> operation) => Run(operation);

    T Run<T>(Func<SqliteConnection, T> operation)
    {
        try
        {
            using var connection = database.OpenConnection();
            return operation(connection);
        }
        catch (SqliteException ex)
        {
            throw StorageException.From(ex, database.Path);
        }
    }
}
