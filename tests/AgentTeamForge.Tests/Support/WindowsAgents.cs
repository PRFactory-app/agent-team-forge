using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Tests.Support;

/// <summary>
/// Real, harmless Windows processes for the run proof: a PowerShell agent, and "detached programs" (ping, 120 s) whose
/// parent has ended. Every process that a test started is ended by handle on dispose.
/// </summary>
sealed class WindowsAgents : IDisposable
{
    readonly List<Process> _owned = [];
    readonly List<string> _correlations = [];
    readonly List<(WtTabControl Tabs, InteractiveLaunch Launch)> _tabs = [];

    public WindowsAgents()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows Job Objects");
        // Outside AppData\Local, which the tab path rejects.
        Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".atf-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
    }

    public string Dir { get; }

    public static string Quote(string value) => PowerShellText.Quote(value);

    /// <summary>A script that starts <paramref name="count"/> programs which leave the process tree of its caller.</summary>
    string DetachedScript(string prefix, int count)
    {
        var script = new StringBuilder("$ErrorActionPreference = 'Stop'\r\n");
        for (var i = 0; i < count; i++)
        {
            var file = Path.Combine(Dir, $"{prefix}-{i}.pid");
            var inner = "(Start-Process ping -ArgumentList '-n','120','127.0.0.1' -PassThru -WindowStyle Hidden).Id | Set-Content -LiteralPath " + Quote(file);
            script.Append("powershell.exe -NoProfile -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(inner)) + " | Out-Null\r\n");
        }
        return script.ToString();
    }

    public List<Process> Detached(string prefix, int count)
    {
        List<Process> programs = [];
        for (var i = 0; i < count; i++)
        {
            var file = Path.Combine(Dir, $"{prefix}-{i}.pid");
            var until = DateTime.UtcNow + Bounded.ScenarioDeadline;
            int pid = 0;
            while (pid == 0)
            {
                Assert.True(DateTime.UtcNow < until, "no detached program: " + file);
                try { if (File.Exists(file)) { _ = int.TryParse(File.ReadAllText(file).Trim(), out pid); } }
                catch (IOException) { }
                if (pid == 0) { Thread.Sleep(50); }
            }
            var program = Own(Process.GetProcessById(pid));
            _ = program.Handle;
            programs.Add(program);
        }
        return programs;
    }

    public Process Own(Process process)
    {
        lock (_owned) { _owned.Add(process); }
        return process;
    }

    /// <summary>
    /// A headless agent: it starts its programs, says ready, then echoes one input line and ends with exit code 0.
    /// </summary>
    public (Process Agent, List<Process> Programs) Headless(string correlation, int detached = 0, Func<nint>? createJob = null)
    {
        var name = "h" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(Dir, name + ".ps1");
        File.WriteAllText(path, DetachedScript(name, detached)
            + "[Console]::Out.WriteLine('ready')\r\n$line = [Console]::In.ReadLine()\r\n[Console]::Out.WriteLine('got ' + $line)\r\n");
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", path }) { info.ArgumentList.Add(arg); }
        _correlations.Add(correlation);
        var agent = Own(WindowsRunJobs.Start(info, correlation, createJob)!);
        Assert.Equal("ready", agent.StandardOutput.ReadLine());
        return (agent, Detached(name, detached));
    }

    public void Track(string correlation) => _correlations.Add(correlation);

    /// <summary>A plain ping that no agent started.</summary>
    public Process Person()
    {
        var info = new ProcessStartInfo("ping", ["-n", "120", "127.0.0.1"])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = Dir };
        return Own(Process.Start(info)!);
    }

    /// <summary>
    /// A tab control that runs the real wrapper script without a window, with a PowerShell agent in place of the real one.
    /// With <paramref name="gap"/> the wrapper assigns the agent to its inner Job Object only after the agent's programs run.
    /// </summary>
    public WtTabControl Tabs(int detached = 0, bool gap = false, bool child = false)
    {
        try { new WtTabControl().Preflight(InteractiveAgentKind.Claude); }
        catch (BackendNotStartedException ex) { Assert.Skip(ex.Message); }
        return new WtTabControl(() => null, (_, _) => throw new InvalidOperationException("no tab host"), wrapper =>
        {
            var name = Path.GetFileName(wrapper).Split('.')[0];
            var agent = Path.Combine(Dir, name + ".agent.ps1");
            var childFile = Path.Combine(Dir, name + "-child.pid");
            File.WriteAllText(agent, DetachedScript(name, detached)
                + (child ? "(Start-Process ping -ArgumentList '-n','120','127.0.0.1' -PassThru -NoNewWindow -RedirectStandardOutput "
                    + Quote(Path.Combine(Dir, name + ".out")) + ").Id | Set-Content -LiteralPath " + Quote(childFile) + "\r\n" : "")
                + "Start-Sleep -Seconds 120\r\n");
            var script = File.ReadAllText(wrapper);
            script = Regex.Replace(script, @"(?m)^\$start\.FileName = [^\r\n]*", _ => "$start.FileName = 'powershell.exe'");
            // The prompt argument can hold line breaks.
            script = Regex.Replace(script, @"(?s)\$start\.Arguments = .*?(?=\r\n\$start\.WorkingDirectory)",
                _ => "$start.Arguments = " + Quote("-NoProfile -ExecutionPolicy Bypass -File \"" + agent + "\""));
            if (gap && detached > 0)
            {
                var last = Path.Combine(Dir, $"{name}-{detached - 1}.pid");
                script = Regex.Replace(script, @"(?m)^([ ]*)if \(-not \$native::AssignProcessToJobObject\(\$job",
                    m => $"{m.Groups[1].Value}while (-not (Test-Path -LiteralPath {Quote(last)})) {{ Start-Sleep -Milliseconds 100 }}\r\n{m.Value}");
                Assert.Contains("Test-Path -LiteralPath " + Quote(last), script);
            }
            File.WriteAllText(wrapper, script, new UTF8Encoding(true));
            return WindowsConsoleProcess.Start("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", wrapper], newConsole: false);
        });
    }

    public InteractiveLaunch Launch(string correlation)
    {
        var name = "atftest" + Guid.NewGuid().ToString("N")[..12];
        _correlations.Add(correlation);
        return new InteractiveLaunch(InteractiveAgentKind.Claude, name, Dir, null, null, Path.Combine(Dir, "wt", name + ".launch.ps1"))
        { RunCorrelation = correlation };
    }

    /// <summary>Starts a tab and waits until the agent has been reported.</summary>
    public async Task StartTab(WtTabControl tabs, InteractiveLaunch launch)
    {
        _tabs.Add((tabs, launch));
        await tabs.StartAsync(launch, "task", TestContext.Current.CancellationToken);
        await AgentReported(launch);
    }

    public Task AgentReported(InteractiveLaunch launch) =>
        Bounded.Until(() => File.Exists(Path.ChangeExtension(launch.BootstrapPath, ".agent")), "agent report");

    public void Register(WtTabControl tabs, InteractiveLaunch launch) => _tabs.Add((tabs, launch));

    public void Dispose()
    {
        foreach (var (tabs, launch) in _tabs)
        {
            try { tabs.StopOwned(launch); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException) { }
        }
        WindowsRunJobs.End(_correlations);
        foreach (var process in _owned)
        {
            try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
        foreach (var correlation in _correlations) { WindowsRunJobs.Forget(correlation); }
        for (var i = 0; ; i++)
        {
            try { Directory.Delete(Dir, recursive: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i == 50) { return; }
                Thread.Sleep(100);
            }
        }
    }
}

/// <summary>A headless backend over <see cref="WindowsAgents.Headless"/>: it runs until its agent ends.</summary>
sealed class WindowsStubBackend(WindowsAgents agents, int detached = 1) : IJobBackend
{
    public List<Process> Programs { get; } = [];
    public Process? Agent { get; private set; }
    public List<string?> Resumed { get; } = [];
    public List<string> Instructions { get; } = [];
    public Func<nint>? CreateJob { get; init; }
    public bool ThrowOnTerminate { get; init; }

    public IBackendRun Start(BackendRequest request)
    {
        Resumed.Add(request.ResumeSessionId);
        Instructions.Add(request.Instruction);
        var (agent, programs) = agents.Headless(request.Correlation, detached, CreateJob);
        Agent = agent;
        Programs.AddRange(programs);
        return new Run(this, agent, request.Correlation);
    }

    sealed class Run(WindowsStubBackend owner, Process agent, string correlation) : IBackendRun
    {
        public int? ProcessId => agent.Id;
        public bool OwnedChildAlive => !agent.HasExited;
        public bool DeliveryFailed => false;
        public Task DeliverAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async IAsyncEnumerable<BackendEvidence> ReadEvidenceAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new BackendEvidence.Ack(correlation);
            yield return new BackendEvidence.Session(correlation, "session-1");
            await agent.WaitForExitAsync(cancellationToken);
            yield return new BackendEvidence.Result(correlation, "done");
            yield return new BackendEvidence.EndOfOutput();
        }

        public void TerminateOwnedChild()
        {
            if (!agent.HasExited) { agent.Kill(entireProcessTree: true); agent.WaitForExit(5000); }
            if (owner.ThrowOnTerminate) { throw new IOException("test failure"); }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
