using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;

namespace AgentTeamForge.Host.Features.Jobs;

public static class WorktreesCommand
{
    public static async Task<int> RunAsync(StateDirectory state, IReadOnlyDictionary<string, string> options)
    {
        var job = options.GetValueOrDefault("job");
        var force = options.ContainsKey("force");
        if (force && job is null || options.TryGetValue("dry-run", out var dry) && dry != "true" || job is { Length: 0 })
        {
            Console.Error.WriteLine("usage: atf worktrees prune [--job ID] [--dry-run] [--force (requires --job)] [--state-dir DIR]");
            return 64;
        }

        var dryRun = options.ContainsKey("dry-run");
        if (!await ClientCommand.EnsureDaemonAsync(state, preview: dryRun))
        {
            return 1;
        }

        // The job worktrees come in one answer, which can take longer than a usual call.
        var response = await new IpcClient(state, new SpikeLimits(), TimeSpan.FromMinutes(10)).SendAsync(new IpcRequest
        {
            Op = IpcProtocol.JobPruneWorktrees,
            JobId = job,
            Force = force,
            DryRun = dryRun,
        }, CancellationToken.None);
        if (!response.Ok)
        {
            Console.Error.WriteLine($"error: {response.Error}");
            return 1;
        }
        var results = response.Worktrees ?? [];
        var (acted, kept) = (0, 0);
        void Print(IReadOnlyList<WorktreeCleanupResult> page)
        {
            foreach (var result in page)
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(result, IpcJson.Default.WorktreeCleanupResult));
                if (result.Outcome is "removed" or "would_remove") { acted++; } else { kept++; }
            }
        }
        Print(results);
        if (job is null && await PruneWorkspacesAsync(new IpcClient(state, new SpikeLimits()), dryRun, Print) is { } error)
        {
            Console.Error.WriteLine($"error: {error}");
            return 1;
        }
        Console.Out.WriteLine($"worktrees: {(dryRun ? "would remove" : "removed")} {acted}, kept {kept}");
        return 0;
    }

    /// <summary>Starts the workspace pass and reads its pages; the error code when the daemon cannot give all of them.</summary>
    static async Task<string?> PruneWorkspacesAsync(IpcClient client, bool dryRun, Action<IReadOnlyList<WorktreeCleanupResult>> print)
    {
        var start = await client.SendAsync(new IpcRequest { Op = IpcProtocol.JobPruneWorkspaces, DryRun = dryRun }, CancellationToken.None);
        if (!start.Ok) { return start.Error; }
        long offset = 0;
        while (true)
        {
            var response = await client.SendAsync(new IpcRequest { Op = IpcProtocol.JobPruneWorkspacesStatus, Offset = offset }, CancellationToken.None);
            if (!response.Ok) { return response.Error; }
            var page = response.Worktrees ?? [];
            var examined = response.Counts?.GetValueOrDefault("examined") ?? 0;
            // Another command started a new pass: this one is lost.
            if (examined < offset) { return JobErrors.PruneRunning; }
            print(page);
            offset += page.Count;
            if (response.Outcome == "done" && offset >= examined) { return null; }
            if (page.Count == 0) { await Task.Delay(500); }
        }
    }
}
