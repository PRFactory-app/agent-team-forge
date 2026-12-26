using Microsoft.Data.Sqlite;

namespace AgentTeamForge.DAL.Features.Jobs;

public static class PRFactoryMessageState
{
    public const string Waiting = "waiting";
    public const string Starting = "starting";
    public const string Started = "started";
    public const string NotDelivered = "notDelivered";
}

/// <summary>One ticket-page message and what happened to it.</summary>
public sealed record PRFactoryMessage(Guid CommandId, string Member, bool Interrupt, string? MessageJob, string? InterruptedJob,
    string State, string? Reason, long Revision, long ReportedRevision, DateTimeOffset CreatedAt)
{
    public bool Final => State is PRFactoryMessageState.Started or PRFactoryMessageState.NotDelivered;
}

public sealed partial class PRFactoryTeamStore
{
    const string MessageColumns = "command_id,member,interrupt,message_job,interrupted_job,state,reason,revision,reported_revision,created_at";

    /// <summary>Creates the row when the message is first handled; later calls return the stored row.</summary>
    public PRFactoryMessage EnsureMessage(string server, Guid id, Guid commandId, string member, bool interrupt, DateTimeOffset now)
    {
        MessageWrite(server, id, commandId,
            "INSERT OR IGNORE INTO prfactory_messages(server,work_item_id,command_id,member,interrupt,state,created_at) VALUES ($server,$id,$command,$member,$interrupt,'waiting',$now)",
            ("$member", member), ("$interrupt", interrupt ? 1 : 0), ("$now", now.ToString("O")));
        return Message(server, id, commandId)!;
    }

    public PRFactoryMessage? Message(string server, Guid id, Guid commandId) =>
        Messages(server, id, "command_id=$command", ("$command", commandId.ToString("D"))).SingleOrDefault();

    /// <summary>Messages with no final state, and messages whose last state the server has not accepted.</summary>
    public IReadOnlyList<PRFactoryMessage> OpenMessages(string server, Guid id) =>
        Messages(server, id, "(state IN ('waiting','starting') OR reported_revision<revision)");

    public IReadOnlyList<PRFactoryMessage> AllMessages(string server, Guid id) => Messages(server, id, "1");

    /// <summary>Accepted managed messages whose turn has not started. External messages have no job and do not count.</summary>
    /// <remarks>A failed turn does not count: its delivery can stay unresolved, and the failure decides the phase.</remarks>
    public bool HasUndeliveredMessage(string server, Guid id) => Messages(server, id,
        "state IN ('waiting','starting') AND message_job IS NOT NULL AND message_job NOT IN (SELECT job_id FROM jobs WHERE status='failed')").Count > 0;

    public void SetMessageJob(string server, Guid id, Guid commandId, string jobId) => MessageWrite(server, id, commandId,
        "UPDATE prfactory_messages SET message_job=$job WHERE server=$server AND work_item_id=$id AND command_id=$command",
        ("$job", jobId));

    public void SetInterruptedJob(string server, Guid id, Guid commandId, string jobId) => MessageWrite(server, id, commandId,
        "UPDATE prfactory_messages SET interrupted_job=$job WHERE server=$server AND work_item_id=$id AND command_id=$command",
        ("$job", jobId));

    /// <summary>A change of state or reason gets a new revision; a final state never changes.</summary>
    public void SetMessageState(string server, Guid id, Guid commandId, string state, string? reason) => MessageWrite(server, id, commandId,
        """
        UPDATE prfactory_messages SET state=$state, reason=$reason, revision=revision+1
        WHERE server=$server AND work_item_id=$id AND command_id=$command
          AND state NOT IN ('started','notDelivered') AND (state<>$state OR reason IS NOT $reason)
        """, ("$state", state), ("$reason", (object?)reason ?? DBNull.Value));

    public void MarkMessageReported(string server, Guid id, Guid commandId, long revision) => MessageWrite(server, id, commandId,
        "UPDATE prfactory_messages SET reported_revision=max(reported_revision,$revision) WHERE server=$server AND work_item_id=$id AND command_id=$command",
        ("$revision", revision));

    /// <summary>
    /// The newest run of a turn: whether the backend confirmed it, whether ATF started a process for it,
    /// and whether the write of its prompt started and ended.
    /// </summary>
    public (bool Acked, bool HasProcess, bool PromptSending, bool PromptSent)? LatestRun(string jobId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT acked,backend_pid IS NOT NULL,
                EXISTS (SELECT 1 FROM events e WHERE e.job_id=r.job_id AND e.run_id=r.run_id AND e.kind='prompt_sending'),
                EXISTS (SELECT 1 FROM events e WHERE e.job_id=r.job_id AND e.run_id=r.run_id AND e.kind='prompt_sent')
            FROM runs r WHERE job_id=$job ORDER BY generation DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$job", jobId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt32(0) != 0, reader.GetInt32(1) != 0, reader.GetInt32(2) != 0, reader.GetInt32(3) != 0) : null;
    }

    public bool IsSessionFencedJob(string jobId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_fenced FROM jobs WHERE job_id=$job";
        command.Parameters.AddWithValue("$job", jobId);
        return command.ExecuteScalar() is long fenced && fenced != 0;
    }

    /// <summary>
    /// Maps a message turn at the position of the first member turn that now waits behind it (else at the end),
    /// and shifts that turn and the later ones by one. A second call for the same job changes nothing.
    /// </summary>
    public void RecordMemberBefore(string server, Guid id, string member, string jobId)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        SqliteCommand Command(string sql)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$server", server);
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.Parameters.AddWithValue("$member", member);
            command.Parameters.AddWithValue("$job", jobId);
            return command;
        }
        const string Scope = "server=$server AND work_item_id=$id AND member=$member";
        using (var existing = Command($"SELECT count(*) FROM prfactory_members WHERE {Scope} AND job_id=$job"))
        {
            if ((long)existing.ExecuteScalar()! > 0) { return; }
        }
        long? behind;
        using (var next = Command("""
            SELECT min(m.turn) FROM prfactory_members m JOIN jobs j ON j.job_id=m.job_id
            WHERE m.server=$server AND m.work_item_id=$id AND m.member=$member AND j.parent_job_id=$job
            """))
        {
            behind = next.ExecuteScalar() as long?;
        }
        long turn;
        if (behind is { } position)
        {
            turn = position;
            // Two steps: a single "turn + 1" collides with the primary key.
            using var shift = Command($"""
                UPDATE prfactory_members SET turn=-(turn+1) WHERE {Scope} AND turn>=$turn;
                UPDATE prfactory_members SET turn=-turn WHERE {Scope} AND turn<0;
                """);
            shift.Parameters.AddWithValue("$turn", position);
            shift.ExecuteNonQuery();
        }
        else
        {
            using var last = Command($"SELECT coalesce(max(turn),-1)+1 FROM prfactory_members WHERE {Scope}");
            turn = (long)last.ExecuteScalar()!;
        }
        using (var insert = Command("INSERT INTO prfactory_members(server,work_item_id,member,turn,job_id) VALUES ($server,$id,$member,$turn,$job)"))
        {
            insert.Parameters.AddWithValue("$turn", turn);
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    void MessageWrite(string server, Guid id, Guid commandId, string sql, params (string Name, object Value)[] values)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$server", server);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$command", commandId.ToString("D"));
        foreach (var (name, value) in values) { command.Parameters.AddWithValue(name, value); }
        command.ExecuteNonQuery();
    }

    List<PRFactoryMessage> Messages(string server, Guid id, string where, params (string Name, object Value)[] values)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {MessageColumns} FROM prfactory_messages WHERE server=$server AND work_item_id=$id AND {where} ORDER BY rowid";
        command.Parameters.AddWithValue("$server", server);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        foreach (var (name, value) in values) { command.Parameters.AddWithValue(name, value); }
        using var reader = command.ExecuteReader();
        var rows = new List<PRFactoryMessage>();
        while (reader.Read())
        {
            rows.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt32(2) != 0,
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7), reader.GetInt64(8),
                DateTimeOffset.Parse(reader.GetString(9), System.Globalization.CultureInfo.InvariantCulture)));
        }
        return rows;
    }
}
