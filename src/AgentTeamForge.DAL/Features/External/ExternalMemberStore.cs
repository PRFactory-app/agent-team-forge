using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.DAL.Features.Wake;
using Microsoft.Data.Sqlite;

namespace AgentTeamForge.DAL.Features.External;

public sealed record JoinTicket(string SessionId, string Name, string Token, DateTimeOffset ExpiresAt)
{
    public string JoinPrompt => $"Join my AgentTeamForge external team as {Name}. This team is separate from Codex built-in collaboration. Call mcp__agentteamforge__join_team(session_id=\"{SessionId}\", token=\"{Token}\"). Save member_token from the reply. In Codex Desktop, read CODEX_THREAD_ID and the absolute CODEX_HOME for this conversation (default $HOME/.codex), then call mcp__agentteamforge__external_set_wake(member_token=..., codex_thread_id=..., codex_home=...) to receive queue notices. Call mcp__agentteamforge__external_read(member_token=...) to read work, mcp__agentteamforge__external_send(member_token=..., text=...) to reply, and mcp__agentteamforge__leave_team(member_token=...) only when finished permanently.";
}
public sealed record JoinedMember(string SessionId, string Name, string MemberToken)
{
    public string JoinPrompt => $"Joined the AgentTeamForge external team as {Name}. This team is separate from Codex built-in collaboration. Save member_token from this response. Call mcp__agentteamforge__external_read(member_token=...) to read work, mcp__agentteamforge__external_send(member_token=..., text=...) to reply, and mcp__agentteamforge__leave_team(member_token=...) only when finished permanently.";
}
public sealed record ExternalMemberSummary(string LeadSessionId, string Name, string JoinedAt, string Workspace);
public sealed record ExternalMessage(long Seq, string From, string Text, string CreatedAt, bool? Truncated = null, int? FullLen = null)
{
    public string Ts => CreatedAt;
}
public sealed record ExternalInbox(IReadOnlyList<ExternalMessage> Messages, long NextSeq, bool HasMore,
    IReadOnlyDictionary<string, long>? Cursors = null, long? SenderSeq = null, int? UnreadCount = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ExternalMessage))]
internal sealed partial class ExternalMessageJson : JsonSerializerContext;

/// <summary>Ticket, membership and inbox transactions. A token only selects its own active membership.</summary>
public sealed class ExternalMemberStore(JobDatabase database)
{
    // The IPC response includes messages twice (inbox and flat MCP alias). Leave
    // room for both copies, the envelope, and an escaped MCP text projection.
    const int ReadPageBytes = 480 * 1024;
    static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();
    static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    /// <summary>Idempotently attach an MCP lead session to a team of the same ID.</summary>
    public bool EnsureMcpTeam(string sessionId, string workspace, DateTimeOffset now)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT count(*) FROM lead_sessions WHERE session_id=$session AND workspace=$workspace AND closed_at IS NULL";
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$workspace", workspace);
        if ((long)command.ExecuteScalar()! != 1)
        {
            return false;
        }

        command.CommandText = """
            INSERT OR IGNORE INTO external_teams(team_id,owner_key,lead_session_id,wake_key,created_at)
            SELECT session_id,'mcp:'||session_id,session_id,wake_key,$now FROM lead_sessions
            WHERE session_id=$session AND workspace=$workspace AND closed_at IS NULL
            """;
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.ExecuteNonQuery();
        command.CommandText = "SELECT count(*) FROM external_teams WHERE team_id=$session AND lead_session_id=$session AND closed_at IS NULL";
        var attached = (long)command.ExecuteScalar()! == 1;
        tx.Commit();
        return attached;
    }

    /// <summary>Create or recover a durable team for an in-daemon actor's stable owner key.</summary>
    public string? CreateActorTeam(string ownerKey, DateTimeOffset now)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT OR IGNORE INTO external_teams(team_id,owner_key,created_at) VALUES ($id,$owner,$now);
            SELECT team_id FROM external_teams WHERE owner_key=$owner AND closed_at IS NULL;
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$owner", ownerKey);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        var id = command.ExecuteScalar() as string;
        tx.Commit();
        return id;
    }

    public JoinTicket? CreateTicket(string teamId, string name, string note, DateTimeOffset now, TimeSpan ttl)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT count(*) FROM external_teams WHERE team_id=$team AND closed_at IS NULL";
        command.Parameters.AddWithValue("$team", teamId);
        if ((long)command.ExecuteScalar()! != 1)
        {
            return null;
        }

        command.CommandText = "SELECT name FROM external_members WHERE team_id=$team";
        var names = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                names.Add(reader.GetString(0));
            }
        }
        var reserved = name;
        for (var n = 2; names.Contains(reserved); n++)
        {
            var suffix = "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            reserved = name[..Math.Min(name.Length, 64 - suffix.Length)] + suffix;
        }
        var ticket = Secret();
        var expires = now + ttl;
        command.CommandText = """
            INSERT INTO external_members(member_id,team_id,name,note,ticket_hash,ticket_expires,created_at)
            VALUES ($id,$team,$name,$note,$hash,$expires,$now)
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$name", reserved);
        command.Parameters.AddWithValue("$note", note);
        command.Parameters.AddWithValue("$hash", Hash(ticket));
        command.Parameters.AddWithValue("$expires", expires.ToString("O"));
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        try { command.ExecuteNonQuery(); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { return null; }
        tx.Commit();
        return new JoinTicket(teamId, reserved, ticket, expires);
    }

    /// <summary>Replace an expired, never-used ticket for the same reserved member name.</summary>
    public JoinTicket? RenewExpiredTicket(string teamId, string name, DateTimeOffset now, TimeSpan ttl)
    {
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        var ticket = Secret();
        var expires = now + ttl;
        command.CommandText = """
            UPDATE external_members SET ticket_hash=$hash,ticket_expires=$expires
            WHERE team_id=$team AND name=$name AND ticket_used_at IS NULL AND left_at IS NULL AND ticket_expires<=$now
            AND EXISTS (SELECT 1 FROM external_teams t WHERE t.team_id=$team AND t.closed_at IS NULL)
            """;
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$hash", Hash(ticket));
        command.Parameters.AddWithValue("$expires", expires.ToString("O"));
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        return command.ExecuteNonQuery() == 1 ? new JoinTicket(teamId, name, ticket, expires) : null;
    }

    public bool HasLeft(string teamId, string name)
    {
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM external_members WHERE team_id=$team AND name=$name AND left_at IS NOT NULL";
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$name", name);
        return (long)command.ExecuteScalar()! > 0;
    }

    public (JoinedMember? Member, bool Left) Join(string teamId, string ticket, DateTimeOffset now)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var select = db.CreateCommand();
        select.Transaction = tx;
        select.CommandText = """
            SELECT m.name,m.ticket_used_at,m.token_hash,m.member_id,m.left_at,m.ticket_expires FROM external_members m JOIN external_teams t ON t.team_id=m.team_id
            WHERE m.team_id=$team AND m.ticket_hash=$hash
            AND t.closed_at IS NULL
            """;
        select.Parameters.AddWithValue("$team", teamId);
        select.Parameters.AddWithValue("$hash", Hash(ticket));
        select.Parameters.AddWithValue("$now", now.ToString("O"));
        string name;
        bool used;
        string? storedHash;
        string memberId;
        using (var reader = select.ExecuteReader())
        {
            if (!reader.Read())
            {
                return (null, false);
            }

            name = reader.GetString(0);
            used = !reader.IsDBNull(1);
            storedHash = reader.IsDBNull(2) ? null : reader.GetString(2);
            memberId = reader.GetString(3);
            if (!reader.IsDBNull(4))
            {
                return (null, true);
            }
            if (string.CompareOrdinal(reader.GetString(5), now.ToString("O")) <= 0)
            {
                return (null, false);
            }
        }

        // The ticket remains the recovery credential until expiry. Derivation makes a lost
        // join reply recoverable without storing a bearer token in plaintext; the private
        // member ID keeps a leaked ticket from deriving the token offline after expiry.
        var token = Hash("atf-member:" + memberId + ":" + ticket);
        if (used)
        {
            return (storedHash == Hash(token) ? new JoinedMember(teamId, name, token) : null, false);
        }
        using var update = db.CreateCommand();
        update.Transaction = tx;
        update.CommandText = """
            UPDATE external_members SET ticket_used_at=$now,token_hash=$token,active=1
            WHERE team_id=$team AND ticket_hash=$hash AND ticket_used_at IS NULL
            """;
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$team", teamId);
        update.Parameters.AddWithValue("$hash", Hash(ticket));
        update.Parameters.AddWithValue("$token", Hash(token));
        if (update.ExecuteNonQuery() != 1)
        {
            return (null, false);
        }

        tx.Commit();
        return (new JoinedMember(teamId, name, token), false);
    }

    // 0 = unknown/revoked, 1 = left now, 2 = already left.
    public (int State, string? Name) Leave(string token, DateTimeOffset now)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        // Revoked members get no more doorbells for mail they never read.
        command.CommandText = """
            UPDATE external_messages SET wake_key=NULL,read_at=$now WHERE read_at IS NULL
            AND recipient=(SELECT member_id FROM external_members WHERE token_hash=$hash AND active=1);
            UPDATE external_members SET active=0,left_at=$now,wake_key=NULL
            WHERE token_hash=$hash AND active=1;
            SELECT changes();
            """;
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$hash", Hash(token));
        if ((long)command.ExecuteScalar()! != 1)
        {
            command.CommandText = "SELECT name FROM external_members WHERE token_hash=$hash AND active=0 AND left_at IS NOT NULL";
            var previousName = command.ExecuteScalar() as string;
            return (previousName is null ? 0 : 2, previousName);
        }

        command.CommandText = "SELECT name FROM external_members WHERE token_hash=$hash";
        var name = command.ExecuteScalar() as string;
        tx.Commit();
        return (1, name);
    }

    public bool CloseTeam(string teamId, DateTimeOffset now)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "UPDATE external_teams SET closed_at=$now,wake_key=NULL WHERE team_id=$team AND closed_at IS NULL";
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        if (command.ExecuteNonQuery() != 1)
        {
            return false;
        }
        command.CommandText = """
            UPDATE external_members SET active=0,left_at=$now,wake_key=NULL
            WHERE team_id=$team AND left_at IS NULL;
            UPDATE external_messages SET wake_key=NULL,read_at=COALESCE(read_at,$now) WHERE team_id=$team;
            """;
        command.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    public bool RevokeMember(string teamId, string name, DateTimeOffset now)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE external_members SET active=0,left_at=$now,wake_key=NULL
            WHERE team_id=$team AND name=$name AND left_at IS NULL;
            UPDATE external_messages SET wake_key=NULL,read_at=$now WHERE read_at IS NULL
            AND recipient=(SELECT member_id FROM external_members WHERE team_id=$team AND name=$name);
            SELECT count(*) FROM external_members WHERE team_id=$team AND name=$name AND left_at IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        var revoked = (long)command.ExecuteScalar()! == 1;
        tx.Commit();
        return revoked;
    }

    public bool SendFromMember(string token, string text, DateTimeOffset now)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        var member = FindMember(db, tx, token);
        if (member is null)
        {
            return false;
        }

        if (!InsertLeadMessage(db, tx, member.Value.Team, member.Value.Name, text, now))
        {
            return false;
        }

        RelayToLinkedLead(db, tx, member.Value.Team, now);
        tx.Commit();
        return true;
    }

    // A PRFactory work item's actor team and the nested MCP session of its lead job (turn 0 is the follow-up root).
    const string LinkedLeads = """
        SELECT DISTINCT x.team_id,s.session_id FROM prfactory_external x
        JOIN prfactory_members p ON p.server=x.server AND p.work_item_id=x.work_item_id AND p.member='lead' AND p.turn=0
        JOIN lead_sessions s ON s.binding_key='managed-child:'||p.job_id AND s.closed_at IS NULL
        """;

    /// <summary>Copy an actor team's member replies into the linked work item lead's inbox, once each.</summary>
    public void RelayToLinkedLead(string actorTeamId, DateTimeOffset now)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        RelayToLinkedLead(db, tx, actorTeamId, now);
        tx.Commit();
    }

    static void RelayToLinkedLead(SqliteConnection db, SqliteTransaction tx, string actorTeamId, DateTimeOffset now)
    {
        foreach (var session in Linked(db, tx, "x.team_id", actorTeamId))
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            // The lead's own MCP team, as EnsureMcpTeam creates it; the copy takes its wake key for a native wake.
            command.CommandText = """
                INSERT OR IGNORE INTO external_teams(team_id,owner_key,lead_session_id,wake_key,created_at)
                SELECT session_id,'mcp:'||session_id,session_id,wake_key,$now FROM lead_sessions
                WHERE session_id=$session AND closed_at IS NULL
                """;
            command.Parameters.AddWithValue("$session", session);
            command.Parameters.AddWithValue("$team", actorTeamId);
            command.Parameters.AddWithValue("$now", now.ToString("O"));
            command.ExecuteNonQuery();
            command.CommandText = """
                SELECT m.seq,m.sender,m.text FROM external_messages m
                WHERE m.team_id=$team AND m.recipient='lead' AND NOT EXISTS (SELECT 1 FROM external_delivery_keys k
                    WHERE k.team_id=$session AND k.command_id='prf-relay:'||m.seq)
                ORDER BY m.seq
                """;
            var pending = new List<(long Seq, string Sender, string Text)>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read()) { pending.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2))); }
            }
            foreach (var (seq, sender, text) in pending)
            {
                // A closed lead team takes no copies; the stream upload still carries the reply.
                if (!InsertLeadMessage(db, tx, session, sender, text, now)) { break; }
                command.CommandText = "INSERT INTO external_delivery_keys(team_id,command_id) VALUES ($session,$key)";
                command.Parameters.AddWithValue("$key", "prf-relay:" + seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
                command.ExecuteNonQuery();
                command.Parameters.RemoveAt("$key");
            }
        }
    }

    /// <summary>Actor teams whose work item lead runs in this nested MCP session.</summary>
    public IReadOnlyList<string> LinkedActorTeams(string sessionId)
    {
        using var db = database.OpenConnection();
        return Linked(db, null, "s.session_id", sessionId);
    }

    static List<string> Linked(SqliteConnection db, SqliteTransaction? tx, string column, string value)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = LinkedLeads + $" WHERE {column}=$value";
        command.Parameters.AddWithValue("$value", value);
        using var reader = command.ExecuteReader();
        var linked = new List<string>();
        while (reader.Read()) { linked.Add(reader.GetString(column == "x.team_id" ? 1 : 0)); }
        return linked;
    }

    public bool SendToLead(string teamId, string sender, string text, DateTimeOffset now, string? commandId)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        if (commandId is not null)
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "INSERT OR IGNORE INTO external_delivery_keys(team_id,command_id) VALUES ($team,$command)";
            command.Parameters.AddWithValue("$team", teamId);
            command.Parameters.AddWithValue("$command", commandId);
            if (command.ExecuteNonQuery() == 0)
            {
                tx.Commit();
                return true;
            }
        }
        if (!InsertLeadMessage(db, tx, teamId, sender, text, now))
        {
            return false;
        }
        tx.Commit();
        return true;
    }

    static bool InsertLeadMessage(SqliteConnection db, SqliteTransaction tx, string teamId, string sender, string text, DateTimeOffset now)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO external_messages(team_id,sender,recipient,sender_seq,text,created_at,wake_key)
            SELECT $team,$sender,'lead',$position,$text,$now,wake_key FROM external_teams WHERE team_id=$team AND closed_at IS NULL
            """;
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$sender", sender);
        command.Parameters.AddWithValue("$position", NextSenderSeq(db, tx, teamId, "lead", sender));
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        return command.ExecuteNonQuery() == 1;
    }

    public bool SendToMember(string teamId, string name, string text, string sender, DateTimeOffset now, string? commandId = null)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$team", teamId);
        if (commandId is not null)
        {
            command.CommandText = "INSERT OR IGNORE INTO external_delivery_keys(team_id,command_id) VALUES ($team,$command)";
            command.Parameters.AddWithValue("$command", commandId);
            if (command.ExecuteNonQuery() == 0)
            {
                tx.Commit();
                return true;
            }
        }
        command.CommandText = """
            INSERT INTO external_messages(team_id,sender,recipient,sender_seq,text,created_at,wake_key)
            SELECT m.team_id,$sender,m.member_id,$position,$text,$now,m.wake_key
            FROM external_members m JOIN external_teams t ON t.team_id=m.team_id
            WHERE m.team_id=$team AND t.closed_at IS NULL AND m.name=$name AND m.active=1
            """;
        command.Parameters.AddWithValue("$sender", sender);
        command.Parameters.AddWithValue("$name", name);
        // A failed send rolls back this allocation with the transaction.
        using (var recipient = db.CreateCommand())
        {
            recipient.Transaction = tx;
            recipient.CommandText = "SELECT member_id FROM external_members WHERE team_id=$team AND name=$name AND active=1";
            recipient.Parameters.AddWithValue("$team", teamId);
            recipient.Parameters.AddWithValue("$name", name);
            if (recipient.ExecuteScalar() is not string recipientId)
            {
                return false;
            }
            command.Parameters.AddWithValue("$position", NextSenderSeq(db, tx, teamId, recipientId, sender));
        }
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        if (command.ExecuteNonQuery() != 1)
        {
            return false;
        }

        tx.Commit();
        return true;
    }

    public IReadOnlyList<string> ActiveMemberNames(string teamId)
    {
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT m.name FROM external_members m JOIN external_teams t ON t.team_id=m.team_id
            WHERE m.team_id=$team AND t.closed_at IS NULL AND m.active=1
            ORDER BY m.name
            """;
        command.Parameters.AddWithValue("$team", teamId);
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    public IReadOnlyList<ExternalMemberSummary> ActiveMcpMembers()
    {
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT t.lead_session_id,m.name,m.ticket_used_at,s.workspace
            FROM external_members m JOIN external_teams t ON t.team_id=m.team_id
            JOIN lead_sessions s ON s.session_id=t.lead_session_id AND s.closed_at IS NULL
            WHERE t.lead_session_id IS NOT NULL AND t.closed_at IS NULL
              AND m.active=1 AND NOT EXISTS (
                SELECT 1 FROM jobs j WHERE m.name='child-'||j.job_id AND j.lead_session_id=t.lead_session_id)
            ORDER BY m.ticket_used_at DESC LIMIT 500
            """;
        using var reader = command.ExecuteReader();
        var members = new List<ExternalMemberSummary>();
        while (reader.Read())
        {
            members.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }
        return members;
    }

    static long NextSenderSeq(SqliteConnection db, SqliteTransaction tx, string teamId, string recipient, string sender)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT OR IGNORE INTO external_sender_cursors(team_id,recipient,sender) VALUES ($team,$recipient,$sender);
            UPDATE external_sender_cursors SET high_water=high_water+1
            WHERE team_id=$team AND recipient=$recipient AND sender=$sender;
            SELECT high_water FROM external_sender_cursors
            WHERE team_id=$team AND recipient=$recipient AND sender=$sender;
            """;
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$recipient", recipient);
        command.Parameters.AddWithValue("$sender", sender);
        return (long)command.ExecuteScalar()!;
    }

    public ExternalInbox? ReadMemberCompat(string token, long? sinceSeq, int limit, DateTimeOffset now, string? fromAgent, int? maxChars = null)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        var member = FindMember(db, tx, token);
        if (member is null)
        {
            return null;
        }

        var inbox = ReadCompat(db, tx, member.Value.Team, member.Value.Id, sinceSeq, limit, now, fromAgent, maxChars);
        tx.Commit();
        return inbox;
    }

    public ExternalInbox? ReadLeadCompat(string teamId, long? sinceSeq, int limit, Func<DateTimeOffset> clock, string? fromAgent, int? maxChars = null)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT count(*) FROM external_teams WHERE team_id=$team AND closed_at IS NULL";
        check.Parameters.AddWithValue("$team", teamId);
        if ((long)check.ExecuteScalar()! != 1)
        {
            return null;
        }

        // Completion timestamps are committed under the same SQLite write lock. Capture the read time
        // after acquiring it so a read blocked behind completion is ordered after that completion.
        var inbox = ReadCompat(db, tx, teamId, "lead", sinceSeq, limit, clock(), fromAgent, maxChars, leadGlobalCursor: true);
        tx.Commit();
        return inbox;
    }

    static ExternalInbox ReadCompat(SqliteConnection db, SqliteTransaction tx, string teamId, string recipient,
        long? sinceSeq, int limit, DateTimeOffset now, string? fromAgent, int? maxChars, bool leadGlobalCursor = false)
    {
        var positions = new Dictionary<string, long>(StringComparer.Ordinal);
        var cursors = new Dictionary<string, long>(StringComparer.Ordinal);
        using (var watermarks = db.CreateCommand())
        {
            watermarks.Transaction = tx;
            watermarks.CommandText = "SELECT sender,high_water,cursor FROM external_sender_cursors WHERE team_id=$team AND recipient=$recipient";
            watermarks.Parameters.AddWithValue("$team", teamId);
            watermarks.Parameters.AddWithValue("$recipient", recipient);
            using var reader = watermarks.ExecuteReader();
            while (reader.Read())
            {
                positions[reader.GetString(0)] = reader.GetInt64(1);
                cursors[reader.GetString(0)] = reader.GetInt64(2);
            }
        }
        var floor = fromAgent is null ? 0 : Math.Max(cursors.GetValueOrDefault(fromAgent), sinceSeq ?? 0);
        using var select = db.CreateCommand();
        select.Transaction = tx;
        select.CommandText = """
            FROM external_messages m
            LEFT JOIN external_sender_cursors c ON c.team_id=m.team_id AND c.recipient=m.recipient AND c.sender=m.sender
            WHERE m.team_id=$team AND m.recipient=$recipient AND ($sender IS NULL OR m.sender=$sender)
            AND m.sender_seq > CASE WHEN $sender IS NULL THEN COALESCE(c.cursor,0) ELSE $floor END
            AND ($global_since IS NULL OR m.seq > $global_since)
            AND ($lead_global=0 OR m.read_at IS NULL)
            """;
        var filter = select.CommandText;
        select.Parameters.AddWithValue("$team", teamId);
        select.Parameters.AddWithValue("$recipient", recipient);
        select.Parameters.AddWithValue("$sender", (object?)fromAgent ?? DBNull.Value);
        select.Parameters.AddWithValue("$floor", floor);
        select.Parameters.AddWithValue("$lead_global", leadGlobalCursor && fromAgent is null ? 1 : 0);
        select.Parameters.AddWithValue("$global_since", leadGlobalCursor && fromAgent is null
            ? (object?)sinceSeq ?? DBNull.Value : DBNull.Value);
        select.CommandText = "SELECT count(*) " + filter;
        var unread = Convert.ToInt32(select.ExecuteScalar());
        var selected = new List<ExternalMessage>();
        long lastGlobalSeq = 0;
        if (limit > 0 && unread > 0)
        {
            select.CommandText = "SELECT m.seq,m.sender_seq,m.sender,m.text,m.created_at " + filter + " ORDER BY m.seq LIMIT $limit";
            select.Parameters.AddWithValue("$limit", limit);
            var bytes = 0;
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var text = reader.GetString(3);
                var message = new ExternalMessage(reader.GetInt64(1), reader.GetString(2),
                    maxChars is { } max ? text[..Math.Min(text.Length, max)] : text, reader.GetString(4),
                    maxChars is null ? null : text.Length > maxChars, maxChars is null ? null : text.Length);
                var size = JsonSerializer.SerializeToUtf8Bytes(message, ExternalMessageJson.Default.ExternalMessage).Length + 1;
                if (selected.Count > 0 && bytes + size > ReadPageBytes)
                {
                    break;
                }
                selected.Add(message);
                lastGlobalSeq = reader.GetInt64(0);
                bytes += size;
            }
        }
        if (limit != 0)
        {
            var updated = new Dictionary<string, long>(cursors, StringComparer.Ordinal);
            if (fromAgent is not null)
            {
                updated[fromAgent] = Math.Min(positions.GetValueOrDefault(fromAgent), floor);
            }

            if (leadGlobalCursor && fromAgent is null)
            {
                // A global filter is not an acknowledgement: consume only the returned page.
                using var read = db.CreateCommand();
                read.Transaction = tx;
                read.CommandText = """
                    UPDATE external_messages SET read_at=$now
                    WHERE team_id=$team AND recipient=$recipient AND sender=$sender AND sender_seq=$seq
                    """;
                read.Parameters.AddWithValue("$team", teamId);
                read.Parameters.AddWithValue("$recipient", recipient);
                read.Parameters.AddWithValue("$now", now.ToString("O"));
                read.Parameters.Add("$sender", SqliteType.Text);
                read.Parameters.Add("$seq", SqliteType.Integer);
                foreach (var message in selected)
                {
                    read.Parameters["$sender"].Value = message.From;
                    read.Parameters["$seq"].Value = message.Seq;
                    read.ExecuteNonQuery();
                }
            }

            foreach (var message in selected)
            {
                updated[message.From] = leadGlobalCursor && fromAgent is null ? positions[message.From] : message.Seq;
            }

            if (leadGlobalCursor && fromAgent is null)
            {
                // Keep the durable cursor behind any unread gap skipped by since_seq.
                using var gaps = db.CreateCommand();
                gaps.Transaction = tx;
                gaps.CommandText = """
                    SELECT sender,min(sender_seq)-1 FROM external_messages
                    WHERE team_id=$team AND recipient=$recipient AND read_at IS NULL GROUP BY sender
                    """;
                gaps.Parameters.AddWithValue("$team", teamId);
                gaps.Parameters.AddWithValue("$recipient", recipient);
                using var reader = gaps.ExecuteReader();
                while (reader.Read())
                {
                    var sender = reader.GetString(0);
                    updated[sender] = Math.Min(updated.GetValueOrDefault(sender), reader.GetInt64(1));
                }
            }

            using var update = db.CreateCommand();
            update.Transaction = tx;
            update.CommandText = """
                UPDATE external_messages SET read_at=$now
                WHERE team_id=$team AND recipient=$recipient AND sender=$sender
                AND sender_seq<=$cursor AND read_at IS NULL
                """;
            update.Parameters.AddWithValue("$team", teamId);
            update.Parameters.AddWithValue("$recipient", recipient);
            update.Parameters.AddWithValue("$now", now.ToString("O"));
            update.Parameters.Add("$sender", SqliteType.Text);
            update.Parameters.Add("$cursor", SqliteType.Integer);
            foreach (var (sender, cursor) in updated)
            {
                if (cursor <= cursors.GetValueOrDefault(sender))
                {
                    continue;
                }

                update.Parameters["$sender"].Value = sender;
                update.Parameters["$cursor"].Value = cursor;
                update.ExecuteNonQuery();
                using var advance = db.CreateCommand();
                advance.Transaction = tx;
                advance.CommandText = """
                    UPDATE external_sender_cursors SET cursor=$cursor
                    WHERE team_id=$team AND recipient=$recipient AND sender=$sender AND cursor<$cursor
                    """;
                advance.Parameters.AddWithValue("$team", teamId);
                advance.Parameters.AddWithValue("$recipient", recipient);
                advance.Parameters.AddWithValue("$sender", sender);
                advance.Parameters.AddWithValue("$cursor", cursor);
                advance.ExecuteNonQuery();
            }
            cursors = updated;
        }
        return new ExternalInbox(selected, selected.Count == 0 ? (leadGlobalCursor && fromAgent is null ? sinceSeq ?? 0 : fromAgent is null ? cursors.Values.DefaultIfEmpty(0).Max() : cursors.GetValueOrDefault(fromAgent))
            : leadGlobalCursor && fromAgent is null ? lastGlobalSeq : selected[^1].Seq,
            unread > selected.Count,
            fromAgent is null ? limit == 0 ? cursors : PageCursors(cursors, selected) : null,
            // Lead reads report the remaining count; external members retain their pre-read count.
            fromAgent is null ? null : cursors.GetValueOrDefault(fromAgent), leadGlobalCursor ? unread - selected.Count : unread);
    }

    // Only senders present in this page (limit=0 watermark reads keep the full map); the full per-sender map grows with every sender ever seen.
    static Dictionary<string, long> PageCursors(Dictionary<string, long> cursors, List<ExternalMessage> selected) =>
        selected.Select(m => m.From).Distinct(StringComparer.Ordinal).ToDictionary(sender => sender, sender => cursors.GetValueOrDefault(sender), StringComparer.Ordinal);

    public ExternalInbox? ReadTeam(string teamId, long? sinceSeq, int limit, DateTimeOffset now)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT count(*) FROM external_teams WHERE team_id=$team AND closed_at IS NULL";
        check.Parameters.AddWithValue("$team", teamId);
        if ((long)check.ExecuteScalar()! != 1)
        {
            return null;
        }

        var inbox = Read(db, tx, teamId, "lead", sinceSeq, limit, now);
        tx.Commit();
        return inbox;
    }

    public bool BindTeamWake(string teamId, string wakeKey, long generation)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE external_teams SET wake_key=$key WHERE team_id=$team AND closed_at IS NULL
            AND EXISTS (SELECT 1 FROM wake_targets WHERE target_key=$key AND generation=$generation AND active=1)
            """;
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$key", wakeKey);
        command.Parameters.AddWithValue("$generation", generation);
        if (command.ExecuteNonQuery() != 1)
        {
            return false;
        }
        command.CommandText = "UPDATE external_messages SET wake_key=$key WHERE team_id=$team AND recipient='lead' AND read_at IS NULL";
        command.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    public bool SetMemberWake(string token, string? wakeKey)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "UPDATE external_members SET wake_key=$key WHERE token_hash=$hash AND active=1";
        command.Parameters.AddWithValue("$key", (object?)wakeKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$hash", Hash(token));
        if (command.ExecuteNonQuery() != 1)
        {
            return false;
        }

        command.CommandText = """
            UPDATE external_messages SET wake_key=$key WHERE read_at IS NULL
            AND recipient=(SELECT member_id FROM external_members WHERE token_hash=$hash AND active=1)
            """;
        command.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    public bool IsActive(string token)
    {
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM external_members WHERE token_hash=$hash AND active=1";
        command.Parameters.AddWithValue("$hash", Hash(token));
        return (long)command.ExecuteScalar()! == 1;
    }

    /// <summary>The live member name for a secret; null once revoked, left or its team closed.</summary>
    public string? ActiveMemberName(string token)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        return FindMember(db, tx, token)?.Name;
    }

    public string? ManagedChildName(string token)
    {
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT m.name FROM external_members m
            JOIN external_teams t ON t.team_id=m.team_id
            JOIN jobs j ON m.name='child-'||j.job_id AND j.lead_session_id=t.lead_session_id
            WHERE m.token_hash=$hash AND m.active=1 AND m.left_at IS NULL
                AND t.closed_at IS NULL AND j.parent_job_id IS NULL
            """;
        command.Parameters.AddWithValue("$hash", Hash(token));
        return command.ExecuteScalar() as string;
    }

    public bool TokenBelongsToTeam(string token, string teamId)
    {
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM external_members WHERE token_hash=$hash AND team_id=$team";
        command.Parameters.AddWithValue("$hash", Hash(token));
        command.Parameters.AddWithValue("$team", teamId);
        return (long)command.ExecuteScalar()! == 1;
    }

    static (string Id, string Team, string Name)? FindMember(SqliteConnection db, SqliteTransaction tx, string token)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT m.member_id,m.team_id,m.name FROM external_members m JOIN external_teams t ON t.team_id=m.team_id
            WHERE m.token_hash=$hash AND m.active=1 AND m.left_at IS NULL AND t.closed_at IS NULL
            """;
        command.Parameters.AddWithValue("$hash", Hash(token));
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
    }

    static ExternalInbox Read(SqliteConnection db, SqliteTransaction tx, string teamId, string recipient, long? sinceSeq, int limit, DateTimeOffset now, string? fromAgent = null)
    {
        using var select = db.CreateCommand();
        select.Transaction = tx;
        select.CommandText = """
            SELECT seq,sender,text,created_at FROM external_messages
            WHERE team_id=$team AND recipient=$recipient
            AND ($since IS NULL AND read_at IS NULL OR seq>$since)
            AND ($sender IS NULL OR sender=$sender) ORDER BY seq LIMIT $limit
            """;
        select.Parameters.AddWithValue("$team", teamId);
        select.Parameters.AddWithValue("$recipient", recipient);
        // No cursor drains unread rows; an explicit cursor re-reads from that point.
        select.Parameters.AddWithValue("$since", (object?)sinceSeq ?? DBNull.Value);
        select.Parameters.AddWithValue("$limit", limit + 1);
        select.Parameters.AddWithValue("$sender", (object?)fromAgent ?? DBNull.Value);
        var rows = new List<ExternalMessage>();
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add(new ExternalMessage(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
        }

        var more = rows.Count > limit;
        if (more)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var next = rows.Count == 0 ? sinceSeq ?? 0 : rows[^1].Seq;
        if (rows.Count > 0)
        {
            using var update = db.CreateCommand();
            update.Transaction = tx;
            update.CommandText = """
                UPDATE external_messages SET read_at=$now WHERE team_id=$team AND recipient=$recipient
                AND seq>=$first AND seq<=$next AND read_at IS NULL
                AND ($sender IS NULL OR sender=$sender)
                """;
            update.Parameters.AddWithValue("$now", now.ToString("O"));
            update.Parameters.AddWithValue("$team", teamId);
            update.Parameters.AddWithValue("$recipient", recipient);
            update.Parameters.AddWithValue("$first", rows[0].Seq);
            update.Parameters.AddWithValue("$next", next);
            update.Parameters.AddWithValue("$sender", (object?)fromAgent ?? DBNull.Value);
            update.ExecuteNonQuery();
        }
        return new ExternalInbox(rows, next, more);
    }

    // The "+" stops the use of jobs_status, which reads all completed jobs again for each message.
    internal static string PruneMessagesSql(bool dryRun) => $"""
        {(dryRun ? "SELECT count(*) FROM" : "DELETE FROM")} external_messages AS m
        WHERE m.created_at<$cutoff AND m.read_at IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM jobs j JOIN wake_jobs w ON w.job_id=j.job_id AND w.read_at IS NULL
            WHERE +j.status='completed' AND {WakeStore.CompletionReportPredicate})
        """;

    public int Prune(DateTimeOffset cutoff, bool dryRun)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        // An unread job pins the report that suppresses its redundant completion doorbell.
        // Both pruning modes use the same evidence predicate as the wake scan.
        command.CommandText = PruneMessagesSql(dryRun);
        command.Parameters.AddWithValue("$cutoff", cutoff.ToString("O"));
        var count = dryRun ? Convert.ToInt32(command.ExecuteScalar()) : command.ExecuteNonQuery();
        if (!dryRun)
        {
            command.CommandText = """
                DELETE FROM external_members WHERE created_at<$cutoff AND
                (ticket_used_at IS NULL AND ticket_expires<$cutoff OR
                 left_at IS NOT NULL AND team_id IN
                    (SELECT team_id FROM external_teams WHERE closed_at IS NOT NULL))
                """;
            command.ExecuteNonQuery();
            tx.Commit();
        }
        return count;
    }
}
