using System.Net.Sockets;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Hosting;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>The connection state that the daemon gives to <c>atf prfactory status</c>.</summary>
public sealed record PRFactoryContactState(string State, DateTimeOffset? AcceptedAt = null, string? Detail = null)
{
    public const string Waiting = "waiting";
    public const string Unreachable = "unreachable";
    public const string Failed = "failed";
    public const string Stale = "stale";
    public const string Connected = "connected";
}

/// <summary>
/// The result of the latest registration or heartbeat, only in memory. Each result is bound to the settings version that the
/// attempt used, so a new <c>connect</c> or <c>login</c> makes it invalid.
/// </summary>
public sealed class PRFactoryContact(TimeProvider? clock = null)
{
    // One request can take 2 minutes, so a shorter limit would report a working machine as stale.
    static readonly TimeSpan MinimumLimit = TimeSpan.FromMinutes(3);

    sealed record Result(DateTime Settings, string State, DateTimeOffset At, TimeSpan Interval = default, string? Detail = null);

    readonly TimeProvider clock = clock ?? TimeProvider.System;
    volatile Result? latest;

    public void Accepted(DateTime settings, TimeSpan interval) =>
        latest = new(settings, PRFactoryContactState.Connected, clock.GetUtcNow(), interval);

    public void Failed(DateTime settings, Exception error, Func<string, string> mask)
    {
        var detail = error switch
        {
            HttpRequestException or StorageException or StateDirectoryException => error.Message,
            OperationCanceledException => "no answer within 2 minutes",
            _ => error.GetType().Name,
        };
        latest = new(settings, NoAnswer(error) ? PRFactoryContactState.Unreachable : PRFactoryContactState.Failed,
            clock.GetUtcNow(), Detail: mask(detail));
    }

    public void Failed(DateTime settings, string cause) =>
        latest = new(settings, PRFactoryContactState.Failed, clock.GetUtcNow(), Detail: cause);

    public PRFactoryContactState Read(DateTime settings)
    {
        if (latest is not { } result || result.Settings != settings) { return new(PRFactoryContactState.Waiting); }
        if (result.State != PRFactoryContactState.Connected) { return new(result.State, Detail: result.Detail); }
        var limit = result.Interval * 2 > MinimumLimit ? result.Interval * 2 : MinimumLimit;
        return new(clock.GetUtcNow() - result.At > limit ? PRFactoryContactState.Stale : PRFactoryContactState.Connected, result.At);
    }

    static bool NoAnswer(Exception error) => error switch
    {
        // An answer with a status, or a TLS failure, comes from a server that is there.
        HttpRequestException { StatusCode: not null } or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => false,
        HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                or HttpRequestError.ProxyTunnelError or HttpRequestError.ResponseEnded
        } => true,
        // .NET can report a connection reset as an unknown error.
        HttpRequestException => HasSocketError(error),
        OperationCanceledException => true,
        _ => false,
    };

    static bool HasSocketError(Exception? error) => error is not null && (error is SocketException || HasSocketError(error.InnerException));
}
