using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentTeamForge.Host.Features.PRFactory;

// Worker wire contract ported from PRFactory.Worker/Api/PRFactoryClient.cs
// and Models/MachineRegistrationModels.cs.
public sealed record RegisterMachineRequest(string MachineName, string MachineFingerprint, string? OperatingSystem, string? WorkerVersion,
    string[]? Capabilities = null);
public sealed class RegisterMachineResponse
{
    public Guid MachineId { get; set; }
    public int HeartbeatIntervalSeconds { get; set; }
}
public sealed class MachineHeartbeatResponse
{
    public bool Accepted { get; set; }
    public int HeartbeatIntervalSeconds { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RegisterMachineRequest))]
[JsonSerializable(typeof(RegisterMachineResponse))]
[JsonSerializable(typeof(MachineHeartbeatResponse))]
internal sealed partial class PRFactoryWireJson : JsonSerializerContext;

/// <summary>The server no longer leases this work item to us (cancelled, reaped or reclaimed).</summary>
public sealed class PRFactoryLeaseLostException(Guid id, string refusal)
    : Exception($"PRFactory work item {id:D} is no longer leased to this worker; server answered {refusal}")
{
    /// <summary>The refused call, the HTTP status and the server's error text.</summary>
    public string Refusal { get; } = refusal;
}

public sealed class WorkerTokenRejectedException(string refusal) : Exception($"PRFactory rejected the worker token; server answered {refusal}")
{
    public string Refusal { get; } = refusal;
}

/// <summary>The server refused the WIP release; the message stays constant so a held handover is reported once.</summary>
public sealed class PRFactoryReleaseRefusedException(string refusal)
    : InvalidOperationException("Server refused WIP release; workspace retained for reconciliation.")
{
    public string Refusal { get; } = refusal;
}

public sealed class PRFactoryStreamRejectedException(HttpStatusCode statusCode, string refusal)
    : Exception($"PRFactory agent-stream rejected with HTTP {(int)statusCode}")
{
    public string Refusal { get; } = refusal;
    public HttpStatusCode StatusCode { get; } = statusCode;
}

public sealed partial class PRFactoryClient(HttpClient httpClient, TimeProvider? clock = null)
{
    // Server capability gate: single-repository worker contract, not the ATF product version.
    string workerVersion = "1.0.0";
    // Only semantics that are wired and tested end to end: explicit server dispositions stop and fence
    // owned work; completion carries a pushed, ls-remote-verified branch for remote-only PR creation.
    // Not yet: human-wait-v1, readiness-parking-v1 (no auth/model probes),
    // sandbox-v1: reads safetyMode and reports the mode it enforced (Epic 52); whether a job can be sandboxed is decided per job.
    public static readonly string[] Capabilities = ["authority-disposition-v1", "remote-publication-v1", "workspace-continuity-v1", "blob-attachments-v1", "base-wip-v1", "multi-repo-v1", "pull-request-v1", SandboxV1, "base-branch-v1", MessageInterruptV1, ConflictResolutionV1];
    public const string ConflictResolutionV1 = "conflict-resolution-v1";
    public const string MessageInterruptV1 = "message-interrupt-v1";
    public const string SandboxV1 = "sandbox-v1";
    bool legacyLogged;
    public enum AcceptanceResult { Confirmed, NotFound, Conflict }
    /// <summary>Server disposition: accepted, completed, cancelled, revoked or reconciliation-needed. Answer names the call and its status.</summary>
    public sealed record Acceptance(AcceptanceResult Result, string Disposition, string? Reason = null,
        string? HandoverReleaseId = null, Guid? HandoverRepositoryId = null,
        string? HandoverBaseCommitSha = null, string? StartFromBranch = null, string? StartCommitSha = null,
        string? Answer = null, int? ApprovedMockupVersion = null);

    public void LogLegacyOnce(Action<string>? log)
    {
        if (legacyLogged)
        {
            return;
        }
        legacyLogged = true;
        log?.Invoke("PRFactory durable acceptance endpoint unavailable; using legacy lease behavior");
    }
    public static HttpClient CreateHttpClient(string url, string token, HttpMessageHandler? handler = null)
    {
        var client = new HttpClient(new EndpointHandler(handler ?? new HttpClientHandler()), disposeHandler: true);
        client.BaseAddress = new Uri(url.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromMinutes(2); // PRFactory's cold-start allowance.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task<RegisterMachineResponse> RegisterMachineAsync(CancellationToken ct)
    {
        var supported = await ServerCapabilitiesAsync(ct, legacyOnServerError: true);
        var advertised = Capabilities.Where(capability => capability is not ("base-wip-v1" or "multi-repo-v1" or "pull-request-v1" or SandboxV1 or ConflictResolutionV1)
            || supported.Contains(capability, StringComparer.Ordinal)).ToArray();
        var request = new RegisterMachineRequest(Environment.MachineName,
            $"{Environment.MachineName}:{Environment.UserName}",
            System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            workerVersion, advertised);
        using var response = await httpClient.PostAsJsonAsync("api/worker/machines/register", request,
            PRFactoryWireJson.Default.RegisterMachineRequest, ct);
        await RejectTokenAsync(response, ct);
        await EnsureSuccessAsync(response, ct);
        var registration = await response.Content.ReadFromJsonAsync(PRFactoryWireJson.Default.RegisterMachineResponse, ct);
        if (registration is null || registration.MachineId == Guid.Empty)
        {
            throw new HttpRequestException("PRFactory returned an invalid machine registration");
        }
        return registration;
    }

    public async Task<bool> HeartbeatMachineAsync(Guid machineId, CancellationToken ct)
    {
        using var response = await httpClient.PostAsync($"api/worker/machines/{machineId:D}/heartbeat", null, ct);
        await RejectTokenAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        await EnsureSuccessAsync(response, ct);
        // The worker contract's heartbeat endpoint may return 204 or a response DTO.
        return true;
    }

    /// <summary>The server's worker cap from the latest poll; null when the server does not advertise one.</summary>
    public PRFactoryServerLimit? Limit { get; private set; }

    public async Task<IReadOnlyList<PRFactoryWorkItem>> PollAsync(IEnumerable<Guid> repositories, Guid? machineId, CancellationToken ct,
        int maxItems = 10)
    {
        // Work that needs a server-gated capability is only requested once registration saw the server list it.
        var supported = serverCapabilities ?? [];
        var query = $"maxItems={maxItems}" + string.Concat(repositories.Select(id => $"&repositoryIds={id:D}"))
            + $"&workerVersion={workerVersion}" + (machineId is Guid mid ? $"&machineId={mid:D}" : "")
            + (supported.Contains("pull-request-v1", StringComparer.Ordinal) ? "&capabilities=pull-request-v1" : "")
            + (SandboxContract ? "&capabilities=" + SandboxV1 : "")
            + (supported.Contains(ConflictResolutionV1, StringComparer.Ordinal) ? "&capabilities=" + ConflictResolutionV1 : "")
            // Always sent: without it the server withholds items that name Antigravity, which older workers cannot read.
            + "&capabilities=antigravity-v1"
            // Always sent: without it the server withholds items that have a base branch.
            + "&capabilities=base-branch-v1"
            + "&capabilities=" + MessageInterruptV1;
        using var response = await httpClient.GetAsync("api/worker/poll?" + query, ct);
        await RejectTokenAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            Limit = null;
            return [];
        }

        await EnsureSuccessAsync(response, ct);
        var poll = await response.Content.ReadFromJsonAsync(PRFactoryWorkItemJson.Default.PRFactoryPollResponse, ct);
        Limit = poll is { MaxConcurrentWorkItems: { } max, ActiveWorkItems: { } active }
            ? new PRFactoryServerLimit(max, active, DateTimeOffset.UtcNow) : null;
        return poll?.WorkItems ?? [];
    }

    /// <summary>
    /// Whether the server speaks the safety-mode contract (it lists <c>sandbox-v1</c>), as last seen. Only then does the worker send
    /// <c>sandbox-v1</c>, and only then does a missing <c>safetyMode</c> mean Sandboxed (PO answer Q1).
    /// </summary>
    public bool SandboxContract => serverCapabilities?.Contains(SandboxV1, StringComparer.Ordinal) == true;

    /// <summary>A claim; Conflict describes a 409, and SandboxRefused a 409 that refuses only this item (<c>sandbox_v1_required</c>).</summary>
    public async Task<(PRFactoryWorkItem? Item, string? Conflict, bool SandboxRefused)> ClaimAsync(Guid id, Guid? machineId, CancellationToken ct)
    {
        var sandbox = SandboxContract;
        using var response = await httpClient.PostAsJsonAsync($"api/worker/claim/{id:D}",
            new PRFactoryClaimRequest(Environment.MachineName, workerVersion, machineId, sandbox ? [SandboxV1] : null),
            PRFactoryWorkItemJson.Default.PRFactoryClaimRequest, ct);
        await RejectTokenAsync(response, ct);
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            if (response.StatusCode == HttpStatusCode.NotFound) { return (null, null, false); }
            var (code, detail) = await ReadErrorAsync(response, ct);
            return (null, Describe(response, detail), code == "sandbox_v1_required");
        }

        await EnsureSuccessAsync(response, ct);
        var item = (await response.Content.ReadFromJsonAsync(PRFactoryWorkItemJson.Default.PRFactoryClaimResponse, ct))?.WorkItem;
        // The acceptance report is required exactly when this claim carried sandbox-v1, so the claim record keeps that fact.
        if (item is not null) { item.AtfClaimedWithSandboxV1 = sandbox; }
        Protect(item?.LeaseToken);
        return (item, null, false);
    }

    /// <summary>A claim made with <c>sandbox-v1</c> proves the capability on every acceptance read too.</summary>
    public async Task<Acceptance> GetAtfAcceptanceAsync(Guid id, Guid machineId, string jobId, CancellationToken ct, bool sandboxV1 = false)
    {
        using var response = await httpClient.GetAsync(
            $"api/worker/work-items/{id:D}/atf-acceptance?machineId={machineId:D}&jobId={Uri.EscapeDataString(jobId)}"
            + (sandboxV1 ? "&capabilities=" + SandboxV1 : ""), ct);
        return await ReadAcceptanceAsync(response, jobId, ct);
    }

    /// <summary><paramref name="safety"/> is the enforced-mode report, sent with <c>sandbox-v1</c> exactly when the claim carried it.</summary>
    public async Task<Acceptance> AcceptAtfAsync(Guid id, Guid machineId, Guid leaseToken, string jobId, CancellationToken ct,
        PRFactorySafetyReport? safety = null)
    {
        using var response = await httpClient.PostAsJsonAsync($"api/worker/work-items/{id:D}/atf-acceptance",
            new PRFactoryAtfAcceptRequest(machineId, leaseToken, jobId, safety is null ? null : [SandboxV1],
                safety?.EffectiveSafetyMode, safety?.DowngradeReason), PRFactoryWorkItemJson.Default.PRFactoryAtfAcceptRequest, ct);
        return await ReadAcceptanceAsync(response, jobId, ct);
    }

    /// <summary>Null when the lease is confirmed; otherwise the refused call and the server's answer.</summary>
    public async Task<string?> ConfirmLegacyLeaseAsync(Guid id, Guid leaseToken, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync($"api/worker/work-items/{id:D}/heartbeat",
            new PRFactoryLeaseHeartbeatRequest(leaseToken), PRFactoryWorkItemJson.Default.PRFactoryLeaseHeartbeatRequest, ct);
        await RejectTokenAsync(response, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
        {
            return await DescribeAsync(response, ct);
        }
        await EnsureSuccessAsync(response, ct);
        return null;
    }

    async Task<Acceptance> ReadAcceptanceAsync(HttpResponseMessage response, string jobId, CancellationToken ct)
    {
        await RejectTokenAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new(AcceptanceResult.NotFound, "reconciliation-needed", "acceptance_not_found", Answer: await DescribeAsync(response, ct));
        }
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return new(AcceptanceResult.Conflict, "reconciliation-needed", "acceptance_conflict", Answer: await DescribeAsync(response, ct));
        }
        await EnsureSuccessAsync(response, ct);
        var item = await response.Content.ReadFromJsonAsync(PRFactoryWorkItemJson.Default.PRFactoryAtfAcceptanceResponse, ct);
        if (item is null || !string.Equals(item.AtfJobId, jobId, StringComparison.Ordinal))
        {
            throw new HttpRequestException("PRFactory returned a mismatched ATF acceptance");
        }
        var disposition = Disposition(item);
        return new(disposition == "accepted" ? AcceptanceResult.Confirmed : AcceptanceResult.Conflict,
            disposition, item.DispositionReason is { } reason ? SafeText(reason) : disposition == "accepted" ? null : "server_" + disposition,
            item.HandoverReleaseId, item.HandoverRepositoryId, item.HandoverBaseCommitSha,
            item.StartFromBranch, item.StartCommitSha, Describe(response, null), item.ApprovedMockupVersion);
    }

    // An explicit authority-disposition-v1 value wins; older servers only expose work-item status.
    // Anything unrecognized becomes reconciliation, never acceptance.
    static string Disposition(PRFactoryAtfAcceptanceResponse item)
    {
        if (item.Disposition is { Length: > 0 } explicitDisposition)
        {
            var normalized = explicitDisposition.Replace("_", "-", StringComparison.Ordinal).ToLowerInvariant();
            if (normalized == "reconciliationneeded") { normalized = "reconciliation-needed"; }
            return normalized is "accepted" or "completed" or "cancelled" or "revoked" or "reconciliation-needed"
                ? normalized : "reconciliation-needed";
        }
        var status = item.Status.ValueKind switch
        {
            JsonValueKind.String => item.Status.GetString(),
            JsonValueKind.Number when item.Status.TryGetInt32(out var number) => number switch
            {
                0 => "Pending",
                1 => "Claimed",
                2 => "InProgress",
                3 => "Completed",
                4 => "Failed",
                5 => "Cancelled",
                6 => "ReconciliationNeeded",
                _ => null
            },
            _ => null
        };
        return status?.ToLowerInvariant() switch
        {
            "pending" or "claimed" or "inprogress" => "accepted",
            "completed" => "completed",
            "cancelled" => "cancelled",
            "failed" => "revoked",
            _ => "reconciliation-needed"
        };
    }

    /// <summary>
    /// The frozen approved mockup of a work item. A refusal is <see cref="InvalidDataException"/> with a reason that has no server text.
    /// A rejected token is only a failed download here; the next other worker call handles it.
    /// </summary>
    public async Task<byte[]> GetApprovedMockupAsync(Guid id, CancellationToken ct)
    {
        using var response = await httpClient.GetAsync($"api/worker/work-items/{id:D}/approved-mockup", ct);
        if (response.StatusCode != HttpStatusCode.OK) { throw new InvalidDataException($"the server answered HTTP {(int)response.StatusCode}"); }
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("the content type is not text/html");
        }
        var body = await response.Content.ReadAsByteArrayAsync(ct);
        return body.Length > 0 ? body : throw new InvalidDataException("the body is empty");
    }

    public async Task<IReadOnlyList<PRFactoryCommand>> DrainCommandsAsync(Guid id, Guid lease, CancellationToken ct)
    {
        using var response = await httpClient.GetAsync($"api/worker/work-items/{id:D}/agent-commands?leaseToken={lease:D}", ct);
        await RejectTokenAsync(response, ct);
        await RejectLostLeaseAsync(response, id, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync(PRFactoryWorkItemJson.Default.PRFactoryCommandDrainResponse, ct))?.Commands ?? [];
    }

    public async Task AckCommandsAsync(Guid id, Guid lease, List<PRFactoryCommandAck> acks, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync($"api/worker/work-items/{id:D}/agent-commands/ack",
            new PRFactoryCommandAckRequest(lease, acks), PRFactoryWorkItemJson.Default.PRFactoryCommandAckRequest, ct);
        await RejectTokenAsync(response, ct);
        await RejectLostLeaseAsync(response, id, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task<PRFactoryStreamResponse> UploadStreamAsync(Guid id, PRFactoryStreamBatch batch, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync($"api/worker/work-items/{id:D}/agent-stream",
            batch, PRFactoryWorkItemJson.Default.PRFactoryStreamBatch, ct);
        await RejectTokenAsync(response, ct);
        await RejectLostLeaseAsync(response, id, ct);
        if ((int)response.StatusCode is >= 400 and < 500 and not (408 or 429))
        {
            throw new PRFactoryStreamRejectedException(response.StatusCode, await DescribeAsync(response, ct));
        }
        await EnsureSuccessAsync(response, ct);
        var receipt = await response.Content.ReadFromJsonAsync(PRFactoryWorkItemJson.Default.PRFactoryStreamResponse, ct);
        if (receipt?.Accepted != true)
        {
            throw new HttpRequestException("PRFactory did not accept agent stream");
        }

        return receipt;
    }

    public async Task UploadArtefactsAsync(Guid id, Guid? lease, List<PRFactoryArtefactFile> artefacts, CancellationToken ct)
    {
        await UploadArtefactPayloadAsync(id, System.Text.Json.JsonSerializer.Serialize(
            new PRFactoryArtefactRequest(artefacts, lease), PRFactoryWorkItemJson.Default.PRFactoryArtefactRequest), ct);
    }

    public async Task UploadArtefactPayloadAsync(Guid id, string payload, CancellationToken ct)
    {
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var response = await httpClient.PostAsync($"api/worker/artefacts/{id:D}", content, ct);
        await RejectTokenAsync(response, ct);
        await RejectLostLeaseAsync(response, id, ct);
        if ((int)response.StatusCode is >= 400 and < 500 and not (408 or 429))
        {
            var details = Mask(await response.Content.ReadAsStringAsync(ct));
            throw new InvalidDataException($"PRFactory rejected artefacts (HTTP {(int)response.StatusCode}): {details[..Math.Min(details.Length, 2000)]}");
        }
        await EnsureSuccessAsync(response, ct);
    }

    /// <summary>Returns the remote WIP branch the server asks this machine to delete once the ticket completed.</summary>
    public async Task<string?> CompleteAsync(Guid id, Guid? lease, string? markdown, CancellationToken ct,
        string? branch = null, string? commit = null, PRFactoryRemotePublication? publication = null,
        List<PRFactoryRepositoryFreshnessRequest>? repositoryResults = null, PRFactoryUsageReport? usage = null)
    {
        using var response = await httpClient.PostAsJsonAsync($"api/worker/complete/{id:D}",
            new PRFactoryCompletionRequest(true, markdown, branch, commit, string.Empty, lease, publication, repositoryResults, usage), PRFactoryWorkItemJson.Default.PRFactoryCompletionRequest, ct);
        await RejectTokenAsync(response, ct);
        await RejectLostLeaseAsync(response, id, ct);
        await EnsureSuccessAsync(response, ct);
        var receipt = await response.Content.ReadFromJsonAsync(PRFactoryWorkItemJson.Default.PRFactoryCompletionResponse, ct);
        if (receipt?.Accepted != true)
        {
            throw new HttpRequestException("PRFactory did not accept completion");
        }
        return receipt.CleanupWipBranch;
    }

    public async Task FailAsync(Guid id, Guid? lease, string error, CancellationToken ct, bool shouldRetry = false, string details = "")
    {
        using var response = await httpClient.PostAsJsonAsync($"api/worker/fail/{id:D}",
            new PRFactoryFailureRequest(error, details, shouldRetry, string.Empty, lease), PRFactoryWorkItemJson.Default.PRFactoryFailureRequest, ct);
        await RejectTokenAsync(response, ct);
        await RejectLostLeaseAsync(response, id, ct);
        await EnsureSuccessAsync(response, ct);
        var receipt = await response.Content.ReadFromJsonAsync(PRFactoryWorkItemJson.Default.PRFactoryFailureResponse, ct);
        if (receipt?.Acknowledged != true)
        {
            throw new HttpRequestException("PRFactory did not acknowledge failure");
        }
    }
}
