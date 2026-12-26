using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTeamForge.DAL.Sqlite;

namespace AgentTeamForge.DAL.Features.Jobs;

public sealed record WorkspaceMember(string Name, int Order, string Path, string? Branch);
public sealed record WorkspaceSnapshot(string Key, string? RepositoryId, string? Remote, string? RepositoryPath,
    string? BaseBranch, string? BaseSha, string? StartingSha, string? InternalBranch, string? PublishBranch,
    string Root, string LeadPath, string StagingPath, bool ReadOnly, WorkspaceMember[] Members);
public sealed record WorkspaceIntegration(int Order, string ChildHead, string BeforeSha, string AfterSha, bool Applied);
/// <summary>The team of a workspace; server and work item are null when no team row exists.</summary>
public sealed record WorkspaceTeam(string? Server, Guid? WorkItemId, string? State, string? UpdatedAt, bool Released);
/// <summary>One stored workspace; the snapshot is null when its JSON cannot be read.</summary>
public sealed record WorkspaceRow(string Key, WorkspaceSnapshot? Workspace, WorkspaceTeam Team);
public sealed record WorkspaceRemoval(string RepositoryPath, string? DeletingPath, string? DeletingEntries, string? Error);

[JsonSerializable(typeof(WorkspaceSnapshot))]
internal partial class WorkspaceJson : JsonSerializerContext;

public sealed class PRFactoryWorkspaceStore(JobDatabase database)
{
    public WorkspaceSnapshot? Get(string key)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT snapshot FROM prfactory_workspaces WHERE workspace_key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize(json, WorkspaceJson.Default.WorkspaceSnapshot) : null;
    }

    public void Save(WorkspaceSnapshot snapshot)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO prfactory_workspaces VALUES ($key,$snapshot)";
        cmd.Parameters.AddWithValue("$key", snapshot.Key);
        cmd.Parameters.AddWithValue("$snapshot", JsonSerializer.Serialize(snapshot, WorkspaceJson.Default.WorkspaceSnapshot));
        cmd.ExecuteNonQuery();
        if (JsonSerializer.Serialize(Get(snapshot.Key), WorkspaceJson.Default.WorkspaceSnapshot) !=
            JsonSerializer.Serialize(snapshot, WorkspaceJson.Default.WorkspaceSnapshot))
        {
            throw new InvalidOperationException("Workspace identity is immutable.");
        }
    }

    public IReadOnlyList<WorkspaceRow> List()
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        // The key is <server>|<work item>, with |<repository> for a secondary repository.
        cmd.CommandText = """
            SELECT w.workspace_key,w.snapshot,t.server,t.work_item_id,t.state,t.updated_at,
                EXISTS(SELECT 1 FROM prfactory_wip_releases r WHERE r.workspace_key=w.workspace_key)
            FROM prfactory_workspaces w LEFT JOIN prfactory_teams t
                ON w.workspace_key=t.server||'|'||t.work_item_id
                OR substr(w.workspace_key,1,length(t.server||'|'||t.work_item_id)+1)=t.server||'|'||t.work_item_id||'|'
            ORDER BY w.workspace_key
            """;
        using var row = cmd.ExecuteReader();
        var found = new List<WorkspaceRow>();
        while (row.Read())
        {
            WorkspaceSnapshot? snapshot;
            try { snapshot = JsonSerializer.Deserialize(row.GetString(1), WorkspaceJson.Default.WorkspaceSnapshot); }
            catch (JsonException) { snapshot = null; } // One damaged row must not hide the others.
            found.Add(new(row.GetString(0), snapshot, new(row.IsDBNull(2) ? null : row.GetString(2),
                row.IsDBNull(3) ? null : Guid.Parse(row.GetString(3)), row.IsDBNull(4) ? null : row.GetString(4),
                row.IsDBNull(5) ? null : row.GetString(5), row.GetBoolean(6))));
        }
        return found;
    }

    /// <summary>The team of a checkout that has no workspace row, such as a publication Retry.</summary>
    public WorkspaceTeam Team(string server, Guid workItemId, string workspaceKey)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT state,updated_at,EXISTS(SELECT 1 FROM prfactory_wip_releases WHERE workspace_key=$key)
            FROM prfactory_teams WHERE server=$server AND work_item_id=$id
            """;
        cmd.Parameters.AddWithValue("$server", server);
        cmd.Parameters.AddWithValue("$id", workItemId.ToString("D"));
        cmd.Parameters.AddWithValue("$key", workspaceKey);
        using var row = cmd.ExecuteReader();
        return row.Read() ? new(server, workItemId, row.GetString(0), row.GetString(1), row.GetBoolean(2))
            : new(server, workItemId, null, null, false);
    }

    public WorkspaceRemoval? Removal(string key)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT repository_path,deleting_path,deleting_entries,error FROM prfactory_workspace_removals WHERE workspace_key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        using var row = cmd.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1),
            row.IsDBNull(2) ? null : row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3)) : null;
    }

    public void BeginRemoval(string key, string repositoryPath, DateTimeOffset now) => Execute(
        "INSERT OR IGNORE INTO prfactory_workspace_removals(workspace_key,started_at,repository_path) VALUES ($key,$a,$b)",
        key, now.ToString("O"), repositoryPath);

    /// <summary>From here, a file that is missing below <paramref name="path"/> is the result of the cleanup.</summary>
    public void BeginDelete(string key, string path, string entries) => Execute(
        "UPDATE prfactory_workspace_removals SET deleting_path=$a,deleting_entries=$b WHERE workspace_key=$key", key, path, entries);

    public void EndDelete(string key) => Execute(
        "UPDATE prfactory_workspace_removals SET deleting_path=NULL,deleting_entries=NULL,error=NULL WHERE workspace_key=$key", key);

    public void FailRemoval(string key, string error) => Execute(
        "UPDATE prfactory_workspace_removals SET error=$a WHERE workspace_key=$key", key, error);

    public void EndRemoval(string key) => Execute("DELETE FROM prfactory_workspace_removals WHERE workspace_key=$key", key);

    void Execute(string sql, string key, string? a = null, string? b = null)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$key", key);
        if (a is not null) { cmd.Parameters.AddWithValue("$a", a); }
        if (b is not null) { cmd.Parameters.AddWithValue("$b", b); }
        cmd.ExecuteNonQuery();
    }

    public void RestoreBase(string key, string baseSha, string startingSha)
    {
        var snapshot = Get(key) ?? throw new InvalidOperationException("Workspace missing.");
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE prfactory_workspaces SET snapshot=$snapshot WHERE workspace_key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$snapshot", JsonSerializer.Serialize(snapshot with { BaseSha = baseSha, StartingSha = startingSha }, WorkspaceJson.Default.WorkspaceSnapshot));
        cmd.ExecuteNonQuery();
    }

    public WorkspaceIntegration? Integration(string key, int order)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT child_head,before_sha,after_sha,applied FROM prfactory_workspace_integrations WHERE workspace_key=$key AND member_order=$order";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$order", order);
        using var row = cmd.ExecuteReader();
        return row.Read() ? new(order, row.GetString(0), row.GetString(1), row.GetString(2), row.GetBoolean(3)) : null;
    }

    public void SaveIntent(string key, WorkspaceIntegration intent)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO prfactory_workspace_integrations VALUES ($key,$order,$child,$before,$after,0)";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$order", intent.Order);
        cmd.Parameters.AddWithValue("$child", intent.ChildHead);
        cmd.Parameters.AddWithValue("$before", intent.BeforeSha);
        cmd.Parameters.AddWithValue("$after", intent.AfterSha);
        cmd.ExecuteNonQuery();
    }

    public void MarkApplied(string key, int order)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE prfactory_workspace_integrations SET applied=1 WHERE workspace_key=$key AND member_order=$order";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$order", order);
        cmd.ExecuteNonQuery();
    }
}
