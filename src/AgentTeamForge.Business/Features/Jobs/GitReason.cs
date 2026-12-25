using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>Why a git command failed, for a reader of the ticket: without credentials, and short enough to show.</summary>
public static partial class GitReason
{
    const int Limit = 2000;
    const int Head = 600;
    // Room for the marker between the start and the end, with its line ends.
    const int MarkerRoom = 40;
    const string Removed = "[redacted]";

    /// <summary>
    /// Removes credentials. A URL ends only at whitespace: git prints a quote after a URL, but a quote can also be a part of the
    /// credential, so what follows it in the same word is removed too.
    /// </summary>
    public static string Redact(string text)
    {
        text = UserInfo().Replace(text, "://");
        text = Word().Replace(text, static word => RedactUrl(word.Value));
        text = AuthorizationHeader().Replace(text, "$1" + Removed);
        text = Scheme().Replace(text, "$1" + Removed);
        text = NamedSecret().Replace(text, "$1" + Removed);
        return KnownToken().Replace(text, Removed);
    }

    /// <summary>One pass over the word, not a pattern per separator: a remote chooses this text, and a pattern would be quadratic.</summary>
    static string RedactUrl(string word)
    {
        if (NetworkUrl().Match(word) is not { Success: true } url) { return word; }
        var rest = url.Index + url.Length;
        var query = word.AsSpan(rest).IndexOfAny('?', '#');
        var end = query < 0 ? word.Length : rest + query;
        var location = word[rest..end];
        if (word.IndexOf('@', end) >= 0 && location.Contains(':') && (!Authority().IsMatch(location) || HostPath().IsMatch(word, end)))
        {
            // The '@' can be a part of the query, or end a password with a raw '?' or '#'. The colon can be before that password.
            // It is a port or a part of the path only if the location is valid and no path follows the '@', as it does after a host.
            location = Removed;
        }
        else if (location.LastIndexOf('@') is var at and >= 0)
        {
            // A password with a raw '/' is still there.
            location = Removed + location[at..];
        }
        var suffix = word.Length - end > 1 ? word[end] + Removed : word[end..];
        return word[..rest] + location + suffix;
    }

    /// <summary>At most 2000 characters: the start, the end and always the final error line. Redact first: a cut can divide a credential.</summary>
    public static string Bound(string text)
    {
        if (text.Length <= Limit) { return text; }
        var (errorStart, errorEnd) = FinalErrorLine(text);
        var headEnd = Head;
        var tailStart = text.Length - (Limit - Head - MarkerRoom);
        var tailEnd = text.Length;
        if (errorStart < tailStart && errorEnd > headEnd)
        {
            // The line is not completely in the start or in the end: the last part begins with it, and the start gets what it leaves.
            // Text that is not longer than its marker stays. A marker only gets shorter when more text stays.
            var after = text.Length - errorEnd;
            var beforeCost = Math.Min(errorStart, Marker(errorStart, before: true).Length);
            var afterCost = Math.Min(after, Marker(after, before: false).Length);
            var spare = Limit - beforeCost - (errorEnd - errorStart) - afterCost;
            tailStart = errorStart;
            if (errorStart == beforeCost) { headEnd = errorStart; }
            else
            {
                headEnd = Math.Clamp(spare, 0, Math.Min(headEnd, errorStart));
                spare -= headEnd;
            }
            tailEnd = spare < 0 ? errorStart + Limit - beforeCost - Marker(text.Length - errorStart, before: false).Length
                : after == afterCost ? text.Length
                : Math.Min(text.Length, errorEnd + spare);
        }
        if (DividesPair(text, headEnd)) { headEnd--; }
        if (DividesPair(text, tailStart)) { tailStart++; }
        if (DividesPair(text, tailEnd)) { tailEnd--; }
        return text[..headEnd] + Marker(tailStart - headEnd, before: true) + text[tailStart..tailEnd] + Marker(text.Length - tailEnd, before: false);

        static bool DividesPair(string text, int at) => at > 0 && at < text.Length && char.IsSurrogatePair(text[at - 1], text[at]);
        static string Marker(int count, bool before) => count == 0 ? ""
            : string.Create(CultureInfo.InvariantCulture, $"\n[… {count} characters removed …]") + (before ? "\n" : "");
    }

    /// <summary>Git's stderr as a reason; null when git printed nothing.</summary>
    public static string? Of(string stderr) => stderr.Trim() is { Length: > 0 } text ? Bound(Redact(text)) : null;

    /// <summary>The full sentence about one git command that did not succeed.</summary>
    internal static string Describe(string[] args, JobWorktree.GitOutcome outcome)
    {
        var operation = "git " + (args[0] is "worktree" or "remote" && args.Length > 1 ? args[0] + " " + args[1] : args[0]);
        if (outcome.Result is { } result)
        {
            return Of(result.Error) is { } reason ? $"{operation} failed: {reason}"
                : $"{operation} failed with exit code {result.ExitCode} and gave no reason";
        }
        return operation + outcome.Stop switch
        {
            JobWorktree.GitStop.TimedOut => " did not finish within " + Duration(outcome.Limit),
            JobWorktree.GitStop.NotStarted => " could not start: ",
            JobWorktree.GitStop.Refused => " was not run: ",
            _ => " started but did not complete: ",
        } + (outcome.Detail is { } detail ? Of(detail) : "");
    }

    static string Duration(TimeSpan limit)
    {
        var (value, unit) = limit < TimeSpan.FromMinutes(1) ? (limit.TotalSeconds, "second") : (limit.TotalMinutes, "minute");
        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {unit}{(value == 1 ? "" : "s")}");
    }

    internal static bool IsErrorLine(ReadOnlySpan<char> line) =>
        line.StartsWith("fatal:", StringComparison.Ordinal) || line.StartsWith("error:", StringComparison.Ordinal);

    /// <summary>The last line that git marks as an error, or the last line with text when git is translated.</summary>
    static (int Start, int End) FinalErrorLine(string text)
    {
        (int, int)? last = null;
        for (var end = text.Length; end >= 0;)
        {
            var start = end == 0 ? 0 : text.LastIndexOfAny(['\n', '\r'], end - 1) + 1;
            var line = text.AsSpan(start, end - start);
            if (IsErrorLine(line)) { return (start, end); }
            if (last is null && !line.IsWhiteSpace()) { last = (start, end); }
            end = start - 1;
        }
        return last ?? (text.Length, text.Length);
    }

    // Only the separator is matched, not the scheme name, so a long word costs no backtracking.
    [GeneratedRegex(@"://[^/?#\r\n]*@")]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"\S+")]
    private static partial Regex Word();

    [GeneratedRegex(@"(?<!(?<![A-Za-z0-9+.-])file)://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NetworkUrl();

    // A host name or an IPv6 address, then an optional port and an optional path.
    [GeneratedRegex(@"^(?:[\w.-]+|\[[0-9a-f:.]+\])(?::[0-9]{1,5})?(?:/[^@]*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Authority();

    // Git adds a slash and a quote after a URL, and that is not a path.
    [GeneratedRegex(@"@[^@/]*/+[^/'""]")]
    private static partial Regex HostPath();

    [GeneratedRegex(@"(\b(?:Proxy-)?Authorization[""']?[ \t]*[:=][ \t]*)[^\r\n]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeader();

    [GeneratedRegex(@"(\b(?:Bearer|Basic)[ \t]+)[A-Za-z0-9._~+/=-]{16,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Scheme();

    // The name does not follow a path separator, so a file name in a path does not match. After a closing quote the rest of the word
    // is removed too, because the quote can be a part of the secret.
    [GeneratedRegex(@"(?<![\\/.\w-])([\w-]*(?:password|passwd|passphrase|secret|token|api[_-]?key|private[_-]key)[""']?[ \t]*[:=][ \t]*)(?:""[^""\r\n]*""?\S*|'[^'\r\n]*'?\S*|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedSecret();

    [GeneratedRegex(@"gh[a-z]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,}|glpat-[A-Za-z0-9_.-]{16,}|(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*")]
    private static partial Regex KnownToken();
}
