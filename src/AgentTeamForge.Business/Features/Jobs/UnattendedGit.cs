using System.Text.Json.Nodes;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>
/// The git environment of a job that rebases without a person: no editor opens, and rerere neither stores nor replays a
/// resolution. Only the process gets it; ATF never writes a git configuration file.
/// </summary>
public static class UnattendedGit
{
    public const string Option = "unattended_git=1";

    public const string Config = "'rerere.enabled=false' 'rerere.autoupdate=false'";

    public static readonly (string Name, string Value)[] Variables =
        [("GIT_EDITOR", "true"), ("GIT_SEQUENCE_EDITOR", "true"), (GitLongPaths.Variable, Config)];

    public static bool Requested(string options) => JobOptions.Read(options, "unattended_git") == "1";

    /// <summary>Sets the variables when the job asks for them. An inherited git configuration list is kept; the last value wins.</summary>
    public static void Apply(IDictionary<string, string?> environment, string options)
    {
        if (!Requested(options)) { return; }
        foreach (var (name, value) in Variables.Where(v => v.Name != GitLongPaths.Variable)) { environment[name] = value; }
        RerereOff(environment);
    }

    /// <summary>Also for each git command of the daemon: it must not record or replay a resolution.</summary>
    public static void RerereOff(IDictionary<string, string?> environment)
    {
        environment.TryGetValue(GitLongPaths.Variable, out var existing);
        environment[GitLongPaths.Variable] = string.IsNullOrWhiteSpace(existing) ? Config : existing + " " + Config;
    }

    /// <summary>Codex builds the environment of its tool shells from <c>shell_environment_policy</c>.</summary>
    public static IEnumerable<string> CodexArguments(string options) => !Requested(options) ? []
        : Variables.SelectMany(v => new[] { "-c", $"shell_environment_policy.set.{v.Name}=" + JsonValue.Create(v.Value).ToJsonString() });
}
