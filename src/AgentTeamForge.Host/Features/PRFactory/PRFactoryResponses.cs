using System.Net;
using System.Text.Json;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>Names the call and the server's answer in every refusal, so the daemon log shows what was refused and why.</summary>
public sealed partial class PRFactoryClient
{
    const int MaxErrorDetail = 300;
    static readonly string[] ErrorFields = ["code", "error", "title", "message", "detail"];

    /// <summary>"METHOD /path HTTP status: code: message". The query is left out because it can hold a lease token.</summary>
    static async Task<string> DescribeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var detail = await ErrorDetailAsync(response, ct);
        return $"{Endpoint(response.RequestMessage)} HTTP {(int)response.StatusCode}{(detail is null ? "" : ": " + detail)}";
    }

    static string Endpoint(HttpRequestMessage? request) => request is null ? "unknown endpoint" : $"{request.Method} {request.RequestUri?.AbsolutePath}";

    /// <summary>The server's error code and message on one line, without the worker token; null when the body has neither.</summary>
    static async Task<string?> ErrorDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string body;
        try { body = await response.Content.ReadAsStringAsync(ct); }
        catch (InvalidOperationException) { return null; } // An unknown charset must not hide the status.
        string? detail;
        try
        {
            using var json = JsonDocument.Parse(body);
            detail = ErrorText(json.RootElement);
        }
        catch (JsonException)
        {
            // An HTML error page of a proxy says nothing useful.
            detail = response.Content.Headers.ContentType?.MediaType == "text/plain" ? body : null;
        }
        if (string.IsNullOrWhiteSpace(detail)) { return null; }
        if (response.RequestMessage?.Headers.Authorization?.Parameter is { Length: > 0 } token)
        {
            detail = detail.Replace(token, "***", StringComparison.Ordinal);
        }
        detail = string.Join(' ', detail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        detail = string.Concat(detail.Where(c => !char.IsControl(c)));
        return detail.Length > MaxErrorDetail ? detail[..MaxErrorDetail] + "..." : detail;
    }

    static string? ErrorText(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) { return element.GetString(); }
        if (element.ValueKind != JsonValueKind.Object) { return null; }
        var parts = ErrorFields
            .Select(name => element.TryGetProperty(name, out var value) ? ErrorText(value) : null)
            .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct(StringComparer.Ordinal);
        return string.Join(": ", parts);
    }

    static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(await DescribeAsync(response, ct), null, response.StatusCode);
        }
    }

    static async Task RejectTokenAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new WorkerTokenRejectedException(await DescribeAsync(response, ct));
        }
    }

    static async Task RejectLostLeaseAsync(HttpResponseMessage response, Guid id, CancellationToken ct)
    {
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            throw new PRFactoryLeaseLostException(id, await DescribeAsync(response, ct));
        }
    }

    /// <summary>Links the request to its response and names the call in a connection or TLS error.</summary>
    sealed class EndpointHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                var response = await base.SendAsync(request, ct);
                response.RequestMessage ??= request;
                return response;
            }
            catch (HttpRequestException ex)
            {
                var cause = ex.InnerException is { } inner ? $" ({inner.Message})" : "";
                throw new HttpRequestException(ex.HttpRequestError, $"{Endpoint(request)}: {ex.Message}{cause}", ex, ex.StatusCode);
            }
        }
    }
}
