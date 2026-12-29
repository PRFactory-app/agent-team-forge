namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>One line of daemon.log, with its UTC time. The daemon copies stderr to the log.</summary>
public static class DaemonLog
{
    public static void Write(string message, TextWriter? writer = null) =>
        (writer ?? Console.Error).WriteLine($"[atf-daemon] {DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss.fff'Z'} {message}");
}
