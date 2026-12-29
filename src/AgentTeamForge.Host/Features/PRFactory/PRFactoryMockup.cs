using System.Collections.Concurrent;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Files;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>The approved mockup that the agent of a job may read.</summary>
public sealed class ApprovedMockupOfJob(PRFactoryAuthorityStore owners, PRFactoryTeamStore teams, PRFactoryWorkspaceStore workspaces)
{
    /// <summary>The same path for every member; outside all checkouts, so it cannot get into a commit.</summary>
    internal static string PathIn(WorkspaceSnapshot workspace) =>
        Path.Combine(Path.GetFullPath(workspace.Root), PhaseWorkspaceCleanup.ApprovedMockup);

    /// <summary>The path for a connector job or its follow-up, or null when its work item has no mockup.</summary>
    public string? Find(string jobId)
    {
        if (owners.OwnerOf(jobId) is not { } owner
            || teams.Get(owner.Server, owner.WorkItemId) is not { } team
            || JsonSerializer.Deserialize(team.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem)?.ApprovedMockupVersion is null)
        {
            return null;
        }
        return workspaces.Get($"{owner.Server}|{owner.WorkItemId:D}") is { } workspace ? PathIn(workspace) : null;
    }
}

public sealed partial class PRFactoryWorkItems
{
    // Contract D4: two attempts, 60 seconds together. A silent first attempt leaves half of the time for the second.
    static readonly TimeSpan MockupAttempt = TimeSpan.FromSeconds(30);
    static readonly TimeSpan MockupLimit = TimeSpan.FromSeconds(60);

    sealed class Mockup(CancellationTokenSource cancel)
    {
        public CancellationTokenSource Cancel { get; } = cancel;
        /// <summary>Gives the reason when both attempts failed.</summary>
        public Task<string?> Download { get; set; } = Task.FromResult<string?>(null);
        public PRFactoryStreamBatch? Notice { get; set; }
    }

    // Daemon-lived: the adapter is rebuilt every tick, and a slow server must not hold the tick. A restart downloads again.
    static readonly ConcurrentDictionary<(string Database, string Server, Guid Id), Mockup> mockups = new();

    internal Task? MockupDownload(Guid id) => mockups.GetValueOrDefault(QuestionKey(id))?.Download;

    static void DropMockup((string, string, Guid) key)
    {
        if (mockups.TryRemove(key, out var mockup)) { mockup.Cancel.Cancel(); }
    }

    // An item can also finish outside this adapter, for example by an operator release.
    void RetireMockups(IReadOnlyList<PRFactoryTeamRecord> claims)
    {
        var open = claims.Select(team => team.WorkItemId).ToHashSet();
        foreach (var key in mockups.Keys.Where(k => k.Database == teams.DatabasePath && k.Server == server && !open.Contains(k.Id)))
        {
            DropMockup(key);
        }
    }

    void SaveMockupVersion(PRFactoryTeamRecord team, PRFactoryWorkItem item, PRFactoryClient.Acceptance acceptance)
    {
        if (item.ApprovedMockupVersion is not null || acceptance.ApprovedMockupVersion is not { } version) { return; }
        item.ApprovedMockupVersion = version;
        teams.SetClaimedJson(server, team.WorkItemId, JsonSerializer.Serialize(item, PRFactoryWorkItemJson.Default.PRFactoryWorkItem));
    }

    /// <summary>False while the download runs; the lead of this item waits, other items do not.</summary>
    bool MockupSettled(PRFactoryWorkItem item, WorkspaceSnapshot workspace, CancellationToken ct)
    {
        if (item.ApprovedMockupVersion is null || teams.MemberJob(server, item.Id, "lead", 0) is not null) { return true; }
        if (mockups.TryGetValue(QuestionKey(item.Id), out var running)) { return running.Download.IsCompleted; }
        // The lead was accepted, but its member record was lost: that agent can already read the file.
        if (hasAccepted?.Invoke(new SubmitJobRequest(SubmissionKey(item.Id, "lead"), "", null, false)
        { LeadSessionId = leadSessionFor?.Invoke(workspace.LeadPath) }) == true)
        {
            return true;
        }
        var mockup = new Mockup(CancellationTokenSource.CreateLinkedTokenSource(ct));
        var path = ApprovedMockupOfJob.PathIn(workspace);
        var token = mockup.Cancel.Token;
        mockups[QuestionKey(item.Id)] = mockup;
        mockup.Download = Task.Run(() => DownloadMockupAsync(item.Id, path, token), CancellationToken.None);
        return false;
    }

    async Task<string?> DownloadMockupAsync(Guid id, string path, CancellationToken ct)
    {
        var temporary = path + ".tmp";
        var started = clock.GetTimestamp();
        var reason = "";
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var left = MockupLimit - clock.GetElapsedTime(started);
            if (left <= TimeSpan.Zero) { break; }
            using var limit = new CancellationTokenSource(attempt == 1 && left > MockupAttempt ? MockupAttempt : left, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            try
            {
                // A file from before a restart must not stand in for this download.
                File.Delete(path);
                File.Delete(temporary);
                var body = await client.GetApprovedMockupAsync(id, linked.Token);
                ct.ThrowIfCancellationRequested();
                using (var stream = new FileStream(temporary, PrivateFiles.Options(FileMode.CreateNew, FileAccess.Write)))
                {
                    stream.Write(body);
                }
                File.Move(temporary, path);
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                reason = limit.IsCancellationRequested || ex is OperationCanceledException ? "no answer within the time limit"
                    : ex is IOException or UnauthorizedAccessException ? "the file cannot be written"
                    : client.Mask(ex.Message);
                log?.Invoke($"PRFactory work item {id:D} approved mockup download attempt {attempt} failed: {reason}");
            }
        }
        return reason;
    }

    /// <summary>Shows a failed download once on the agent stream, after the lead started; retried until the server answers.</summary>
    async Task ReportMockupFailureAsync(PRFactoryWorkItem item, string leadJobId, CancellationToken ct)
    {
        var key = QuestionKey(item.Id);
        if (!mockups.TryGetValue(key, out var mockup) || !mockup.Download.IsCompletedSuccessfully) { return; }
        if (mockup.Download.Result is not { } reason)
        {
            mockups.TryRemove(key, out _);
            return;
        }
        if (mockup.Notice is null)
        {
            // A line of the lead, without a member event: no extra agent in the team, and no change of the lead state.
            // The number is reserved, so that the output of the lead starts above it.
            var position = teams.StreamPosition(server, item.Id, leadJobId);
            var seq = position.Seq + 1;
            teams.SaveStreamPosition(server, item.Id, leadJobId, position with { Seq = seq });
            mockup.Notice = new PRFactoryStreamBatch(item.LeaseToken, $"approved-mockup:{item.Id:N}:{seq}", [],
                [new("lead", seq, DateTimeOffset.UtcNow, "Record",
                    "The agent started without the approved mockup: " + reason, "approved-mockup")]);
        }
        try
        {
            await Guard(item.Id, async () => await client.UploadStreamAsync(item.Id, mockup.Notice, ct), ct);
            mockups.TryRemove(key, out _);
        }
        catch (Exception ex) when (ex is HttpRequestException or PRFactoryStreamRejectedException or PRFactoryLeaseLostException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // A definitive refusal is not repeated; an unreachable server is asked again on the next tick.
            if (ex is PRFactoryStreamRejectedException or PRFactoryLeaseLostException) { mockups.TryRemove(key, out _); }
            var refusal = ex switch
            {
                PRFactoryStreamRejectedException rejected => rejected.Refusal,
                PRFactoryLeaseLostException lost => lost.Refusal,
                _ => ex.Message,
            };
            log?.Invoke($"PRFactory work item {item.Id:D} approved mockup notice not delivered: {client.Mask(refusal)}");
        }
    }
}
