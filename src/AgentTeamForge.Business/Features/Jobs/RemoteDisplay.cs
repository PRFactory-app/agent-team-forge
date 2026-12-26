namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>Display remote identities without credentials.</summary>
public static class RemoteDisplay
{
    public static string Redact(string? remote) => remote is null ? "(unset)" : GitReason.Redact(remote);
}
