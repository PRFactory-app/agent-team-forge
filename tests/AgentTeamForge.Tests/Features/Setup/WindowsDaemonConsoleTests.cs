using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Host.Features.Setup;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;
using static AgentTeamForge.Tests.PRFactory.ChainHarness;

namespace AgentTeamForge.Tests.Features.Setup;

/// <summary>The window count applies to the full desktop, and one test redirects the console error stream.</summary>
[CollectionDefinition(nameof(WindowsDaemonConsoleTests), DisableParallelization = true)]
public sealed class WindowsDaemonConsole;

/// <summary>The helper processes of a daemon on Windows share its hidden console and open no terminal window.</summary>
[Collection(nameof(WindowsDaemonConsoleTests))]
public sealed class WindowsDaemonConsoleTests
{
    const int MaxNewWindows = 5;

    static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    static async Task<SpikeRig> CreateRigAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows consoles and terminal windows");
        var rig = new SpikeRig();
        await rig.InitAsync();
        var profile = Path.Combine(rig.StateDir, "profile.json");
        var json = JsonNode.Parse(File.ReadAllText(profile))!;
        json["auto_prune"] = false;
        File.WriteAllText(profile, json.ToJsonString());
        return rig;
    }

    static Task<IpcResponse> SendAsync(SpikeRig rig, IpcRequest request) =>
        new IpcClient(StateDirectory.Open(rig.StateDir), new SpikeLimits(), TimeSpan.FromMinutes(2)).SendAsync(request, Cancellation);

    static int DaemonPid(SpikeRig rig) => DaemonLock.ReadOwnerPid(StateDirectory.Open(rig.StateDir).LockFile) ?? 0;

    static Task<IpcResponse> WaitForDaemonAsync(SpikeRig rig) => Bounded.Until<IpcResponse>(async () =>
    {
        var response = await SendAsync(rig, new IpcRequest { Op = IpcProtocol.JobList });
        return response.Ok ? response : null;
    }, "the daemon to answer");

    [Theory]
    [InlineData("start")]
    [InlineData("client")]
    [InlineData("autostart")]
    public async Task Git_processes_of_the_daemon_open_no_new_terminal_window(string start)
    {
        using var rig = await CreateRigAsync();
        using var temp = new TempStateDir();
        var trace = Directory.CreateDirectory(temp.File("trace")).FullName;
        var repo = Directory.CreateDirectory(temp.File("repo")).FullName;
        Git(repo, "init", "-b", "main");
        Commit(repo, "base.txt", "base");
        var head = Git(repo, "rev-parse", "HEAD");
        // One removed and one kept checkout: more than 20 git processes must not run in a window test.
        var worktrees = Path.Combine(rig.StateDir, "worktrees");
        Assert.True(JobWorktree.Prepare(repo, Path.Combine(worktrees, "job_clean"), "atf/job-job_clean", head, Cancellation));
        Assert.True(JobWorktree.Prepare(repo, Path.Combine(worktrees, "job_dirty"), "atf/job-job_dirty", head, Cancellation));
        File.WriteAllText(Path.Combine(worktrees, "job_dirty", "new.txt"), "x");

        await StartDaemonAsync(rig, start, temp, new() { ["GIT_TRACE2_EVENT"] = trace });
        var before = Directory.GetFiles(trace).Length;
        using var windows = new WindowWatch(DaemonPid(rig));

        var response = await SendAsync(rig, new IpcRequest { Op = IpcProtocol.JobPruneWorktrees });

        await windows.AssertNoneOpenedAsync();
        Assert.True(response.Ok, response.Error);
        Assert.Equal(["kept", "removed"], response.Worktrees!.Select(r => r.Outcome).Order(StringComparer.Ordinal));
        Assert.InRange(Directory.GetFiles(trace).Length - before, 15, 20);
    }

    static async Task StartDaemonAsync(SpikeRig rig, string start, TempStateDir temp, Dictionary<string, string> environment)
    {
        if (start == "autostart")
        {
            // A literal copy of the script that 0.3.1 wrote, started as the Run entry starts it. The registry is not used.
            var log = Path.Combine(rig.StateDir, "daemon.log");
            var launcher = temp.File("autostart.vbs");
            File.WriteAllText(launcher, "Set shell = CreateObject(\"WScript.Shell\")\r\n" +
                $"shell.Environment(\"PROCESS\")(\"ATF_DAEMON_LOG\") = \"{log}\"\r\n" +
                $"shell.Run \"\"\"{Path.ChangeExtension(SpikeRig.Binary, ".exe")}\"\" daemon --state-dir \"\"{rig.StateDir}\"\"\", 0, False\r\n", Encoding.Unicode);
            var info = new ProcessStartInfo("wscript.exe") { UseShellExecute = false };
            foreach (var argument in new[] { "//B", "//Nologo", launcher }) { info.ArgumentList.Add(argument); }
            foreach (var (key, value) in environment) { info.Environment[key] = value; }
            using var script = Process.Start(info)!;
            await script.WaitForExitAsync(Cancellation);
        }
        else
        {
            string[] args = start == "start" ? ["start", "--state-dir", rig.StateDir] : ["client", "list", "--state-dir", rig.StateDir];
            var (exit, stdout, stderr) = await rig.RunToExitAsync(args, environment);
            Assert.True(exit == 0, stderr + stdout);
        }
        await WaitForDaemonAsync(rig);
    }

    [Fact]
    public async Task Daemon_answers_after_atf_start_ended()
    {
        using var rig = await CreateRigAsync();

        var (exit, stdout, stderr) = await rig.RunToExitAsync(["start", "--state-dir", rig.StateDir]);

        Assert.True(exit == 0, stderr + stdout);
        var pid = DaemonPid(rig);
        Assert.True(pid > 0);
        Assert.True((await rig.ClientAsync("list")).Ok);
        Assert.Equal(pid, DaemonPid(rig));
    }

    [Fact]
    public async Task Headless_job_finishes_and_opens_no_new_terminal_window()
    {
        using var rig = await CreateRigAsync();
        using var temp = new TempStateDir();
        await StartDaemonAsync(rig, "start", temp, []);
        using var windows = new WindowWatch(DaemonPid(rig));

        var job = (await SendAsync(rig, new IpcRequest
        {
            Op = IpcProtocol.JobSubmit,
            IdempotencyKey = "headless",
            Instruction = "say hi",
            Cwd = temp.Path,
            Workspace = temp.Path,
        })).Job!;
        var done = await Bounded.Until<IpcResponse>(async () =>
        {
            var response = await SendAsync(rig, new IpcRequest { Op = IpcProtocol.JobGet, JobId = job.JobId, Workspace = temp.Path });
            return response.Job?.Status is "completed" or "failed" ? response : null;
        }, "the job to end");

        await windows.AssertNoneOpenedAsync();
        Assert.Equal(("completed", "fake-result: say hi"), (done.Job!.Status, done.Job.Result));
    }

    [Fact]
    public async Task Start_shows_the_reason_when_the_daemon_process_cannot_start()
    {
        using var rig = await CreateRigAsync();
        var previous = Console.Error;
        using var error = new StringWriter();
        int exit;
        Console.SetError(error);
        try
        {
            exit = await SetupCommand.StartAsync(new Dictionary<string, string> { ["state-dir"] = rig.StateDir },
                Path.Combine(rig.StateDir, "missing", "atf.exe"));
        }
        finally { Console.SetError(previous); }

        Assert.Equal(1, exit);
        Assert.Matches(@"error: daemon could not start: \S+", error.ToString());
    }

    [Fact]
    public async Task Start_shows_the_reason_when_the_daemon_exits()
    {
        using var rig = await CreateRigAsync();
        DamageDatabase(rig);

        var (exit, _, stderr) = await rig.RunToExitAsync(["start", "--state-dir", rig.StateDir]);

        Assert.Equal(1, exit);
        Assert.Contains("not a database", stderr, StringComparison.Ordinal);
        Assert.Contains("daemon exited", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_command_and_tool_call_show_an_error_when_the_daemon_cannot_start()
    {
        using var rig = await CreateRigAsync();
        var daemon = await rig.StartDaemonAsync();
        var (_, client) = await rig.StartBridgeAsync("lead");
        await using var connected = client;
        OwnedProcesses.KillAbruptly(daemon);
        DamageDatabase(rig);

        var tool = await SpikeRig.CallAsync(client, "list_jobs", []);
        var (exit, _, stderr) = await rig.RunToExitAsync(["client", "list", "--state-dir", rig.StateDir]);

        Assert.Equal(IpcProtocol.DaemonUnavailable, tool.Error);
        Assert.NotEqual(0, exit);
        Assert.Contains("not a database", stderr, StringComparison.Ordinal);
    }

    static void DamageDatabase(SpikeRig rig)
    {
        var database = StateDirectory.Open(rig.StateDir).Database;
        File.Delete(database + "-wal");
        File.Delete(database + "-shm");
        File.WriteAllText(database, new string('x', 8192));
    }

    /// <summary>
    /// Watches the top-level terminal windows, visible and hidden. When more than the limit open, it ends the daemon of the
    /// rig, so a defect cannot fill the desktop.
    /// </summary>
    sealed class WindowWatch : IDisposable
    {
        readonly HashSet<nint> baseline;
        readonly HashSet<nint> opened = [];
        readonly CancellationTokenSource stop = new();
        readonly Task sampling;

        public WindowWatch(int daemonPid)
        {
            Assert.True(daemonPid > 0);
            var daemon = Process.GetProcessById(daemonPid);
            baseline = OperatingSystem.IsWindows() ? Terminals() : [];
            sampling = Task.Run(async () =>
            {
                using (daemon)
                {
                    while (!stop.IsCancellationRequested)
                    {
                        if (OperatingSystem.IsWindows()) { opened.UnionWith(Terminals().Except(baseline)); }
                        if (opened.Count > MaxNewWindows)
                        {
                            OwnedProcesses.KillAbruptly(daemon);
                            return;
                        }
                        await Task.Delay(50);
                    }
                }
            });
        }

        public async Task AssertNoneOpenedAsync()
        {
            // A window of a helper can show after the helper ended.
            await Task.Delay(1000);
            await stop.CancelAsync();
            await sampling;
            Assert.True(opened.Count == 0, $"{opened.Count} new terminal windows opened");
        }

        public void Dispose()
        {
            stop.Cancel();
            sampling.GetAwaiter().GetResult();
            stop.Dispose();
        }

        [SupportedOSPlatform("windows")]
        static HashSet<nint> Terminals()
        {
            var windows = new HashSet<nint>();
            var name = new char[64];
            EnumWindows((window, _) =>
            {
                var length = GetClassName(window, name, name.Length);
                if (new string(name, 0, length) is "CASCADIA_HOSTING_WINDOW_CLASS" or "ConsoleWindowClass" or "PseudoConsoleWindow")
                {
                    windows.Add(window);
                }
                return true;
            }, 0);
            return windows;
        }

        delegate bool WindowCallback(nint window, nint parameter);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool EnumWindows(WindowCallback callback, nint parameter);

        [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
        static extern int GetClassName(nint window, [Out] char[] name, int capacity);
    }
}
