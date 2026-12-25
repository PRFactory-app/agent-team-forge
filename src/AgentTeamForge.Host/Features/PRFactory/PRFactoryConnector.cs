using System.Net;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Hosting;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>The daemon's connector: one long-lived authority per connected server, and a fresh adapter for each pass.</summary>
public sealed class PRFactoryConnector(StateDirectory state, PRFactoryTeamStore teams, Func<string, PRFactoryAuthority> createAuthority,
    Func<PRFactoryClient, PRFactorySettings, PRFactoryAuthority, PRFactoryQuestions, PRFactoryWorkItems> createAdapter,
    PRFactoryQuestions? questions = null)
{
    readonly PRFactoryQuestions questions = questions ?? new();
    readonly Lock publishing = new();

    public PRFactoryAuthority? Authority { get; private set; }

    public async Task RunAsync(CancellationToken ct, Action<string>? log = null, Func<HttpMessageHandler>? handlerFactory = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        try
        {
            await PRFactoryHeartbeat.RunAsync(state, ct, handlerFactory, delay, log,
                onConnected: TickAsync,
                onTokenRejected: token => Authority?.TransportFailureAsync(Guid.Empty, HttpStatusCode.Unauthorized, token) ?? Task.CompletedTask,
                activeWork: () => Authority is { } current && teams.Pending(current.Server).Count > 0,
                onUnavailable: token => Authority?.SuspendAsync(token) ?? Task.CompletedTask,
                onWaiting: AskFencedAsync);
        }
        finally
        {
            // Only after ticks and questions have stopped; the loop has disposed the HTTP client, which ends open requests.
            await questions.IdleAsync();
            Authority?.Dispose();
        }
    }

    async Task TickAsync(PRFactoryClient client, PRFactorySettings settings, Guid machineId, bool intake, CancellationToken ct)
    {
        if (Authority?.Server != settings.Url)
        {
            if (Authority is { } previous)
            {
                // The previous server's claims get no more ticks, so an unfinished token fence must be written now.
                await previous.RetryStopsAsync(ct);
                await questions.IdleAsync();
                previous.Dispose();
            }
            Authority = createAuthority(settings.Url);
        }
        await createAdapter(client, settings, Authority, questions).TickAsync(machineId, ct, intake);
        Publish(client, settings);
    }

    /// <summary>Runs beside a slow tick or machine heartbeat.</summary>
    async Task AskFencedAsync(PRFactoryClient client, PRFactorySettings settings, CancellationToken ct)
    {
        if (Authority is not { } current || current.Server != settings.Url) { return; }
        await createAdapter(client, settings, current, questions).AskFencedAsync(ct);
        Publish(client, settings);
    }

    void Publish(PRFactoryClient client, PRFactorySettings settings)
    {
        // Read and write as one step, so an older snapshot never replaces a newer one.
        lock (publishing) { PRFactoryConnection.PublishJoinTickets(state, teams, settings.Url, client.Bearer); }
    }
}
