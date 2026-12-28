using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Load;

/// <summary>
/// Measurements of the published daemon against a generated database of 400 MB. They run only when a person starts
/// them (see CONTRIBUTING.md). Values are written to the result file before the assertions.
/// </summary>
[Trait("Category", "Load")]
public sealed class DaemonLoadMeasurement
{
    const int Samples = 20;

    [Fact(Explicit = true)]
    public async Task No_running_job()
    {
        using var load = await LoadRig.CreateAsync();
        await load.StartAsync();

        var window = await load.MeasureAsync();

        LoadRig.Report("A-no-running-job", window);
        Assert.True(window.CpuPercent < 2, $"cpu {window.CpuPercent:F2} %");
    }

    [Fact(Explicit = true)]
    public async Task Eight_quiet_jobs_with_relays()
    {
        using var load = await LoadRig.CreateAsync();
        await load.StartAsync();
        var held = await load.HoldJobsAsync(8);
        await load.StartRelaysAsync(held);

        var window = await load.MeasureAsync();

        LoadRig.Report("B-eight-quiet-jobs", window);
        foreach (var job in held) { Assert.Equal(JobStatus.Running, await load.StatusAsync(job)); }
        var (lead, wakeFile) = await load.PiLeadAsync();
        var extra = await load.SubmitAsync("extra", lead: lead);
        await load.WaitForAsync(extra, JobStatus.Completed);
        await Bounded.Until(() => File.Exists(wakeFile), "wake for the extra job");
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Single(await File.ReadAllLinesAsync(wakeFile, TestContext.Current.CancellationToken));
        await load.StopClientsAsync();
        Assert.Equal(0, window.Queries.Where(q => q.Key.Contains("INSERT INTO jobs", StringComparison.Ordinal)).Sum(q => q.Value.Calls));
        Assert.True(window.CpuPercent < 10, $"cpu {window.CpuPercent:F2} %");
    }

    /// <summary>A queued native Claude follow-up whose session is busy, and one fenced job in another session. No CPU limit.</summary>
    [Fact(Explicit = true)]
    public async Task Waiting_claude_follow_up()
    {
        using var load = await LoadRig.CreateAsync();
        await load.StartAsync();
        var held = await load.HoldJobsAsync(8);
        using (var db = LoadDatabase.Open(load.Database))
        {
            // Rows written while the daemon runs, so no restart recovery changes them.
            foreach (var (id, status, parent, session, options, fenced) in new[]
            {
                ("job_wait_parent", "completed", held[0], "session-wait", "", 0),
                ("job_wait_busy", "running", (string?)null, "session-wait", "", 0),
                ("job_wait_follow", "queued", "job_wait_parent", "", ";native_claude=1", 0),
                ("job_wait_fenced", "completed", null, "session-fenced", "", 1),
            })
            {
                LoadDatabase.Execute(db, """
                    INSERT INTO jobs(job_id,principal,team,target_agent,operation,idempotency_key,fingerprint,instruction,options,status,
                        accepted_at,updated_at,backend,cwd,parent_job_id,session_id,session_fenced)
                    VALUES ($id,'local-operator','spike-team','waiting','submit',$id,$id,'wait',$options,$status,$now,$now,'claude','/load/workspace',$parent,nullif($session,''),$fenced)
                    """, ("$id", id), ("$options", options), ("$status", status), ("$parent", parent), ("$session", session),
                    ("$fenced", fenced), ("$now", DateTimeOffset.UtcNow.ToString("O")));
            }
            LoadDatabase.Execute(db, "INSERT INTO dispatch_intents(job_id,state,created_at) VALUES ('job_wait_follow','unattempted',$now)",
                ("$now", DateTimeOffset.UtcNow.ToString("O")));
        }
        await load.StartRelaysAsync(held);
        Assert.Equal(JobStatus.Queued, await load.StatusAsync("job_wait_follow"));

        var window = await load.MeasureAsync();

        LoadRig.Report("C-waiting-claude-follow-up", window);
        Assert.Equal(JobStatus.Queued, await load.StatusAsync("job_wait_follow"));
        await load.StopClientsAsync();
        Assert.Equal(0, window.Queries.Where(q => q.Key.Contains("INSERT INTO jobs", StringComparison.Ordinal)).Sum(q => q.Value.Calls));
    }

    /// <summary>Condition B with the web console list each 5 s and the connector against a local HTTPS server. Three windows.</summary>
    [Fact(Explicit = true)]
    public async Task Console_and_connector()
    {
        using var load = await LoadRig.CreateAsync();
        using var server = new LocalPRFactory(load.Workspace);
        var (connected, _, error) = await RunWithInputAsync("local-test-token",
            ["prfactory", "connect", "--url", server.Url, "--ca-file", server.CaFile, "--repo-less", "true",
                "--token-scope", "tenant-wide", "--state-dir", load.State]);
        Assert.True(connected == 0, error);
        await load.StartAsync();
        var url = Regex.Match(string.Join('\n', load.Rig.DaemonLog), @"web console listening on (\S+)").Groups[1].Value.TrimEnd('/');
        using var http = new HttpClient { BaseAddress = new Uri(url + "/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await File.ReadAllTextAsync(Path.Combine(load.State, "web-console.key"), TestContext.Current.CancellationToken)).Trim());
        http.DefaultRequestHeaders.Add("Origin", url);

        using var stop = new CancellationTokenSource();
        var listFailures = 0;
        var polling = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var response = await http.GetAsync("api/jobs");
                if (!response.IsSuccessStatusCode) { listFailures++; }
                try { await Task.Delay(TimeSpan.FromSeconds(5), stop.Token); }
                catch (OperationCanceledException) { return; }
            }
        }, TestContext.Current.CancellationToken);

        var values = new List<double>();
        for (var window = 0; window < 3; window++)
        {
            var held = await load.HoldJobsAsync(8, "console-" + window);
            await load.StartRelaysAsync(held);
            var before = server.Requests;
            var measured = await load.MeasureAsync();
            LoadRig.Report("D-console-and-connector", measured);
            values.Add(measured.CpuPercent);
            foreach (var job in held) { Assert.Equal(JobStatus.Running, await load.StatusAsync(job)); }
            Assert.True(server.Requests > before, "the connector made no request in this window");
            await load.StopClientsAsync();
            foreach (var job in held) { load.Rig.Release(job); }
            foreach (var job in held) { await load.WaitForAsync(job, JobStatus.Completed); }
        }
        await stop.CancelAsync();
        await polling;
        LoadRig.Report("D-console-and-connector", string.Create(CultureInfo.InvariantCulture, $"median_cpu_percent={LoadRig.Median(values):F2}"));
        Assert.Equal(0, listFailures);
    }

    [Fact(Explicit = true)]
    public async Task Submit_to_start_time()
    {
        using var load = await LoadRig.CreateAsync();
        await load.StartAsync();
        var submitted = new List<(string Job, long At)>();
        for (var i = 0; i < Samples; i++)
        {
            var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var job = await load.SubmitAsync("start-" + i);
            submitted.Add((job, at));
            await load.WaitForAsync(job, JobStatus.Completed);
            await Task.Delay(i * 50, TestContext.Current.CancellationToken);
        }
        await load.StopAsync();

        var times = new List<double>();
        foreach (var (job, at) in submitted) { times.Add(await LoadRig.EventTimeAsync(load.Database, job, "attempt_started") - at); }
        Report("T13-submit-to-start", times);
    }

    [Fact(Explicit = true)]
    public async Task Capacity_release_to_start_time()
    {
        using var load = await LoadRig.CreateAsync();
        var profile = Path.Combine(load.State, "profile.json");
        await File.WriteAllTextAsync(profile, (await File.ReadAllTextAsync(profile, TestContext.Current.CancellationToken))
            .Replace("\"max_concurrent_jobs\": null", "\"max_concurrent_jobs\": 1", StringComparison.Ordinal), TestContext.Current.CancellationToken);
        await load.StartAsync();
        var pairs = new List<(string First, string Second)>();
        for (var i = 0; i < Samples; i++)
        {
            var first = await load.SubmitAsync("running-" + i, hold: true);
            await load.Rig.WaitForAckAsync(first);
            var second = await load.SubmitAsync("waiting-" + i);
            await Task.Delay(1_000 + i * 50, TestContext.Current.CancellationToken);
            Assert.Equal(JobStatus.Queued, await load.StatusAsync(second));
            load.Rig.Release(first);
            await load.WaitForAsync(second, JobStatus.Completed);
            pairs.Add((first, second));
        }
        await load.StopAsync();

        var times = new List<double>();
        foreach (var (first, second) in pairs)
        {
            var time = await LoadRig.EventTimeAsync(load.Database, second, "attempt_started")
                - await LoadRig.EventTimeAsync(load.Database, first, "completed");
            Assert.True(time >= 0, "the second job started before the first one ended");
            times.Add(time);
        }
        Report("T15-release-to-start", times);
    }

    [Fact(Explicit = true)]
    public async Task Message_to_wake_time()
    {
        using var load = await LoadRig.CreateAsync();
        await load.StartAsync();
        var (lead, wakeFile) = await load.PiLeadAsync();
        var ticket = await load.OkAsync(new IpcRequest { Op = IpcProtocol.ExternalTicket, LeadSessionId = lead, Workspace = load.Workspace, MemberName = "member" });
        var member = (await load.OkAsync(new IpcRequest { Op = IpcProtocol.ExternalJoin, LeadSessionId = lead, TicketToken = ticket.Token })).Member!;
        var samples = new List<(long Commit, long Wake, long Seq)>();
        var appends = 0;
        for (var i = 0; i < Samples; i++)
        {
            await Task.Delay(i * 50, TestContext.Current.CancellationToken);
            var clock = Stopwatch.StartNew();
            await load.OkAsync(new IpcRequest { Op = IpcProtocol.ExternalSend, MemberToken = member.MemberToken, Text = "message " + i });
            var committed = clock.ElapsedMilliseconds;
            var lines = await Bounded.Until<string[]>(async () =>
            {
                var all = File.Exists(wakeFile) ? await File.ReadAllLinesAsync(wakeFile, TestContext.Current.CancellationToken) : [];
                if (all.Length > appends) { return all; }
                await Task.Delay(1);
                return null;
            }, "wake append");
            var woke = clock.ElapsedMilliseconds;
            Assert.Equal(++appends, lines.Length);
            using var db = LoadDatabase.Open(load.Database, readOnly: true);
            var seq = LoadDatabase.Scalar(db, "SELECT max(seq) FROM external_messages");
            Assert.Contains($"inbox revision {seq}", lines[^1], StringComparison.Ordinal);
            samples.Add((committed, woke - committed, seq));
            await load.OkAsync(new IpcRequest { Op = IpcProtocol.ExternalLeadRead, LeadSessionId = lead, Workspace = load.Workspace });
        }
        await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        Assert.Equal(appends, (await File.ReadAllLinesAsync(wakeFile, TestContext.Current.CancellationToken)).Length);

        LoadRig.Report("T14-message-to-wake",
        [
            .. samples.Select((s, i) => $"sample={i} seq={s.Seq} commit_ms={s.Commit} wake_ms={s.Wake}"),
            string.Create(CultureInfo.InvariantCulture, $"median_wake_ms={LoadRig.Median(samples.Select(s => (double)s.Wake)):F0}"),
        ]);
    }

    /// <summary>
    /// Needs <c>ATF_HOST_BINARY</c> = the new build and <c>ATF_TEST_OLD_BINARY</c> = 0.2.19. The in-process steps use the
    /// data layer of this test build.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Upgrade_from_0_2_19()
    {
        var oldBinary = LoadRig.Setting("ATF_TEST_OLD_BINARY");
        using var first = await LoadRig.CreateAsync();
        var busy = TimeSpan.FromSeconds(20);
        var before = LoadDatabase.Content(first.Database);
        long Timed(Action action)
        {
            var clock = Stopwatch.StartNew();
            action();
            return clock.ElapsedMilliseconds;
        }
        var verify = Timed(() => JobDatabase.Verify(first.Database, busy));
        var backup = Timed(() => JobDatabase.Backup(first.Database, first.Database + ".backup", busy));
        var migrate = Timed(() => JobDatabase.Open(first.Database, busy));
        var after = LoadDatabase.Content(first.Database);

        using var second = await LoadRig.CreateAsync();
        string[] kept = ["jobs", "events", "external_messages", "prfactory_artefact_delivery"];
        var original = LoadDatabase.Content(second.Database, kept);
        var clock = Stopwatch.StartNew();
        var (exit, _, error) = await second.Rig.RunToExitAsync(["start", "--state-dir", second.State]);
        var start = clock.ElapsedMilliseconds;
        LoadRig.Report("T16-upgrade", $"verify_ms={verify} backup_ms={backup} migrate_ms={migrate} atf_start_ms={start} exit={exit}");
        Assert.True(exit == 0, error);
        Assert.Equal(0, (await second.Rig.RunToExitAsync(["stop", "--state-dir", second.State])).Exit);

        using (var db = LoadDatabase.Open(first.Database, readOnly: true))
        {
            Assert.Equal(42, LoadDatabase.Scalar(db, "SELECT max(version) FROM schema_migrations"));
        }
        Assert.Equal(before, after);
        Assert.Equal(original, LoadDatabase.Content(second.Database, kept));
        Assert.True(migrate <= 5_000, $"migration took {migrate} ms");

        var info = new ProcessStartInfo(oldBinary) { UseShellExecute = false, RedirectStandardError = true };
        foreach (var argument in new[] { "daemon", "--state-dir", second.State }) { info.ArgumentList.Add(argument); }
        using var old = Process.Start(info)!;
        var refusal = old.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var deadline = new CancellationTokenSource(Bounded.ScenarioDeadline);
        await old.WaitForExitAsync(deadline.Token);
        Assert.NotEqual(0, old.ExitCode);
        Assert.Contains("storage_SchemaTooNew", await refusal, StringComparison.Ordinal);
        Assert.Equal(original, LoadDatabase.Content(second.Database, kept));
    }

    static void Report(string name, List<double> times) => LoadRig.Report(name,
        "ms=" + string.Join(',', times.Select(t => t.ToString("F0", CultureInfo.InvariantCulture))),
        string.Create(CultureInfo.InvariantCulture, $"median_ms={LoadRig.Median(times):F0}"));

    static async Task<(int Exit, string Out, string Error)> RunWithInputAsync(string input, string[] args)
    {
        var info = new ProcessStartInfo(SpikeRig.Binary)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in args) { info.ArgumentList.Add(argument); }
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteLineAsync(input);
        process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(Bounded.ScenarioDeadline);
        await process.WaitForExitAsync(deadline.Token);
        return (process.ExitCode, await output, await error);
    }

    /// <summary>A loopback HTTPS server with a private CA: registers the machine and offers no work.</summary>
    sealed class LocalPRFactory : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        int _requests;

        public LocalPRFactory(string directory)
        {
            using var caKey = RSA.Create(2048);
            var caRequest = new CertificateRequest("CN=Load CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            request.CertificateExtensions.Add(san.Build());
            using var signed = request.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(8));
            using var withKey = signed.CopyWithPrivateKey(key);
            var leaf = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
            CaFile = Path.Combine(directory, "ca.pem");
            File.WriteAllText(CaFile, ca.ExportCertificatePem());
            _listener.Start();
            Url = $"https://localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(); }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
                    _ = ServeAsync(client, leaf);
                }
            });
        }

        public string Url { get; }
        public string CaFile { get; }
        public int Requests => Volatile.Read(ref _requests);

        async Task ServeAsync(TcpClient client, X509Certificate2 leaf)
        {
            using var owned = client;
            try
            {
                await using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(leaf);
                var buffer = new byte[64 * 1024];
                var read = 0;
                while (!Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var count = await tls.ReadAsync(buffer.AsMemory(read));
                    if (count == 0) { return; }
                    read += count;
                }
                var target = Encoding.ASCII.GetString(buffer, 0, read).Split(' ')[1];
                var body = target.Contains("/register", StringComparison.Ordinal)
                    ? "{\"machineId\":\"11111111-1111-1111-1111-111111111111\",\"heartbeatIntervalSeconds\":30}"
                    : target.Contains("/poll", StringComparison.Ordinal) ? "{\"workItems\":[]}" : "{}";
                Interlocked.Increment(ref _requests);
                await tls.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
                await tls.FlushAsync();
            }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { }
        }

        public void Dispose() => _listener.Stop();
    }
}
