using System.Text;
using AgentTeamForge.Business.Features.Agents.Terminals;

namespace AgentTeamForge.Tests.Support;

/// <summary>Grows a session log with valid records that carry no conversation content.</summary>
internal static class LargeTranscript
{
    /// <summary>More than the old 32 MiB limit of the transcript reader.</summary>
    public const long Large = 33L * 1024 * 1024;

    public static string Filler(InteractiveAgentKind kind, int chars = 64 * 1024)
    {
        var text = new string('f', chars);
        return kind switch
        {
            InteractiveAgentKind.Claude => $$"""{"type":"system","subtype":"filler","content":"{{text}}"}""",
            InteractiveAgentKind.Codex => $$$"""{"type":"event_msg","payload":{"type":"token_count","info":"{{{text}}}"}}""",
            _ => $$"""{"type":"custom","data":"{{text}}"}""",
        };
    }

    /// <summary>Appends at least this many bytes of filler records.</summary>
    public static void Append(string path, InteractiveAgentKind kind, long bytes = Large)
    {
        var record = Encoding.UTF8.GetBytes(Filler(kind) + "\n");
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        for (var written = 0L; written < bytes; written += record.Length)
        {
            stream.Write(record);
        }
    }
}
