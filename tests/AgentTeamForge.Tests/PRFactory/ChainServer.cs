using System.Net;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Host.Features.PRFactory;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>Minimal PRFactory worker API: one claimable item, durable acceptance, artefacts and completion.</summary>
sealed class ChainServer(PRFactoryWorkItem item)
{
    public const string Url = "https://example.test";
    public PRFactoryWorkItem Item { get; } = item;
    /// <summary>A second claimable item on the same connection.</summary>
    public PRFactoryWorkItem? Second { get; set; }
    /// <summary>The server lists conflict-resolution-v1.</summary>
    public bool ConflictResolutionSupported { get; set; }
    public string? SecondAcceptedJobId { get; private set; }
    bool secondOffered = true;

    // The mockup version of each response, written as literal wire JSON (contract A).
    public bool ExplicitNullMockup { get; set; }
    public int? PollMockupVersion { get; set; }
    public int? ClaimMockupVersion { get; set; }
    public int? AcceptPostMockupVersion { get; set; }
    public int? AcceptGetMockupVersion { get; set; }

    public sealed record MockupRequest(Guid ItemId, string Method, string Path, string Query, string? Authorization, bool HasBody);
    public List<MockupRequest> MockupRequests { get; } = [];
    /// <summary>The answer of the download route (contract B), awaited outside the server lock.</summary>
    public Func<Guid, CancellationToken, Task<HttpResponseMessage>>? Mockup { get; set; }
    /// <summary>Each attempt to post the mockup notice; a non-null answer refuses it.</summary>
    public List<JsonElement> MockupNotices { get; } = [];
    /// <summary>The values of the server enum PRFactory.Domain.Features.Agents.Entities.AgentLifecycleState.
    /// PRFactory answers HTTP 400 to a whole agent-stream batch that has another member state.</summary>
    public static readonly string[] AgentLifecycleStates =
        ["Starting", "Running", "Waiting", "Idle", "Done", "Killed", "Failed", "Parked", "Interrupted"];
    public Func<HttpStatusCode?>? RefuseMockupNotice { get; set; }

    public static HttpResponseMessage Html(byte[] body, string contentType = "text/html; charset=utf-8")
    {
        var content = new ByteArrayContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        return new(HttpStatusCode.OK) { Content = content };
    }

    public static HttpResponseMessage NotAvailable() => new(HttpStatusCode.NotFound)
    {
        Content = new StringContent("{\"error\":\"The approved mockup is not available.\"}", Encoding.UTF8, "application/json")
    };
    public int Status { get; set; } = 1;
    public string? AcceptedJobId { get; private set; }
    public List<string> Artefacts { get; } = [];
    public List<JsonElement> Completions { get; } = [];
    public List<string> Failures { get; } = [];
    public bool Offered { get; set; } = true;
    public List<PRFactoryCommand> Commands { get; } = [];
    public List<JsonElement> Acks { get; } = [];
    public List<PRFactoryStreamLine> Lines { get; } = [];
    public bool BlobsSupported { get; set; }
    public bool LoseBlobResponse { get; set; }
    public HttpStatusCode? BlobRejection { get; set; }
    public HttpStatusCode? StreamRejection { get; set; }
    /// <summary>The server lists message-interrupt-v1.</summary>
    public bool MessageInterruptSupported { get; set; }
    /// <summary>Commands as literal wire JSON, so a test can send fields the production record would hide.</summary>
    public List<string> RawCommands { get; } = [];
    public List<JsonElement> Batches { get; } = [];
    public int StreamPosts { get; private set; }
    public List<BlobRequest> Blobs { get; } = [];
    public List<string> PollQueries { get; } = [];
    public List<string> UploadOrder { get; } = [];
    public bool MultiRepoSupported { get; set; }
    public bool BaseWipSupported { get; set; }
    /// <summary>The server speaks the Epic 52 safety-mode contract (lists sandbox-v1).</summary>
    public bool SandboxSupported { get; set; }
    /// <summary>The next claim is refused with 409 sandbox_v1_required.</summary>
    public bool RefuseClaimForSandbox { get; set; }
    public List<JsonElement> ClaimBodies { get; } = [];
    public List<JsonElement> AcceptBodies { get; } = [];
    public List<string> AcceptanceQueries { get; } = [];
    public string? AcceptanceReleaseIdOverride { get; set; }
    public bool HandoverRequested { get; set; }
    /// <summary>Returned with an accepted completion, like the server once the ticket reached Completed.</summary>
    public string? CleanupWipBranch { get; set; }
    /// <summary>Like the real server: a release makes the item pending again with the handover fields for the next claim.</summary>
    public bool ReleaseRequeues { get; set; }
    /// <summary>Pin: only this machine is offered the item once claimed. A release clears it.</summary>
    public Guid? Owner { get; private set; }

    /// <summary>The operator released the server acceptance; the item is offered afresh.</summary>
    public void Requeue() => (AcceptedJobId, AcceptedMachineId, Owner, Status, Offered) = (null, null, null, 1, true);
    public Guid? AcceptedMachineId { get; private set; }
    public List<Guid?> PollMachines { get; } = [];
    public List<Guid?> ClaimMachines { get; } = [];
    public List<JsonElement> WipReports { get; } = [];
    public HttpStatusCode? WipRejection { get; set; }
    public HttpStatusCode? WipFailureReportStatus { get; set; }
    public List<JsonElement> Releases { get; } = [];
    public List<JsonElement> RepositoryResults { get; } = [];
    public List<JsonElement> BaseConflicts { get; } = [];
    public Action? OnBlobUpload { get; set; }
    /// <summary>Sees every request first; a non-null answer replaces the server's own.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }
    /// <summary>A request that gets no answer until its caller cancels it.</summary>
    public Func<HttpRequestMessage, bool>? Hang { get; set; }

    public sealed record BlobRequest(string ContentType, byte[] Payload, Dictionary<string, string> Fields, byte[] File);

    static BlobRequest ReadBlob(HttpRequestMessage request)
    {
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("fake-token", request.Headers.Authorization.Parameter);
        Assert.Equal("blob-attachments-v1", Assert.Single(request.Headers.GetValues("X-PRFactory-Capability")));
        var type = request.Content!.Headers.ContentType!;
        Assert.Equal("multipart/form-data", type.MediaType);
        var boundary = type.Parameters.Single(p => p.Name == "boundary").Value!.Trim('"');
        var payload = request.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        byte[]? file = null;
        foreach (var part in Encoding.Latin1.GetString(payload).Split("--" + boundary)[1..^1])
        {
            var split = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            Assert.True(split >= 0);
            var headers = part[..split].Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var disposition = System.Net.Http.Headers.ContentDispositionHeaderValue.Parse(
                headers.Single(h => h.StartsWith("Content-Disposition:", StringComparison.Ordinal))["Content-Disposition:".Length..].Trim());
            var name = disposition.Name!.Trim('"');
            var bytes = Encoding.Latin1.GetBytes(part[(split + 4)..^2]);
            if (name == "File")
            {
                file = bytes;
                Assert.Equal(fields["FileName"], disposition.FileName!.Trim('"'));
                Assert.Contains("Content-Type: " + fields["MediaType"], headers);
            }
            else { fields.Add(name, Encoding.UTF8.GetString(bytes)); }
        }
        Assert.NotNull(file);
        Assert.Equal(file.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), fields["ByteCount"]);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file)), fields["Sha256"]);
        return new(type.ToString(), payload, fields, file);
    }

    public PRFactoryClient Client() =>
        new(PRFactoryClient.CreateHttpClient(Url, "fake-token", new Handler(Send)));

    Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (Hang?.Invoke(request) == true) { return Unanswered(ct); }
        if (!path.EndsWith("/approved-mockup", StringComparison.Ordinal)) { return Task.FromResult(Reply(request)); }
        var id = Guid.Parse(path.Split('/')[4]);
        lock (this)
        {
            MockupRequests.Add(new(id, request.Method.Method, path, request.RequestUri.Query,
                request.Headers.Authorization?.ToString(), request.Content is not null));
        }
        return Mockup?.Invoke(id, ct) ?? Task.FromResult(NotAvailable());
    }

    static async Task<HttpResponseMessage> Unanswered(CancellationToken ct)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new System.Diagnostics.UnreachableException();
    }

    /// <summary>A callback during a request, for what happens in the middle of a tick.</summary>
    public Action<string>? OnRequest { get; set; }

    HttpResponseMessage Reply(HttpRequestMessage request)
    {
        lock (this)
        {
            OnRequest?.Invoke(request.RequestUri!.AbsolutePath);
            if (Intercept?.Invoke(request) is { } intercepted) { return intercepted; }
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/worker/capabilities")
            {
                List<string> listed = [.. MultiRepoSupported ? ["multi-repo-v1"] : BaseWipSupported ? ["base-wip-v1"] : Array.Empty<string>(),
                    .. SandboxSupported ? ["sandbox-v1"] : Array.Empty<string>(),
                    .. MessageInterruptSupported ? ["message-interrupt-v1"] : Array.Empty<string>(),
                    .. ConflictResolutionSupported ? ["conflict-resolution-v1"] : Array.Empty<string>()];
                return Json("{\"capabilities\":[" + string.Join(",", listed.Select(c => "\"" + c + "\"")) + "]}");
            }
            if (path == "/api/work-item-blobs/capabilities")
            {
                return BlobsSupported ? Json("{\"protocolRevision\":2,\"capabilities\":[\"blob-attachments-v1\"]}")
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path == $"/api/work-item-blobs/work-items/{Item.Id:D}")
            {
                Assert.True(BlobsSupported);
                var blob = ReadBlob(request);
                Assert.Equal(ChainHarness.Machine.ToString("D"), blob.Fields["MachineId"]);
                Assert.Equal(AcceptedJobId, blob.Fields["JobId"]);
                Assert.Equal(Item.LeaseToken!.Value.ToString("D"), blob.Fields["LeaseToken"]);
                Assert.Equal(Item.AttemptCount.ToString(System.Globalization.CultureInfo.InvariantCulture), blob.Fields["Attempt"]);
                Assert.Equal((Item.RepositoryId ?? Guid.Empty).ToString("D"), blob.Fields["RepositoryId"]);
                var previous = Blobs.FirstOrDefault(b => b.Fields["ClientKey"] == blob.Fields["ClientKey"]);
                if (previous is not null) { Assert.Equal(previous.Payload, blob.Payload); Assert.Equal(previous.ContentType, blob.ContentType); }
                Blobs.Add(blob);
                UploadOrder.Add("blob");
                OnBlobUpload?.Invoke();
                if (BlobRejection is { } rejection) { return new HttpResponseMessage(rejection) { Content = new StringContent("blob rejected") }; }
                if (LoseBlobResponse) { LoseBlobResponse = false; throw new HttpRequestException("blob response lost"); }
                return Json("{\"id\":\"" + Guid.NewGuid() + "\"}");
            }
            if (path.EndsWith("/agent-commands", StringComparison.Ordinal))
            {
                return RawCommands.Count > 0 ? Json("{\"commands\":[" + string.Join(",", RawCommands) + "]}")
                    : Json(JsonSerializer.Serialize(new PRFactoryCommandDrainResponse([.. Commands]), PRFactoryWorkItemJson.Default.PRFactoryCommandDrainResponse));
            }
            if (path.EndsWith("/agent-stream", StringComparison.Ordinal))
            {
                StreamPosts++;
                var posted = JsonElement.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                if (posted.GetProperty("batchId").GetString()!.StartsWith("approved-mockup:", StringComparison.Ordinal))
                {
                    MockupNotices.Add(posted);
                    if (RefuseMockupNotice?.Invoke() is { } refusal) { return new HttpResponseMessage(refusal); }
                }
                if (StreamRejection is { } rejection) { return new HttpResponseMessage(rejection); }
                var stream = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                if (posted.GetProperty("events").EnumerateArray().Any(e => e.TryGetProperty("state", out var state)
                    && state.ValueKind == JsonValueKind.String && !AgentLifecycleStates.Contains(state.GetString())))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                }
                Batches.Add(JsonElement.Parse(stream));
                Lines.AddRange(JsonSerializer.Deserialize(stream, PRFactoryWorkItemJson.Default.PRFactoryStreamBatch)!.Lines);
                request.Content = new StringContent(stream);
                return ManagedWire.Reply(request)!;
            }
            var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            if (path.EndsWith("/handover-request", StringComparison.Ordinal))
            {
                Assert.True(BaseWipSupported);
                Assert.Contains("machineId=" + (AcceptedMachineId ?? ChainHarness.Machine).ToString("D"), request.RequestUri.Query);
                Assert.Contains("atfJobId=" + Uri.EscapeDataString(AcceptedJobId!), request.RequestUri.Query);
                return HandoverRequested ? Json("{\"requestId\":\"request-1\",\"reason\":\"move\",\"requestedAt\":\"2026-09-28T00:00:00Z\"}")
                    : new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path.EndsWith("/wip-publication", StringComparison.Ordinal))
            {
                var report = JsonElement.Parse(body!);
                WipReports.Add(report);
                if (WipFailureReportStatus is { } failing && !report.GetProperty("succeeded").GetBoolean())
                {
                    return new HttpResponseMessage(failing);
                }
                if (WipRejection is { } rejected)
                {
                    return new HttpResponseMessage(rejected) { Content = new StringContent("{\"error\":\"Invalid GitHub URL format\"}") };
                }
                return Json("{\"accepted\":true,\"receiptId\":\"" + report.GetProperty("publicationId").GetString()
                    + "\",\"verifiedHeadSha\":\"" + report.GetProperty("headSha").GetString() + "\"}");
            }
            if (path.Contains("/release/", StringComparison.Ordinal))
            {
                var release = JsonElement.Parse(body!);
                Releases.Add(release);
                UploadOrder.Add("release");
                if (ReleaseRequeues)
                {
                    Assert.Equal(Owner, release.GetProperty("machineId").GetGuid());
                    Assert.Equal(Item.LeaseToken, release.GetProperty("leaseToken").GetGuid());
                    (Owner, AcceptedMachineId, Item.LeaseToken) = (null, null, null);
                }
                HandoverRequested = false;
                if (ReleaseRequeues)
                {
                    Item.HandoverReleaseId = release.GetProperty("releaseId").GetString();
                    Item.HandoverRepositoryId = release.GetProperty("repositoryId").GetGuid();
                    Item.HandoverBaseCommitSha = release.GetProperty("baseCommitSha").GetString();
                    Item.StartFromBranch = release.GetProperty("wipBranchName").GetString();
                    Item.StartCommitSha = release.GetProperty("verifiedWipSha").GetString();
                    (AcceptedJobId, Status, Offered) = (null, 1, true);
                }
                return Json("{\"released\":true,\"releaseId\":\"" + release.GetProperty("releaseId").GetString()
                    + "\",\"verifiedWipSha\":\"" + release.GetProperty("verifiedWipSha").GetString() + "\"}");
            }
            if (path.EndsWith("/repository-result", StringComparison.Ordinal))
            {
                RepositoryResults.Add(JsonElement.Parse(body!));
                return Json("{\"accepted\":true}");
            }
            if (path.EndsWith("/base-conflict", StringComparison.Ordinal))
            {
                BaseConflicts.Add(JsonElement.Parse(body!));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (path.EndsWith("/agent-commands/ack", StringComparison.Ordinal))
            {
                foreach (var ack in JsonElement.Parse(body!).GetProperty("acks").EnumerateArray())
                {
                    Acks.Add(ack);
                    Commands.RemoveAll(c => c.CommandId == ack.GetProperty("commandId").GetGuid());
                    RawCommands.RemoveAll(c => c.Contains(ack.GetProperty("commandId").GetString()!, StringComparison.Ordinal));
                }
                return Json("{\"applied\":1}");
            }
            if (path.EndsWith("/poll", StringComparison.Ordinal))
            {
                PollQueries.Add(request.RequestUri.Query);
                var machine = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["machineId"] is { } polled ? Guid.Parse(polled) : (Guid?)null;
                PollMachines.Add(machine);
                if (Second is null && Owner is not null && Owner != machine) { return Json("{\"workItems\":[]}"); }
                List<string> offers = [.. Offered ? [ItemJson(Item, PollMockupVersion)] : Array.Empty<string>(),
                    .. Second is not null && secondOffered ? [ItemJson(Second, PollMockupVersion)] : Array.Empty<string>()];
                return Json("{\"workItems\":[" + string.Join(",", offers) + "]}");
            }
            if (path.Contains("/claim/", StringComparison.Ordinal))
            {
                ClaimBodies.Add(JsonElement.Parse(body!));
                if (RefuseClaimForSandbox)
                {
                    RefuseClaimForSandbox = false;
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent("{\"code\":\"sandbox_v1_required\",\"error\":\"needs sandbox-v1\"}", Encoding.UTF8, "application/json")
                    };
                }
                if (Second is not null && path.Contains(Second.Id.ToString("D"), StringComparison.Ordinal))
                {
                    secondOffered = false;
                    return Json("{\"workItem\":" + ItemJson(Second, ClaimMockupVersion) + "}");
                }
                Offered = false;
                var claimed = JsonElement.Parse(body!).GetProperty("machineId").GetGuid();
                ClaimMachines.Add(claimed);
                Owner = claimed;
                if (ReleaseRequeues) { Item.LeaseToken = Guid.NewGuid(); }
                return Json("{\"workItem\":" + ItemJson(Item, ClaimMockupVersion) + "}");
            }
            if (path.EndsWith("/atf-acceptance", StringComparison.Ordinal))
            {
                if (Second is not null && path.Contains(Second.Id.ToString("D"), StringComparison.Ordinal))
                {
                    if (request.Method == HttpMethod.Post) { SecondAcceptedJobId ??= JsonElement.Parse(body!).GetProperty("jobId").GetString(); }
                    return Json("{\"atfJobId\":\"" + SecondAcceptedJobId + "\",\"status\":1"
                        + Version(request.Method == HttpMethod.Post ? AcceptPostMockupVersion : AcceptGetMockupVersion) + "}");
                }
                if (request.Method == HttpMethod.Get) { AcceptanceQueries.Add(request.RequestUri.Query); }
                if (request.Method == HttpMethod.Post)
                {
                    var accept = JsonElement.Parse(body!);
                    AcceptBodies.Add(accept);
                    if (ReleaseRequeues && (accept.GetProperty("leaseToken").GetGuid() != Item.LeaseToken
                        || accept.GetProperty("machineId").GetGuid() != Owner))
                    {
                        return new HttpResponseMessage(HttpStatusCode.Conflict);
                    }
                    if (AcceptedJobId is null)
                    {
                        AcceptedJobId = accept.GetProperty("jobId").GetString();
                        AcceptedMachineId = accept.GetProperty("machineId").GetGuid();
                    }
                }
                else if (ReleaseRequeues && System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["machineId"]
                    != AcceptedMachineId?.ToString("D"))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound); // Revoked for every other machine.
                }
                return AcceptedJobId is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(WithVersion(JsonSerializer.Serialize(new PRFactoryAtfAcceptanceResponse(AcceptedJobId,
                        JsonElement.Parse(Status.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        HandoverReleaseId: AcceptanceReleaseIdOverride ?? Item.HandoverReleaseId,
                        HandoverRepositoryId: Item.HandoverRepositoryId,
                        HandoverBaseCommitSha: Item.HandoverBaseCommitSha,
                        StartFromBranch: Item.StartFromBranch, StartCommitSha: Item.StartCommitSha),
                        PRFactoryWorkItemJson.Default.PRFactoryAtfAcceptanceResponse),
                        request.Method == HttpMethod.Post ? AcceptPostMockupVersion : AcceptGetMockupVersion));
            }
            if (Status is 5 or 6 && (path.Contains("/artefacts/", StringComparison.Ordinal)
                || path.Contains("/complete/", StringComparison.Ordinal) || path.Contains("/fail/", StringComparison.Ordinal)))
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict); // Stale authority is rejected server-side too.
            }
            if (path.Contains("/artefacts/", StringComparison.Ordinal))
            {
                UploadOrder.Add("artefacts");
                Artefacts.Add(body!);
                return Json("{\"accepted\":true}");
            }
            if (path.Contains("/complete/", StringComparison.Ordinal))
            {
                UploadOrder.Add("complete");
                Completions.Add(JsonElement.Parse(body!));
                Status = 3;
                return Json(JsonSerializer.Serialize(new PRFactoryCompletionResponse(true, CleanupWipBranch),
                    PRFactoryWorkItemJson.Default.PRFactoryCompletionResponse));
            }
            if (path.Contains("/fail/", StringComparison.Ordinal))
            {
                Failures.Add(body!);
                Status = 4;
                return Json("{\"acknowledged\":true}");
            }
            throw new InvalidOperationException(path);
        }
    }

    string ItemJson(PRFactoryWorkItem of, int? version) =>
        WithVersion(JsonSerializer.Serialize(of, PRFactoryWorkItemJson.Default.PRFactoryWorkItem), version);

    static string Version(int? version) =>
        version is null ? "" : ",\"approvedMockupVersion\":" + version.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // The production name is removed first, so a wrong name there cannot make a test pass.
    string WithVersion(string json, int? version)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node.Remove("approvedMockupVersion");
        var text = node.ToJsonString();
        return text[..^1] + (version is null && ExplicitNullMockup ? ",\"approvedMockupVersion\":null" : Version(version)) + "}";
    }

    static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => reply(request, ct);
    }
}
