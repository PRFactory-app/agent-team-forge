namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>The daily pass and the command pass over the PRFactory workspaces.</summary>
public sealed class PhaseWorkspacePrune(PhaseWorkspaceCleanup cleanup) : IDisposable
{
    public const int PageSize = 20;
    readonly Lock gate = new();
    readonly CancellationTokenSource stopping = new();
    Task? running;
    List<WorktreeCleanupResult>? results;
    bool dry;
    int total;

    /// <summary>One workspace after the other; a failure of one does not stop the rest.</summary>
    public async Task RunAsync(bool dryRun, Action<WorktreeCleanupResult> report, CancellationToken ct, Action<int>? counted = null)
    {
        var remotes = new Dictionary<(string Repository, string Remote), RemoteBranches>();
        IReadOnlyList<PhaseWorkspaceTarget> targets;
        try { targets = cleanup.List(); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            counted?.Invoke(1);
            report(Failed(cleanup.Root, ex));
            return;
        }
        counted?.Invoke(targets.Count);
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            WorktreeCleanupResult result;
            try { result = await cleanup.ExamineAsync(target, dryRun, remotes, ct); }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException) { result = Failed(target.Path, ex); }
            report(result);
        }
    }

    static WorktreeCleanupResult Failed(string path, Exception ex) => new(path, null, "kept",
        PhaseWorkspaceReasons.ExaminationFailed, [GitReason.Of(ex.Message) ?? ex.GetType().Name]);

    /// <summary>Starts one background pass: "started", "running" for the same kind of pass, else "prune_running".</summary>
    public string Start(bool dryRun)
    {
        lock (gate)
        {
            if (running is { IsCompleted: false }) { return dryRun == dry ? "running" : JobErrors.PruneRunning; }
            var found = new List<WorktreeCleanupResult>();
            (results, dry, total) = (found, dryRun, 0);
            var ct = stopping.Token;
            running = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(dryRun, result => { lock (gate) { found.Add(result); } }, ct,
                        count => { lock (gate) { total = count; } });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }, CancellationToken.None);
            return "started";
        }
    }

    /// <summary>One page of the last command pass; null when there was none since the daemon start.</summary>
    public (bool Running, IReadOnlyList<WorktreeCleanupResult> Page, int Examined, int Total)? Status(long offset)
    {
        lock (gate)
        {
            if (results is null) { return null; }
            return (running is { IsCompleted: false }, [.. results.Skip((int)Math.Min(offset, results.Count)).Take(PageSize)], results.Count, total);
        }
    }

    public void Dispose() => stopping.Dispose();

    public async Task StopAsync()
    {
        Task? pass;
        lock (gate) { pass = running; }
        await stopping.CancelAsync();
        if (pass is not null) { await pass; }
    }
}
