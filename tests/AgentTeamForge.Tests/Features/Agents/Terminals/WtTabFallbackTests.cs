using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;

namespace AgentTeamForge.Tests.Features.Agents.Terminals;

public sealed class WtTabFallbackTests
{
    // Never a live process, so the poll accepts the sidecar without anything being tracked or stopped.
    static readonly string GoneWrapper = $"{int.MaxValue}|{DateTime.UtcNow.Ticks}";

    [Fact]
    public async Task LauncherThatFailsBeforeTheWrapperFallsBackToOneVisibleConsole()
    {
        using var state = new LaunchDir();
        var consoles = 0;
        var tabs = new WtTabControl(() => "wt.exe", (_, _) => Exits(1), wrapper =>
        {
            consoles++;
            File.WriteAllText(Path.ChangeExtension(wrapper, ".pid"), GoneWrapper);
            return Exits(0);
        });

        await tabs.StartAsync(state.Launch, "task", TestContext.Current.CancellationToken);

        Assert.Equal(1, consoles);
    }

    [Fact]
    public async Task LauncherFailureAfterTheWrapperClaimedWaitsForItsSidecar()
    {
        using var state = new LaunchDir();
        var wrapper = state.Launch.BootstrapPath;
        var consoles = 0;
        var late = Task.CompletedTask;
        var tabs = new WtTabControl(() => "wt.exe", (_, _) =>
        {
            File.WriteAllText(Path.ChangeExtension(wrapper, ".claim"), "");
            late = Task.Delay(1000).ContinueWith(_ => File.WriteAllText(Path.ChangeExtension(wrapper, ".pid"), GoneWrapper), TaskScheduler.Default);
            return Exits(1);
        }, _ => { consoles++; return Exits(0); });

        await tabs.StartAsync(state.Launch, "task", TestContext.Current.CancellationToken);
        await late;

        Assert.Equal(0, consoles);
        Assert.True(File.Exists(Path.ChangeExtension(wrapper, ".pid")));
    }

    [Fact]
    public async Task SecondCopyOfTheWrapperDoesNotStartAnotherAgent()
    {
        using var state = new LaunchDir();
        var wrapper = state.Launch.BootstrapPath;
        var runs = Path.ChangeExtension(wrapper, ".runs");
        var script = Encoding.UTF8.GetString(WtTabControl.WrapperBytes(state.Launch, "task", Path.ChangeExtension(wrapper, ".pid")));
        // Swap only the agent for a stub that records each start.
        script = Regex.Replace(script, @"(?m)^\$start\.FileName = .*$", "$$start.FileName = 'cmd.exe'\r");
        script = Regex.Replace(script, @"(?m)^\$start\.Arguments = .*$",
            _ => "$start.Arguments = " + PowerShellText.Quote("/c echo started>>\"" + runs + "\"") + "\r");
        await File.WriteAllTextAsync(wrapper, script, new UTF8Encoding(false), TestContext.Current.CancellationToken);

        var exits = await Task.WhenAll(RunScript(wrapper), RunScript(wrapper));

        Assert.Equal([0, 0], exits);
        Assert.Single(File.ReadAllLines(runs));
    }

    [Fact]
    public async Task Tab_launch_below_local_app_data_is_refused()
    {
        using var state = new LaunchDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp"));
        var tabsStarted = 0;
        var tabs = new WtTabControl(() => "wt.exe", (_, _) => { tabsStarted++; return Exits(0); }, _ => Exits(0));

        await Assert.ThrowsAsync<IOException>(() => tabs.StartAsync(state.Launch, "task", TestContext.Current.CancellationToken));

        Assert.Equal(0, tabsStarted);
    }

    static WindowsConsoleProcess Exits(int code) => WindowsConsoleProcess.Start("cmd.exe", ["/c", "exit", code.ToString()], newConsole: false);

    static async Task<int> RunScript(string script)
    {
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script }) { start.ArgumentList.Add(arg); }
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return process.ExitCode;
    }

    /// <summary>A launch directory outside AppData\Local, which the tab path rejects.</summary>
    sealed class LaunchDir : IDisposable
    {
        readonly string _path;

        public LaunchDir(string? root = null)
        {
            _path = Path.Combine(root ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".atf-test-" + Guid.NewGuid().ToString("N"));
            Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows wrapper");
            try { new WtTabControl().Preflight(InteractiveAgentKind.Claude); }
            catch (BackendNotStartedException ex) { Assert.Skip(ex.Message); }
            Directory.CreateDirectory(_path);
            Launch = new InteractiveLaunch(InteractiveAgentKind.Claude, "atftest", _path, null, null, Path.Combine(_path, "atftest.launch.ps1"));
        }

        public InteractiveLaunch Launch { get; }

        public void Dispose() => Directory.Delete(_path, recursive: true);
    }
}
