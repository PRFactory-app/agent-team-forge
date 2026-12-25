using System.Text.RegularExpressions;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>Display remote identities without credentials or changes to their spelling.</summary>
public static partial class RemoteDisplay
{
    public static string Redact(string? remote) => remote is null ? "(unset)" : UserInfo().Replace(remote, "$1://");

    /// <summary>Removes credentials from free text, such as git stderr, and keeps the text around them.</summary>
    public static string RedactText(string text)
    {
        text = TextUserInfo().Replace(text, "$1");
        text = UrlQuery().Replace(text, "$1");
        text = SecretPair().Replace(text, "$1***");
        return Token().Replace(text, "***");
    }

    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9+.-]*)://[^/?#]*@")]
    private static partial Regex UserInfo();

    // Unlike UserInfo, this one stops at whitespace and quotes, so it never joins two URLs of one text.
    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9+.-]*://)[^/?#\s'""]*@")]
    private static partial Regex TextUserInfo();

    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9+.-]*://[^\s'""?#]*)[?#][^\s'""]*")]
    private static partial Regex UrlQuery();

    [GeneratedRegex(@"((?:password|passwd|pwd|token|secret|api[_-]?key|authorization:\s*(?:basic|bearer))(?:\s*[=:]\s*|\s+(?<=(?:basic|bearer)\s+)))(?:""(?:\\.|[^""\\\n])*""?|'(?:\\.|[^'\\\n])*'?|[^\s'""&;,]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretPair();

    // GitHub, GitLab, Atlassian (Bitbucket) and Azure DevOps token formats.
    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{10,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{10,}|(?:ATBB|ATCTT3|ATATT3)[A-Za-z0-9_=-]{10,}|[A-Za-z0-9]{70,}AZDO[A-Za-z0-9]{4,}|[a-z2-7]{52})\b")]
    private static partial Regex Token();
}
