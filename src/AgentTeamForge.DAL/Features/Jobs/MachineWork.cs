using AgentTeamForge.DAL.Sqlite;

namespace AgentTeamForge.DAL.Features.Jobs;

public sealed record MachineTicket(string Server, Guid WorkItemId, string ClaimedJson, string AcceptanceState);
public sealed record MachineJob(string JobId, string TargetAgent, string Status, string? ReasonCode);

/// <summary>The unfinished work that is stored on this machine. Only daemon modes create it.</summary>
public sealed class MachineWork(JobDatabase database)
{
    // From a linked job to the jobs that its agent started, through links that have an index. The last link is for
    // jobs from before the managed_root event: a lead session with an empty key in the folder of a linked job. It can
    // include too many jobs, never too few.
    const string IndexedLinks = """
        UNION SELECT c.job_id FROM linked l JOIN jobs c ON c.parent_job_id=l.id
        UNION SELECT c.job_id FROM linked l JOIN lead_sessions s ON s.binding_key='managed-child:'||l.id
            JOIN jobs c ON c.lead_session_id=s.session_id
        UNION SELECT c.job_id FROM linked l JOIN jobs p ON p.job_id=l.id
            JOIN lead_sessions s ON s.binding_key='' AND s.workspace IN (p.cwd, p.worktree_path)
            JOIN jobs c ON c.lead_session_id=s.session_id
        """;

    // The recursion also follows the managed_root events. They have no index on kind, so this reads all events.
    internal const string TicketJobsSql = $"""
        WITH RECURSIVE linked(id) AS (
            SELECT job_id FROM prfactory_members WHERE server=$server AND work_item_id=$id
            UNION SELECT e.job_id FROM linked l JOIN events e ON e.kind='managed_root:'||l.id
            {IndexedLinks}
        )
        SELECT id FROM linked
        """;

    // Polled every 2 seconds: it starts from the active jobs and reads a managed_root event by its job.
    internal const string LocalJobsSql = $"""
        WITH RECURSIVE linked(id) AS (
            SELECT m.job_id FROM prfactory_teams t JOIN prfactory_members m ON m.server=t.server AND m.work_item_id=t.work_item_id
                WHERE t.state='claimed'
            {IndexedLinks}
        )
        SELECT j.job_id, j.target_agent, j.status, j.reason_code FROM jobs j
        WHERE j.status IN ('queued','running','needs_reconciliation') AND j.principal<>'prfactory'
            AND j.job_id NOT IN (SELECT id FROM linked)
            AND NOT EXISTS (SELECT 1 FROM events e WHERE e.job_id=j.job_id AND e.kind LIKE 'managed_root:%'
                AND substr(e.kind, 14) IN (SELECT id FROM linked))
        ORDER BY j.rowid
        """;

    /// <summary>The claimed tickets of every server.</summary>
    public IReadOnlyList<MachineTicket> Tickets()
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT server, work_item_id, claimed_json, acceptance_state FROM prfactory_teams WHERE state='claimed' ORDER BY created_at";
        using var reader = command.ExecuteReader();
        var rows = new List<MachineTicket>();
        while (reader.Read())
        {
            rows.Add(new(reader.GetString(0), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3)));
        }
        return rows;
    }

    /// <summary>The member jobs of a ticket, their follow-ups and all managed descendants, in each status.</summary>
    public IReadOnlyList<string> TicketJobs(string server, Guid id)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = TicketJobsSql;
        command.Parameters.AddWithValue("$server", server);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) { rows.Add(reader.GetString(0)); }
        return rows;
    }

    /// <summary>Unfinished jobs that neither the connector nor the agent of a claimed ticket started.</summary>
    public IReadOnlyList<MachineJob> LocalJobs()
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = LocalJobsSql;
        using var reader = command.ExecuteReader();
        var rows = new List<MachineJob>();
        while (reader.Read())
        {
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return rows;
    }
}
