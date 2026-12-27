using System.Text.Json;
using AgentTeamForge.Business.Features.Agents.Terminals;

namespace AgentTeamForge.Tests.Support;

/// <summary>The session log of one native Claude session, at the place where the real reader looks for it.</summary>
internal sealed class ClaudeSessionLog : IDisposable
{
    public const string Session = "claude-native";
    readonly TempStateDir _state = new();

    public ClaudeSessionLog()
    {
        var encoded = new string([.. Environment.CurrentDirectory.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        ConfigRoot = System.IO.Path.Combine(_state.Path, "claude");
        var directory = Directory.CreateDirectory(System.IO.Path.Combine(ConfigRoot, "projects", encoded));
        Path = System.IO.Path.Combine(directory.FullName, Session + ".jsonl");
        Reader = new InteractiveTranscriptReader(name => name switch
        {
            "CLAUDE_CONFIG_DIR" => ConfigRoot,
            "HOME" => _state.Path,
            _ => null,
        });
    }

    public string ConfigRoot { get; }

    public string Path { get; }

    public InteractiveTranscriptReader Reader { get; }

    public static string Text(string value) => "\"" + JsonEncodedText.Encode(value) + "\"";

    public static string User(string text) =>
        $$$"""{"type":"user","isSidechain":false,"sessionId":"claude-native","message":{"role":"user","content":{{{Text(text)}}}}}""";

    public static string Assistant(string text, string stop = "end_turn") =>
        $$$"""{"type":"assistant","isSidechain":false,"sessionId":"claude-native","message":{"role":"assistant","stop_reason":"{{{stop}}}","content":[{"type":"text","text":{{{Text(text)}}}}]}}""";

    public void Append(params string[] lines) => File.AppendAllLines(Path, lines);

    public void Fill(long bytes = LargeTranscript.Large) => LargeTranscript.Append(Path, InteractiveAgentKind.Claude, bytes);

    public void Dispose() => _state.Dispose();
}
