using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>Names the call and the server's answer in every refusal, so the daemon log shows what was refused and why.</summary>
public sealed partial class PRFactoryClient
{
    const int MaxErrorDetail = 300;
    static readonly string[] ErrorFields = ["code", "error", "title", "message", "detail"];

    internal string? Bearer => httpClient.DefaultRequestHeaders.Authorization?.Parameter;

    // Lease tokens this client was given; a server message can echo them.
    readonly ConcurrentDictionary<Guid, bool> leases = new();

    /// <summary>Masks this lease token in every server text from now on.</summary>
    public void Protect(Guid? lease)
    {
        if (lease is { } token) { leases[token] = true; }
    }

    async Task<string> DescribeAsync(HttpResponseMessage response, CancellationToken ct) =>
        Describe(response, (await ReadErrorAsync(response, ct)).Detail);

    /// <summary>"METHOD /path HTTP status: code: message". The query is left out because it can hold a lease token.</summary>
    static string Describe(HttpResponseMessage response, string? detail) =>
        $"{Endpoint(response.RequestMessage)} HTTP {(int)response.StatusCode}{(string.IsNullOrEmpty(detail) ? "" : ": " + detail)}";

    static string Endpoint(HttpRequestMessage? request) => request is null ? "unknown endpoint" : $"{request.Method} {request.RequestUri?.AbsolutePath}";

    /// <summary>The error code and the safe text of a JSON object body. Optional: a body that cannot be read never changes what the status means.</summary>
    async Task<(string? Code, string? Detail)> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? code = null;
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            string? Field(string name) => json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            code = Field("code"); // Kept when another field cannot be decoded: it can decide how a claim refusal is handled.
            var texts = ErrorFields.Select(Field).Where(text => !string.IsNullOrWhiteSpace(text)).Distinct(StringComparer.Ordinal);
            return (code, SafeText(string.Join(": ", texts)));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { return (code, code is null ? null : SafeText(code)); }
    }

    /// <summary>Server text for a log, a stored reason or the status: masked and at most 300 characters.</summary>
    string SafeText(string text)
    {
        text = Mask(text);
        return text.Length > MaxErrorDetail ? text[..MaxErrorDetail] + "..." : text;
    }

    /// <summary>One line without URL queries and the tokens that this client knows.</summary>
    internal string Mask(string text) => Mask(text, leases.Keys, Bearer);

    /// <summary>One line without URL queries, the given lease tokens and the bearer token.</summary>
    internal static string Mask(string text, IEnumerable<Guid> leases, string? bearer = null)
    {
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        text = UrlQuery().Replace(string.Concat(text.Where(c => !char.IsControl(c))), "");
        foreach (var secret in leases.SelectMany(lease => new[] { lease.ToString("D"), lease.ToString("N") }).Append(bearer))
        {
            if (!string.IsNullOrEmpty(secret)) { text = text.Replace(secret, "***", StringComparison.OrdinalIgnoreCase); }
        }
        return text;
    }

    [GeneratedRegex(@"\?\S+")]
    private static partial Regex UrlQuery();

    /// <summary>410 and 422 answer the request itself: the same call never succeeds later.</summary>
    internal static bool IsPermanentRefusal(HttpStatusCode? status) => status is HttpStatusCode.Gone or HttpStatusCode.UnprocessableEntity;

    async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(await DescribeAsync(response, ct), null, response.StatusCode);
        }
    }

    async Task RejectTokenAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new WorkerTokenRejectedException(await DescribeAsync(response, ct));
        }
    }

    async Task RejectLostLeaseAsync(HttpResponseMessage response, Guid id, CancellationToken ct)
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
