using System.Diagnostics;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class GitLongPathsTests
{
    [Fact]
    public void No_long_path_setting_is_added_off_Windows()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows gets the setting");
        using var state = new TempStateDir();
        var workspace = Directory.CreateDirectory(Path.Combine(state.Path, SandboxLaunch.PRFactoryWorkspaces, "token", "lead")).FullName;

        var git = new ProcessStartInfo("git");
        foreach (var argument in GitLongPaths.Arguments) { git.ArgumentList.Add(argument); }
        var agent = new ProcessStartInfo("agent");
        var applies = GitLongPaths.AppliesTo(state.Path, workspace);
        if (applies) { GitLongPaths.Apply(agent.Environment); }

        Assert.Empty(git.ArgumentList);
        Assert.False(applies);
        foreach (var info in new[] { git, agent })
        {
            info.Environment.TryGetValue(GitLongPaths.Variable, out var parameters);
            Assert.DoesNotContain("core.longpaths", parameters ?? "");
        }
    }
}
