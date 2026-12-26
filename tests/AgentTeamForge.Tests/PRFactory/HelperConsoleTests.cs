using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Processes;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>Helper processes of a PRFactory work item start without a console window; those of ordinary jobs start as before.</summary>
public sealed class HelperConsoleTests
{
    const int MaxTicks = 12;

    sealed record HelperStart(string[] Args, bool NoWindow)
    {
        /// <summary>The words are adjacent arguments; options such as -C may come first.</summary>
        public bool Runs(params string[] words) => Enumerable.Range(0, Math.Max(0, Args.Length - words.Length + 1))
            .Any(i => words.Index().All(w => Args[i + w.Index] == w.Item));

        public bool Pushes(string reference) => Args.Contains("push") && Args.Any(a => a.Contains(reference, StringComparison.Ordinal));

        public override string ToString() => $"CreateNoWindow={NoWindow}: {string.Join(' ', Args)}";
    }

    /// <summary>Records every helper that this flow, and flows started from it, start.</summary>
    static ConcurrentQueue<HelperStart> Record(ConcurrentQueue<HelperStart>? into = null)
    {
        var starts = into ?? new ConcurrentQueue<HelperStart>();
        HelperConsole.Starting.Value = info => starts.Enqueue(new([.. info.ArgumentList], info.CreateNoWindow));
        return starts;
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("cancelled")]
    [InlineData("handover")]
    public async Task PRFactory_helpers_start_without_a_console_window(string scenario)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Console windows exist only on Windows.");
        var item = new PRFactoryWorkItem
        {
            Id = Guid.NewGuid(),
            Type = "Implementation",
            TicketKey = "PRF-42",
            RepositoryId = Guid.NewGuid(),
            LeaseToken = Guid.NewGuid(),
            AgentType = PRFactoryAgentType.Codex,
            Prompt = "Implement the ticket",
        };
        using var h = new ChainHarness(item);
        h.Server.BaseWipSupported = true;
        h.Server.BlobsSupported = scenario == "completed";
        var starts = Record();
        var (head, leadPath) = ("", "");
        (JobRecord Job, RunRef Run) lead = (null!, null!);

        // Plays the agent after each connector tick; true once the end state is reached.
        await RunConnectorAsync(async (tick, ct) =>
        {
            await h.Adapter(baseWip: true).TickAsync(ChainHarness.Machine, ct);
            if (tick == 1)
            {
                lead = h.StartOne();
                leadPath = lead.Job.Cwd!;
                head = ChainHarness.Commit(leadPath, "feature.txt", "implemented\n");
                if (scenario == "handover")
                {
                    Assert.True(h.Store.Complete(lead.Run, "done"));
                    h.Server.HandoverRequested = true;
                }
                return false;
            }
            if (tick == 2 && scenario == "completed") { Assert.True(h.Store.Complete(lead.Run, "done")); }
            if (tick == 2 && scenario == "cancelled") { h.Server.Status = 5; }
            return scenario switch
            {
                "completed" => h.Server.Completions.Count > 0,
                "cancelled" => h.Store.GetJob(lead.Job.JobId)!.Status == JobStatus.Cancelled,
                _ => h.Server.Releases.Count > 0 && !Directory.Exists(leadPath),
            };
        });

        Assert.Empty(h.Server.Failures);
        Assert.Contains(starts, s => s.Runs("worktree", "add"));
        Assert.Contains(starts, s => s.Pushes("refs/heads/wip/"));
        switch (scenario)
        {
            case "completed":
                Assert.Single(h.Server.Completions);
                Assert.Contains(h.Server.Blobs, b => b.Fields["Kind"] == "diff");
                Assert.Contains(starts, s => s.Pushes("refs/heads/prfactory/"));
                Assert.Contains(starts, s => s.Args.Contains("diff") && s.Args.Contains("--no-textconv"));
                break;
            case "cancelled":
                Assert.Equal(JobStatus.Cancelled, h.Store.GetJob(lead.Job.JobId)!.Status);
                Assert.Empty(h.Server.Completions);
                Assert.Null(h.RemoteHead("prfactory/" + item.Id));
                break;
            default:
                Assert.Equal(head, Assert.Single(h.Server.Releases).GetProperty("verifiedWipSha").GetString());
                Assert.False(Directory.Exists(leadPath));
                Assert.Contains(starts, s => s.Runs("worktree", "remove"));
                break;
        }
        AssertAll(starts, noWindow: true);
    }

    [Theory]
    [InlineData("github")]
    [InlineData("bitbucket")]
    public async Task Pull_request_helpers_start_without_a_console_window(string host)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Console windows exist only on Windows.");
        var github = host == "github";
        using var f = github ? new PullRequestTests.Fixture() : new PullRequestTests.Fixture(remote: PullRequestTests.BbRemote);
        using var stubs = new TempStateDir();
        var teams = new PRFactoryTeamStore(JobDatabase.Create(stubs.File("teams.db"), TimeSpan.FromSeconds(2)));
        var client = f.Client();
        var adapter = new PRFactoryWorkItems(PullRequestTests.Url, [new RepositoryMapping(f.Repo, stubs.Path)], teams, client,
            _ => throw new InvalidOperationException("no team job expected"), _ => null, () => { },
            pullRequests: f.DefaultRunnerExecutor(github ? "mikaelliljedahl" : null));

        var starts = new ConcurrentQueue<HelperStart>();
        var unexpected = new ConcurrentQueue<string>();
        var created = false;
        var replies = 0;
        await RunConnectorAsync(async (_, ct) =>
        {
            // Set here, so that only starts of the connector step are seen, not those of the test setup.
            Record(starts);
            var record = HelperConsole.Starting.Value!;
            // Every helper is redirected to a local script, so no real gh or git credential is ever reached.
            HelperConsole.Starting.Value = info =>
            {
                record(info);
                var args = string.Join(' ', info.ArgumentList);
                var reply = args switch
                {
                    "credential fill" when !github => "password=" + PullRequestTests.BbToken,
                    _ when !github => null,
                    _ when args.StartsWith("auth token ", StringComparison.Ordinal) => PullRequestTests.Token,
                    _ when args.StartsWith("api ", StringComparison.Ordinal) => PullRequestTests.Sha,
                    _ when args.StartsWith("pr list ", StringComparison.Ordinal) =>
                        "[" + (created ? PullRequestTests.Fixture.Entry(7, PullRequestTests.Sha) : "") + "]",
                    _ when args.StartsWith("pr create ", StringComparison.Ordinal) => "https://github.com/x/y/pull/7",
                    _ => null,
                };
                if (reply is null)
                {
                    unexpected.Enqueue(info.FileName + " " + args);
                    throw new InvalidOperationException("unexpected helper: " + info.FileName + " " + args);
                }
                created |= args.StartsWith("pr create ", StringComparison.Ordinal);
                var name = $"reply{++replies}";
                File.WriteAllText(stubs.File(name + ".txt"), reply + "\n");
                // stdin is read to the end, or the parent's write can hit a broken pipe.
                File.WriteAllText(stubs.File(name + ".cmd"), "@echo off\r\n"
                    + (info.RedirectStandardInput ? "findstr \"^\" >nul\r\n" : "") + $"type \"%~dp0{name}.txt\"\r\n");
                info.FileName = "cmd.exe";
                info.ArgumentList.Clear();
                info.ArgumentList.Add("/d");
                info.ArgumentList.Add("/c");
                info.ArgumentList.Add(stubs.File(name + ".cmd"));
            };
            await client.SupportsBaseWipAsync(ct);
            await adapter.TickAsync(null, ct);
            return f.Completions.Count + f.Failures.Count > 0;
        });

        Assert.Empty(unexpected);
        Assert.Empty(f.Failures);
        Assert.Single(f.Completions);
        if (github)
        {
            Assert.Contains(starts, s => s.Runs("auth", "token", "--user", "mikaelliljedahl"));
            var create = Assert.Single(starts, s => s.Runs("pr", "create"));
            Assert.True(create.Runs("--repo", "mikaelliljedahl/atf-demo"), create.ToString());
            Assert.True(create.Runs("--head", "prfactory/PRF-1"), create.ToString());
            Assert.True(create.Runs("--base", "main"), create.ToString());
        }
        else { Assert.Contains(starts, s => s.Runs("credential", "fill")); }
        AssertAll(starts, noWindow: true);
    }

    [Fact]
    public async Task Ordinary_job_helpers_start_as_before_when_the_connector_signals_the_dispatcher()
    {
        using var f = new JobFixture();
        using var source = new TempStateDir();
        ChainHarness.Git(source.Path, "init", "-b", "main");
        ChainHarness.Commit(source.Path, "base.txt", "base");
        var catalog = new BackendCatalog().Register(BackendCatalog.Fake, () => new ScriptedBackend(r =>
        [
            new BackendEvidence.Session(r.Correlation, "session-1"),
            new BackendEvidence.Result(r.Correlation, "done"),
        ]));
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, true, f.Admission, catalog.Names);
        using var dispatcher = new DispatchJob(f.Store, catalog, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        using var lifetime = new CancellationTokenSource(Bounded.ScenarioDeadline);
        var starts = Record();
        var loop = dispatcher.RunAsync(lifetime.Token);

        var job = accept.Execute(new SubmitJobRequest("ordinary", "work", null, false) { Cwd = source.Path, Worktree = true }).Job!;
        await Marked(async () =>
        {
            await RunHelperAsync("--version");
            dispatcher.Signal();
            return true;
        });
        await Bounded.Until(() => f.Store.GetJob(job.JobId)!.Status == JobStatus.Completed, "ordinary job completed");
        await RunHelperAsync("--exec-path");
        await lifetime.CancelAsync();
        await loop.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);

        Assert.True(Assert.Single(starts, s => s.Args.Contains("--version")).NoWindow);
        Assert.False(Assert.Single(starts, s => s.Args.Contains("--exec-path")).NoWindow);
        var ordinary = starts.Where(s => !s.Args.Contains("--version")).ToList();
        Assert.Contains(ordinary, s => s.Runs("worktree", "add"));
        AssertAll(ordinary, noWindow: false);
    }

    static void AssertAll(IEnumerable<HelperStart> starts, bool noWindow)
    {
        var wrong = starts.Where(s => s.NoWindow != noWindow).ToList();
        Assert.True(wrong.Count == 0, "Unexpected window setting:\n" + string.Join('\n', wrong));
    }

    /// <summary>Async, so the mark ends with this call, as it does with the connector loop.</summary>
    static async Task<T> Marked<T>(Func<Task<T>> action)
    {
        HelperConsole.HideInCurrentFlow();
        return await action();
    }

    static async Task RunHelperAsync(string argument)
    {
        using var process = NonInteractiveProcess.Start(new ProcessStartInfo("git")
        {
            ArgumentList = { argument },
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The real connector loop with a fake registration; it does not mark the flow itself.</summary>
    static async Task RunConnectorAsync(Func<int, CancellationToken, Task<bool>> onTick)
    {
        using var dir = new TempStateDir();
        WindowsPrivatePaths.Protect(dir.Path); // The temp directory inherits more access than a state directory may have.
        var state = StateDirectory.Open(dir.Path);
        Assert.Equal(0, PRFactoryConnection.Run(state, "connect", new Dictionary<string, string> { ["url"] = ChainServer.Url },
            ["--repo", $"{Guid.NewGuid():D}={dir.Path}"], new StringReader("fake-token\n")));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        ExceptionDispatchInfo? failure = null;
        var (ticks, done) = (0, false);
        await PRFactoryHeartbeat.RunAsync(state, stop.Token, () => new RegistrationHandler(), (_, _) => Task.CompletedTask,
            onConnected: async (_, _, _, _, ct) =>
            {
                // The loop logs and retries callback errors, so they are kept for the test here.
                try { done = await onTick(++ticks, ct); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
                if (done || failure is not null || ticks == MaxTicks) { stop.Cancel(); }
            });
        failure?.Throw();
        Assert.True(done, $"The end state was not reached in {ticks} ticks.");
    }

    sealed class RegistrationHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"machineId\":\"{ChainHarness.Machine:D}\",\"heartbeatIntervalSeconds\":1}}", Encoding.UTF8, "application/json")
            });
    }
}
