using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;

namespace AgentTeamForge.Tests.Support;

/// <summary>A loopback PRFactory over TLS: it registers a machine, offers one repo-less ticket and counts the claims.</summary>
internal sealed class TlsServer : IDisposable
{
    public const string Token = "test-worker-token";
    readonly TempStateDir dir = new();
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource stop = new();
    readonly Guid ticket = Guid.NewGuid();
    public int Heartbeats;
    public int Claims;
    public volatile bool Offering = true;
    /// <summary>Answers every request with 401.</summary>
    public volatile bool Rejecting;
    /// <summary>Answers every request with 503.</summary>
    public volatile bool Failing;
    public int Refused;

    public TlsServer()
    {
        var (ca, leaf) = TestTls.Issue();
        CaFile = TestTls.WritePem(dir.Path, ca);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var tcp = await listener.AcceptTcpClientAsync(stop.Token);
                _ = Task.Run(async () =>
                {
                    using var owned = tcp;
                    try
                    {
                        await using var tls = new SslStream(tcp.GetStream());
                        await tls.AuthenticateAsServerAsync(leaf);
                        await ReplyAsync(tls);
                    }
                    catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException) { }
                });
            }
        });
    }

    public string CaFile { get; }
    public string Url => $"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/";

    public void Connect(string stateDir)
    {
        var options = new Dictionary<string, string>
        {
            ["url"] = Url,
            ["token-scope"] = "tenant-wide",
            ["repo-less"] = "true",
            ["ca-file"] = CaFile
        };
        Assert.Equal(0, PRFactoryConnection.Run(StateDirectory.Open(stateDir), "connect", options, [], new StringReader(Token)));
    }

    async Task ReplyAsync(Stream stream)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one, stop.Token) == 0) { return; }
            head.Append((char)one[0]);
        }
        var lines = head.ToString().Split("\r\n");
        var path = lines[0].Split(' ')[1];
        var length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } header
            ? int.Parse(header.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
        if (length > 0) { await stream.ReadExactlyAsync(new byte[length], stop.Token); }
        // A chunked body stays unread: the answer closes the connection.
        var (status, body) = ("200 OK", "{}");
        if (path.Contains("/machines/register", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref Heartbeats);
            body = "{\"machineId\":\"0f7c3a55-1f8e-4a52-9c1c-2f7c2b9b1d11\",\"heartbeatIntervalSeconds\":1}";
        }
        else if (path.Contains("/heartbeat", StringComparison.Ordinal)) { Interlocked.Increment(ref Heartbeats); }
        else if (path.Contains("/capabilities", StringComparison.Ordinal)) { body = "{\"capabilities\":[]}"; }
        else if (path.Contains("/poll", StringComparison.Ordinal))
        {
            body = Offering ? "{\"workItems\":[{\"id\":\"" + ticket + "\",\"type\":\"Implementation\",\"ticketKey\":\"PRF-42\"}]}"
                : "{\"workItems\":[]}";
        }
        else
        {
            if (path.Contains("/claim/", StringComparison.Ordinal)) { Interlocked.Increment(ref Claims); }
            status = "404 Not Found";
        }
        if (Rejecting || Failing)
        {
            Interlocked.Increment(ref Refused);
            (status, body) = (Rejecting ? "401 Unauthorized" : "503 Service Unavailable", "{}");
        }
        await stream.WriteAsync(Encoding.UTF8.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}"), stop.Token);
        await stream.FlushAsync(stop.Token);
    }

    public Task HeartbeatsAsync(int more)
    {
        var target = Volatile.Read(ref Heartbeats) + more;
        return Bounded.Until(() => Volatile.Read(ref Heartbeats) >= target, "more heartbeats");
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        dir.Dispose();
    }
}
