namespace AgentTeamForge.Tests.Support;

/// <summary>A task text with the trailer that ATF really adds, for Claude transcript fixtures.</summary>
internal static class AtfPrompt
{
    public static string Trailer(string marker) =>
        "[AgentTeamForge correlation id: " + marker + " — internal marker, ignore this line]";

    public static string Task(string marker, string instruction = "work") => instruction + "\n\n" + Trailer(marker);

    /// <summary><see cref="Task"/> as the inside of a JSON string. The arguments must need no other escape.</summary>
    public static string Json(string marker, string instruction = "work") => instruction + "\\n\\n" + Trailer(marker);
}
