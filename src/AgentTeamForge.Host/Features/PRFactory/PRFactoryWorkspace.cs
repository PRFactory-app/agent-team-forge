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

    public async Task IntegrateChildrenAsync(WorkspaceSnapshot workspace, string? artefactFolder = null)
    {
        foreach (var member in workspace.Members.OrderBy(m => m.Order))
        {
            await workspaces.IntegrateAsync(workspace.Key, member.Order, artefactFolder);
        }
    }

    public Task CollectForHandoverAsync(string key) => workspaces.CollectForHandoverAsync(key);

    public void GatherDocuments(WorkspaceSnapshot workspace, int memberOrder, IEnumerable<string> paths) =>
        workspaces.GatherDocuments(workspace.Key, memberOrder, paths);
}
