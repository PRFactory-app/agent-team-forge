using System.Text.RegularExpressions;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>Display remote identities without credentials or changes to their spelling.</summary>
public static partial class RemoteDisplay
{
    public static string Redact(string? remote) => remote is null ? "(unset)" : UserInfo().Replace(remote, "$1://");

    /// <summary>Command output that may name URLs: also drops the query and fragment, where an access token can be.</summary>
    public static string RedactOutput(string text) => QueryOrFragment().Replace(Redact(text), "$1");

    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9+.-]*://[^\s?#]*)[?#]\S*")]
    private static partial Regex QueryOrFragment();

    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9+.-]*)://[^/?#]*@")]
    private static partial Regex UserInfo();
}
