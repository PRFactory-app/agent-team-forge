namespace AgentTeamForge.Business.Features.Agents.Terminals;

internal static class InteractiveStartup
{
    // The parts of the line that ATF adds to a task; the transcript reader recognises a delivery by them.
    internal const string TrailerStart = "[AgentTeamForge correlation id: ";
    internal const string TrailerEnd = " — internal marker, ignore this line]";

    /// <summary>The start of the one-line prompt that points an agent at the file of a long task.</summary>
    internal const string ShimSentence = "Read the complete task in this UTF-8 file and follow it: ";

    // One bound covers tab startup, editor readiness and uncertain delivery evidence.
    internal static TimeSpan Timeout
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("ATF_INTERACTIVE_STARTUP_TIMEOUT_SECONDS");
            return int.TryParse(value, out var seconds) && seconds is >= 30 and <= 900
                ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromMinutes(3);
        }
    }
}

internal sealed class AgentStartupBlockedException(string reason, string hint) : Exception(hint)
{
    public string Reason { get; } = reason;
}
