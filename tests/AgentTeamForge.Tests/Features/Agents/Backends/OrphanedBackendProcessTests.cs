using System.Diagnostics;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Backends;

public sealed class OrphanedBackendProcessTests
{
    [Fact]
    public void Only_processes_carrying_an_exact_run_marker_are_killed_including_descendants()
    {
        var run = Guid.NewGuid().ToString("N");
        // The grandchild is the system sleep: on macOS its marker is hidden, so it must be found through its parent.
        var marked = Start(info => OrphanedBackendProcess.Mark(info, run), "sleep 300 & echo $!; wait");
        var otherRun = Start(info => OrphanedBackendProcess.Mark(info, run + "0"), $"exec '{MarkerVisibleExecutable.Sleep}' 300");
        var lookalike = Start(info => info.Environment["X_ATF_RUN_CORRELATION"] = run, $"exec '{MarkerVisibleExecutable.Sleep}' 300");
        try
        {
            var grandchild = int.Parse(marked.StandardOutput.ReadLine()!, System.Globalization.CultureInfo.InvariantCulture);

            Assert.Equal(2, OrphanedBackendProcess.TerminateMarked([run]));

            Assert.True(marked.WaitForExit(TimeSpan.FromSeconds(10)));
            Assert.True(SpinWait.SpinUntil(() => !IsAlive(grandchild), TimeSpan.FromSeconds(10)));
            Assert.False(otherRun.HasExited);
            Assert.False(lookalike.HasExited);
        }
        finally
        {
            foreach (var process in new[] { marked, otherRun, lookalike })
            {
                try { OwnedProcessTermination.Kill(process); } catch (InvalidOperationException) { }
                process.Dispose();
            }
        }
    }

    [Fact]
    public void End_leaves_a_foreign_process_in_the_same_checkout()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows ownership is the Job Object");
        var run = Guid.NewGuid().ToString("N");
        var script = $"exec '{MarkerVisibleExecutable.Sleep}' 300";
        var owned = Start(info => OrphanedBackendProcess.Mark(info, run), script);
        var otherRun = Start(info => OrphanedBackendProcess.Mark(info, run + "0"), script);
        var foreign = Start(_ => { }, script);
        try
        {
            OrphanedBackendProcess.End([run]);

            Assert.True(owned.WaitForExit(TimeSpan.FromSeconds(10)));
            Assert.False(otherRun.HasExited);
            Assert.False(foreign.HasExited);
        }
        finally
        {
            foreach (var process in new[] { owned, otherRun, foreign })
            {
                if (!process.HasExited) { process.Kill(); }
                process.Dispose();
            }
        }
    }

    static Process Start(Action<ProcessStartInfo> tag, string script)
    {
        var info = new ProcessStartInfo(MarkerVisibleExecutable.Shell, ["-c", script]) { RedirectStandardOutput = true };
        tag(info);
        return Process.Start(info)!;
    }

    static bool IsAlive(int pid)
    {
        if (OperatingSystem.IsMacOS())
        {
            return DarwinProcess.Info(pid) is { IsZombie: false };
        }

        try
        {
            // A killed grandchild may linger as a zombie until init reaps it.
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[(stat.LastIndexOf(')') + 2)..][0] != 'Z';
        }
        catch (IOException)
        {
            return false;
        }
    }
}
