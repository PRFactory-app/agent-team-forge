using AgentTeamForge.Business.Features.Processes;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Hosting;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>Opt-in machine registration/heartbeat and connected work-item tick.</summary>
public static class PRFactoryHeartbeat
{
    static readonly TimeSpan FastTick = TimeSpan.FromSeconds(2);

    public static async Task RunAsync(StateDirectory state, CancellationToken ct,
        Func<HttpMessageHandler>? handlerFactory = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Action<string>? log = null,
        Func<PRFactoryClient, PRFactorySettings, Guid, bool, CancellationToken, Task>? onConnected = null,
        Func<CancellationToken, Task>? onTokenRejected = null, Func<bool>? activeWork = null,
        Func<CancellationToken, Task>? onUnavailable = null, string? machineName = null,
        PRFactoryContact? contact = null, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        machineName ??= Environment.MachineName;
        // Every connector step runs in this flow or in one started from it.
        HelperConsole.HideInCurrentFlow();
        delay ??= Task.Delay;
        log ??= _ => { };
        string? connection = null;
        HttpClient? http = null;
        PRFactoryClient? client = null;
        Guid? machineId = null;
        var interval = TimeSpan.FromSeconds(30);
        var failures = 0;
        var rejected = false;
        var caLogged = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var accepted = false;
                var version = default(DateTime);
                try
                {
                    // Before the settings are read: a result of an attempt that a connect overtakes must not count.
                    version = PRFactoryConnection.SettingsVersion(state);
                    // Before the settings are checked: an upgraded installation saves its old fingerprint even when
                    // its settings or token no longer work.
                    if (machineId is null && PRFactoryConnection.HasSettings(state))
                    {
                        PRFactoryMachineIdentity.Ensure(state, machineName);
                    }
                    var settings = PRFactoryConnection.LoadSettings(state);
                    if (settings is null)
                    {
                        if (onUnavailable is not null) { await onUnavailable(ct); }
                        http?.Dispose();
                        http = null;
                        client = null;
                        connection = null;
                        machineId = null;
                        await delay(TimeSpan.FromSeconds(5), ct);
                        continue;
                    }
                    // A token bound to another server (a relink in progress) is never sent; the next pass reads a coherent pair.
                    if (PRFactoryConnection.ReadToken(state, settings.Url) is not { } token)
                    {
                        contact?.Failed(version, "the saved token belongs to another server; connect again");
                        await delay(TimeSpan.FromSeconds(5), ct);
                        continue;
                    }
                    var key = settings.Url + "\n" + token + "\n" + settings.CaFile;
                    if (key != connection)
                    {
                        http?.Dispose();
                        http = null;
                        var handler = handlerFactory?.Invoke();
                        if (handler is null && settings.CaFile is not null)
                        {
                            try { handler = PRFactoryTrust.CreateHandler(settings.CaFile); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or FormatException)
                            {
                                // Fail closed: never fall back to the system store alone or to insecure validation.
                                contact?.Failed(version, PRFactoryClient.Mask($"the CA file {settings.CaFile} is unusable ({ex.GetType().Name})", []));
                                if (!caLogged)
                                {
                                    caLogged = true;
                                    log($"PRFactory CA file unusable ({ex.GetType().Name}); connector stopped until it is fixed or reconnected without --ca-file");
                                }
                                await delay(TimeSpan.FromSeconds(30), ct);
                                continue;
                            }
                        }
                        http = PRFactoryClient.CreateHttpClient(settings.Url, token, handler);
                        client = new PRFactoryClient(http);
                        connection = key;
                        machineId = null;
                        failures = 0;
                        rejected = PRFactoryConnection.IsRejected(state);
                    }
                    if (rejected && !PRFactoryConnection.IsRejected(state))
                    {
                        rejected = false; // An explicit reconnect re-enables registration.
                        machineId = null;
                    }
                    if (rejected)
                    {
                        if (onTokenRejected is not null) { await onTokenRejected(ct); }
                        await delay(TimeSpan.FromSeconds(5), ct);
                        continue;
                    }
                    if (machineId is null)
                    {
                        var registration = await client!.RegisterMachineAsync(machineName,
                            PRFactoryMachineIdentity.Ensure(state, machineName), ct);
                        machineId = registration.MachineId;
                        interval = TimeSpan.FromSeconds(Math.Clamp(registration.HeartbeatIntervalSeconds, 1, 3600));
                        log($"PRFactory machine registered: {machineId}");
                    }
                    else if (!await client!.HeartbeatMachineAsync(machineId.Value, ct))
                    {
                        machineId = null; // Server forgot this registration: register again.
                        throw new HttpRequestException("PRFactory machine registration expired");
                    }
                    failures = 0;
                    var acceptedAt = clock.GetTimestamp();
                    contact?.Accepted(version, interval);
                    accepted = true;
                    if (onConnected is not null)
                    {
                        await onConnected(client!, settings, machineId!.Value, true, ct);
                    }

                    // While teams are active, commands/answers/waits tick every ~2 s between machine heartbeats.
                    // New work is polled only in the first tick after a heartbeat. The time of the ticks counts in the interval.
                    TimeSpan Remaining() => interval - clock.GetElapsedTime(acceptedAt);
                    var configured = true;
                    while (onConnected is not null && activeWork?.Invoke() == true && Remaining() > FastTick)
                    {
                        await delay(FastTick, ct);
                        if (!StillConfigured(state, connection))
                        {
                            if (onUnavailable is not null) { await onUnavailable(ct); }
                            configured = false;
                            break;
                        }
                        if (Remaining() <= TimeSpan.Zero) { break; } // The wait took too long: the heartbeat goes first.
                        await onConnected(client!, settings, machineId!.Value, false, ct);
                    }
                    if (configured && Remaining() is var rest && rest > TimeSpan.Zero) { await delay(rest, ct); }
                }
                catch (WorkerTokenRejectedException ex)
                {
                    rejected = true;
                    // A reconnect may have replaced the token while this request was in flight;
                    // only the token the server actually rejected is marked.
                    if (StillConfigured(state, connection))
                    {
                        PRFactoryConnection.MarkRejected(state);
                    }
                    log($"PRFactory worker token rejected; remote connector stopped (run atf login again, or reconnect with a valid token); server answered {ex.Refusal}");
                    try
                    {
                        // Quiesce owned work without erasing acceptance identity.
                        if (onTokenRejected is not null) { await onTokenRejected(ct); }
                    }
                    catch (Exception fencing) when (fencing is not OutOfMemoryException && !(fencing is OperationCanceledException && ct.IsCancellationRequested))
                    {
                        log($"PRFactory token-rejection fencing deferred ({StorageException.Describe(fencing)})");
                    }
                    try { await delay(TimeSpan.FromSeconds(5), ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A failed work-item tick after an accepted heartbeat leaves the machine connected.
                    if (!accepted)
                    {
                        contact?.Failed(version, ex, text => client?.Mask(text) ?? PRFactoryClient.Mask(text, []));
                    }
                    try
                    {
                        if (onUnavailable is not null) { await onUnavailable(ct); }
                    }
                    catch (Exception suspend) when (suspend is not OutOfMemoryException && !(suspend is OperationCanceledException && ct.IsCancellationRequested))
                    {
                        // The same database outage can fail this too; it must not end the connector loop.
                        log($"PRFactory suspend deferred ({StorageException.Describe(suspend)})");
                    }
                    failures = Math.Min(failures + 1, 6);
                    var wait = TimeSpan.FromSeconds(Math.Min(60, 1 << (failures - 1)));
                    log($"PRFactory heartbeat failed ({ex.GetType().Name}{(ex is HttpRequestException or StorageException or StateDirectoryException ? ": " + ex.Message : "")}); retry in {wait.TotalSeconds}s");
                    try { await delay(wait, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                }
            }
        }
        finally { http?.Dispose(); }
    }

    static bool StillConfigured(StateDirectory state, string? connection)
    {
        try
        {
            var settings = PRFactoryConnection.LoadSettings(state);
            return settings is not null && settings.Url + "\n" + PRFactoryConnection.ReadToken(state, settings.Url) + "\n" + settings.CaFile == connection;
        }
        catch (Exception ex) when (ex is IOException or StateDirectoryException) { return false; }
    }
}
