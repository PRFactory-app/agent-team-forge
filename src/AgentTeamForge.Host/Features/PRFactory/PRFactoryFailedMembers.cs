using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Jobs.Publication;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>A managed member whose latest job ended as failed; its step is decided by the lead.</summary>
internal sealed record FailedMember(string Name, string? Role, string Reason);

/// <summary>
/// A failed member does not decide a step: the result of the lead does. The delivery then names the member, its reason and
/// the work that it left. A member whose agent is gone, or that a person stopped, is not a failed member.
/// </summary>
public sealed partial class PRFactoryWorkItems
{
    const int MaxReasonChars = 1000;

    bool IsFailedMember(Guid id, string member, JobRecord job) =>
        member != "lead"
        && job is { Status: JobStatus.Failed, ReasonCode: not DaemonRestartAgentGone }
        && !job.IdempotencyKey.StartsWith("prf-revive:", StringComparison.Ordinal)
        && !teams.IsManagedKilled(server, id, member);

    IReadOnlyList<FailedMember> FailedMembers(Guid id, PRFactoryWorkItem item) =>
        [.. teams.ManagedMembers(server, id).GroupBy(m => m.Member)
            .Select(g => (Name: g.Key, Job: getJob(g.OrderBy(m => m.Turn).Last().JobId)))
            .Where(m => m.Job is not null && IsFailedMember(id, m.Name, m.Job))
            .Select(m => new FailedMember(m.Name, item.TeamPlan?.Members.FirstOrDefault(p => p.Name == m.Name)?.Role,
                FailureReason(m.Job!)))];

    HashSet<string> FailedMemberNames(Guid id, PRFactoryWorkItem item) =>
        [.. FailedMembers(id, item).Select(m => m.Name)];

    /// <summary>"code: message". Only a failed job has a message: the text of a cancelled one can be ordinary output.</summary>
    string FailureReason(JobRecord? job)
    {
        // Clean before Mask, which joins all lines.
        var message = job is { Status: JobStatus.Failed, ResultText: { Length: > 0 } raw }
            ? client.Mask(FailureText.Clean(raw)) : "";
        var code = job?.ReasonCode ?? "job failed";
        return message.Length > 0 ? code + ": " + message : code;
    }

    /// <summary>One line that cannot act as Markdown or HTML, for a code span.</summary>
    static string Span(string text) => "`" + text.ReplaceLineEndings(" ").Replace('`', '\'') + "`";

    /// <summary>The block that names each failed member; null when no member failed.</summary>
    async Task<string?> FailedMembersNoticeAsync(PRFactoryWorkItem item, Guid source)
    {
        // After a restart this client does not know the lease of a publish retry's source, which a reason can echo.
        if (teams.Get(server, source) is { } team) { client.Protect(Lease(team)); }
        var failed = FailedMembers(source, item);
        if (failed.Count == 0) { return null; }
        var repositories = WritableRepositories(item, source);
        var text = new StringBuilder(FailedMembersBlock.Header + "\n>");
        foreach (var member in failed)
        {
            text.Append($"\n> - {Span(member.Name)}");
            if (!string.IsNullOrWhiteSpace(member.Role)) { text.Append($" (role {Span(member.Role)})"); }
            text.Append($" failed: {Span(GitReason.Bound(member.Reason, MaxReasonChars))}");
            var stated = false;
            foreach (var repository in repositories)
            {
                if (repository.Members.FirstOrDefault(m => m.Name == member.Name) is not { } checkout) { continue; }
                var place = $"machine {Span(Environment.MachineName)} in {Span(checkout.Path)}, branch {Span(checkout.Branch ?? "none")}";
                string kept;
                try
                {
                    var head = await TeamWorkspace.Git(checkout.Path, "rev-parse", "HEAD");
                    var commits = await TeamWorkspace.Git(repository.LeadPath, "rev-list", "--count", "HEAD.." + head);
                    var status = await TeamWorkspace.Git(checkout.Path, "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none");
                    var dirty = status.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(line => !BranchPublisher.IsGeneratedUntracked(line));
                    List<string> parts = [];
                    if (commits != "0") { parts.Add(commits == "1" ? "1 commit" : commits + " commits"); }
                    if (dirty) { parts.Add("uncommitted changes"); }
                    if (parts.Count == 0) { continue; }
                    kept = $"It is kept on {place}: {string.Join(", ", parts)}.";
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException)
                {
                    kept = $"Work can remain on {place}.";
                }
                text.Append(stated ? " " : ". Its work is not in this result. ").Append(kept);
                stated = true;
            }
        }
        return text.ToString();
    }

    /// <summary>Shows the block on the agent stream as a line of the lead. A refusal never fails the step; a network error is thrown.</summary>
    async Task SendFailedMembersAsync(PRFactoryWorkItem item, string notice, CancellationToken ct)
    {
        var turns = teams.ManagedMembers(server, item.Id).Where(m => m.Member == "lead").OrderBy(m => m.Turn).ToList();
        var seq = turns.Select(t => teams.StreamPosition(server, item.Id, t.JobId).Seq).DefaultIfEmpty(0).Max();
        var lines = new List<PRFactoryStreamLine>();
        for (var start = 0; start < notice.Length;)
        {
            var length = PartLength(notice, start, 2048);
            lines.Add(new("lead", ++seq, DateTimeOffset.UtcNow, "Record", notice.Substring(start, length), "failed-members"));
            start += length;
        }
        var batch = new PRFactoryStreamBatch(item.LeaseToken, $"failed-members:{item.Id:N}{AcceptanceScope(item.Id)}", [], lines);
        try
        {
            await Guard(item.Id, () => client.UploadStreamAsync(item.Id, batch, ct), ct);
        }
        catch (PRFactoryStreamRejectedException ex)
        {
            log?.Invoke($"PRFactory work item {item.Id:D} failed members line rejected ({(int)ex.StatusCode}); server answered {client.Mask(ex.Refusal)}");
            return;
        }
        if (turns.Count > 0)
        {
            var job = turns[^1].JobId;
            teams.SaveStreamPosition(server, item.Id, job, teams.StreamPosition(server, item.Id, job) with { Seq = seq });
        }
    }
}

/// <summary>Pure text functions for the block about failed members: one Markdown quote and one blank line.</summary>
internal static partial class FailedMembersBlock
{
    public const string Header = "> **Failed team members**";

    /// <summary>Puts the block before the first section and keeps the first and last line; unchanged when there is no such place.</summary>
    public static string Insert(string document, string block)
    {
        var newline = document.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = document.Split('\n');
        var at = Position([.. lines.Select(l => l.TrimEnd('\r'))]);
        if (at <= 0 || at >= lines.Length || lines.Skip(at).All(string.IsNullOrWhiteSpace)) { return document; }
        var offset = lines.Take(at).Sum(l => l.Length + 1);
        return document.Insert(offset, block.ReplaceLineEndings(newline) + newline + newline);
    }

    static int Position(string[] lines)
    {
        var start = 0;
        if (lines[0] == "---")
        {
            var end = Array.IndexOf(lines, "---", 1);
            start = end < 0 ? 0 : end + 1;
        }
        else if (lines[0].StartsWith("<!--", StringComparison.Ordinal))
        {
            while (start < lines.Length && !lines[start].Contains("-->", StringComparison.Ordinal)) { start++; }
            start++;
        }
        int title = -1, section = -1, blank = -1;
        string? fence = null;
        for (var i = start; i < lines.Length && section < 0; i++)
        {
            var line = lines[i].TrimStart();
            if (fence is not null)
            {
                if (line.StartsWith(fence, StringComparison.Ordinal)) { fence = null; }
                continue;
            }
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal)) { fence = line[..3]; }
            else if (lines[i].StartsWith("# ", StringComparison.Ordinal)) { if (title < 0) { title = i; } }
            else if (Section().IsMatch(lines[i])) { section = i; }
            else if (line.Length == 0 && blank < 0 && i > start) { blank = i; }
        }
        if (title >= 0) { return title + 1 < lines.Length && lines[title + 1].Trim().Length == 0 ? title + 2 : title + 1; }
        if (section >= 0) { return section; }
        return blank < 0 ? -1 : blank + 1;
    }

    /// <summary>Takes away exactly the text that <see cref="Insert"/> added.</summary>
    public static string Remove(string document)
    {
        var start = document.StartsWith(Header, StringComparison.Ordinal) ? 0
            : document.IndexOf("\n" + Header, StringComparison.Ordinal) is var found and >= 0 ? found + 1 : -1;
        if (start < 0) { return document; }
        var end = start;
        while (end < document.Length && document[end] == '>') { end = NextLine(document, end); }
        if (end < document.Length && document[end] is '\n' or '\r') { end = NextLine(document, end); }
        return document.Remove(start, end - start);
    }

    static int NextLine(string text, int from) => text.IndexOf('\n', from) is var at and >= 0 ? at + 1 : text.Length;

    /// <summary>After the final message of the lead. A JSON message is read by a program, so it stays as it is.</summary>
    public static string Append(string message, string block)
    {
        if (string.IsNullOrWhiteSpace(message) || message.Contains(Header, StringComparison.Ordinal) || IsJson(message)) { return message; }
        return message + "\n\n" + block;
    }

    static bool IsJson(string message)
    {
        var fences = Fence().Matches(message);
        var text = fences.Count == 1 ? fences[0].Groups[1].Value : message;
        try
        {
            using var document = JsonDocument.Parse(text.Trim());
            return document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch (JsonException) { return false; }
    }

    [GeneratedRegex(@"^##+[ \t]")]
    private static partial Regex Section();

    [GeneratedRegex(@"^```[^\n]*\n(.*?)^```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Fence();
}
