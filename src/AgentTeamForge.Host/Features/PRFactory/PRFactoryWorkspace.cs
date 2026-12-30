using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>Connector seam: authority must be checked before calling; dispatch only after preparation succeeds.</summary>
public sealed class PRFactoryWorkspace(TeamWorkspace workspaces)
{
    public Task<WorkspaceSnapshot> PrepareAsync(WorkspaceRequest request) => workspaces.PrepareAsync(request);

    public WorkspaceSnapshot? Get(string key) => workspaces.Get(key);

    public WorkspaceIntegration? Integration(string key, int memberOrder) => workspaces.Integration(key, memberOrder);

    public PhaseBaseFreshness Freshness(PRFactoryHandoverStore store) => new(store, workspaces);

    /// <summary>Members named in <paramref name="skip"/> are not merged; their checkouts stay as they are.</summary>
    public async Task IntegrateChildrenAsync(WorkspaceSnapshot workspace, string? artefactFolder = null, IReadOnlySet<string>? skip = null)
    {
        var skipped = workspace.Members.Where(m => skip?.Contains(m.Name) == true).Select(m => m.Order).ToHashSet();
        foreach (var member in workspace.Members.Where(m => !skipped.Contains(m.Order)).OrderBy(m => m.Order))
        {
            await workspaces.IntegrateAsync(workspace.Key, member.Order, artefactFolder, skipped);
        }
    }

    public Task CollectForHandoverAsync(string key) => workspaces.CollectForHandoverAsync(key);

    public void GatherDocuments(WorkspaceSnapshot workspace, int memberOrder, IEnumerable<string> paths) =>
        workspaces.GatherDocuments(workspace.Key, memberOrder, paths);
}
