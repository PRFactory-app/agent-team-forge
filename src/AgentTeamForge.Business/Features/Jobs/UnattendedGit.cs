using System.Text.Json.Nodes;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>
/// The git environment of a job that rebases without a person: no editor opens, and rerere neither stores nor replays a
/// resolution. Only the process gets it; ATF never writes a git configuration file.
/// </summary>
public static class UnattendedGit
{
    public const string Option = "unattended_git=1";

    // The count variables leave GIT_CONFIG_PARAMETERS alone, so inherited settings and core.longpaths stay.
    // An inherited GIT_CONFIG_COUNT list is replaced.
    static readonly (string Name, string Value)[] Rerere =
    [
        ("GIT_CONFIG_COUNT", "2"),
        ("GIT_CONFIG_KEY_0", "rerere.enabled"), ("GIT_CONFIG_VALUE_0", "false"),
        ("GIT_CONFIG_KEY_1", "rerere.autoupdate"), ("GIT_CONFIG_VALUE_1", "false"),
    ];

    public static readonly (string Name, string Value)[] Variables = [("GIT_EDITOR", "true"), ("GIT_SEQUENCE_EDITOR", "true"), .. Rerere];

    public static bool Requested(string options) => JobOptions.Read(options, "unattended_git") == "1";

    /// <summary>Sets the variables when the job asks for them.</summary>
    public static void Apply(IDictionary<string, string?> environment, string options)
    {
        if (!Requested(options)) { return; }
        foreach (var (name, value) in Variables) { environment[name] = value; }
    }

    /// <summary>Also for each git command of the daemon: it must not record or replay a resolution.</summary>
    public static void RerereOff(IDictionary<string, string?> environment)
    {
        foreach (var (name, value) in Rerere) { environment[name] = value; }
    }

    /// <summary>Codex builds the environment of its tool shells from <c>shell_environment_policy</c>.</summary>
    public static IEnumerable<string> CodexArguments(string options) => !Requested(options) ? []
        : Variables.SelectMany(v => new[] { "-c", $"shell_environment_policy.set.{v.Name}=" + JsonValue.Create(v.Value).ToJsonString() });
}
