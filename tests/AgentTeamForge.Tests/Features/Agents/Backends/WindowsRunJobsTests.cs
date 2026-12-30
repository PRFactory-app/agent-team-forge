using System.Diagnostics;
using System.Globalization;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Backends;

public sealed class WindowsRunJobsTests
{
    [Fact]
    public async Task End_stops_a_descendant_that_left_the_process_tree()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Job Objects are Windows only");
        using var state = new TempStateDir();
        var run = Guid.NewGuid().ToString("N");
        var pidFile = state.File("child.pid");
        using var foreign = Process.Start(Hidden("ping", ["-n", "120", "127.0.0.1"], state.Path))!;
        using var parent = OrphanedBackendProcess.Start(PowerShell(state.Path,
            $"$c = Start-Process ping -ArgumentList '-n','120','127.0.0.1' -PassThru -WindowStyle Hidden; Set-Content -LiteralPath '{pidFile}' $c.Id"), run)!;
        Process? child = null;
        try
        {
            await parent.WaitForExitAsync(TestContext.Current.CancellationToken);
            child = Process.GetProcessById(int.Parse(File.ReadAllText(pidFile), CultureInfo.InvariantCulture));

            Assert.Contains(OrphanedBackendProcess.Survivors([run]), s => s.EndsWith($"(PID {child.Id})", StringComparison.Ordinal));
            Assert.True(OrphanedBackendProcess.End([run]));

            Assert.True(child.WaitForExit(5000));
            Assert.False(OrphanedBackendProcess.HasMarkedProcess([run]));
            Assert.False(foreign.HasExited);
        }
        finally
        {
            child?.Kill();
            child?.Dispose();
            if (!foreign.HasExited) { foreign.Kill(); }
        }
    }

    [Fact]
    public async Task Process_is_in_its_job_before_it_runs()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Job Objects are Windows only");
        for (var i = 0; i < 20; i++)
        {
            var run = Guid.NewGuid().ToString("N");
            var info = PowerShell(Path.GetTempPath(),
                "$c = Start-Process ping -ArgumentList '-n','120','127.0.0.1' -PassThru -WindowStyle Hidden; $c.Id; 'reply:' + [Console]::In.ReadLine()");
            info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
            using var process = OrphanedBackendProcess.Start(info, run)!;
            try
            {
                var child = await process.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken);
                Assert.Contains(OrphanedBackendProcess.Survivors([run]), s => s.EndsWith($"(PID {child})", StringComparison.Ordinal));
                await process.StandardInput.WriteLineAsync("go");
                await process.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
                Assert.Equal("reply:go", await process.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken));
            }
            finally { OrphanedBackendProcess.End([run]); }
        }
    }

    static ProcessStartInfo PowerShell(string cwd, string script) =>
        Hidden("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], cwd);

    static ProcessStartInfo Hidden(string file, string[] args, string cwd)
    {
        var info = new ProcessStartInfo(file, args) { WorkingDirectory = cwd, CreateNoWindow = true, UseShellExecute = false };
        return info;
    }
}
