using System.Diagnostics;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Terminals;

public sealed class WtTabProofTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static Process Recorded(WindowsAgents agents, InteractiveLaunch launch, string extension) => agents.Own(Process.GetProcessById(
        int.Parse(File.ReadAllText(Path.ChangeExtension(launch.BootstrapPath, extension)).Split('|')[0])));

    [Fact]
    public async Task Closing_the_tab_ends_the_agent_while_the_daemon_holds_the_proof()
    {
        using var agents = new WindowsAgents();
        var correlation = Guid.NewGuid().ToString("N");
        var tabs = agents.Tabs(child: true);
        var launch = agents.Launch(correlation);
        await agents.StartTab(tabs, launch);
        var childFile = Path.Combine(agents.Dir, launch.AgentName + "-child.pid");
        await Bounded.Until(() => File.Exists(childFile) && new FileInfo(childFile).Length > 0, "child");
        var wrapper = Recorded(agents, launch, ".pid");
        var agent = Recorded(agents, launch, ".agent");
        var child = agents.Own(Process.GetProcessById(int.Parse(File.ReadAllText(childFile).Trim())));
        _ = (agent.Handle, child.Handle);

        Assert.Equal("joined", File.ReadAllText(Path.ChangeExtension(launch.BootstrapPath, ".proof")).Trim());
        var check = WindowsRunJobs.Check([correlation]);
        Assert.Equal(RunProof.Live, check.Proof);
        foreach (var process in new[] { wrapper, agent, child })
        {
            Assert.Contains(check.Processes, p => p.EndsWith($"(PID {process.Id})", StringComparison.Ordinal));
        }

        Assert.Equal([agent.Id, child.Id], WindowsRunMarker.Find([launch.AgentName]).Intersect([agent.Id, child.Id])
            .OrderBy(id => id == child.Id));

        wrapper.Kill();

        await agent.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await child.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await Bounded.Until(() => WindowsRunJobs.Check([correlation]).Proof == RunProof.Ended, "ended", TimeSpan.FromSeconds(5));
    }
}
