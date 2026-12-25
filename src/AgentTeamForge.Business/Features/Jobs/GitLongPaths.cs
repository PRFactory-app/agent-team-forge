using AgentTeamForge.Business.Features.Agents.Backends;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>
/// Turns on core.longpaths on Windows for one git command or one agent process. ATF never writes a git configuration file: linked
/// worktrees share the configuration of the mapped repository, so a stored setting would reach the user's own checkout.
/// </summary>
public static class GitLongPaths
{
    /// <summary>The variable in which git itself passes <c>-c</c> to its child processes.</summary>
    public const string Variable = "GIT_CONFIG_PARAMETERS";
    public const string Entry = "'core.longpaths=true'";

    /// <summary>Test seam: replaces the platform check.</summary>
    internal static readonly AsyncLocal<bool?> ActiveOverride = new();

    public static bool Active => ActiveOverride.Value ?? OperatingSystem.IsWindows();

    /// <summary>For a git command of ATF; they come before the git subcommand.</summary>
    public static string[] Arguments => Active ? ["-c", "core.longpaths=true"] : [];

    /// <summary>For the git commands of an agent. The last value wins in git, so the entry is always the last one.</summary>
    public static void Apply(IDictionary<string, string?> environment)
    {
        environment.TryGetValue(Variable, out var existing);
        if (string.IsNullOrWhiteSpace(existing)) { environment[Variable] = Entry; }
        else if (!existing.EndsWith(Entry, StringComparison.Ordinal)) { environment[Variable] = existing + " " + Entry; }
    }

    /// <summary>Whether an agent in this directory gets the setting: only in a PRFactory workspace.</summary>
    public static bool AppliesTo(string? stateRoot, string? workingDirectory) =>
        Active && stateRoot is not null && workingDirectory is not null
        && SandboxLaunch.Contains(Path.Combine(Path.GetFullPath(stateRoot), SandboxLaunch.PRFactoryWorkspaces), Path.GetFullPath(workingDirectory));
}
