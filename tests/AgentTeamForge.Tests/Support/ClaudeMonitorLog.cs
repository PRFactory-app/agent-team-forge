namespace AgentTeamForge.Tests.Support;

/// <summary>The records that the Monitor tool of Claude Code writes to a session log.</summary>
internal static class ClaudeMonitorLog
{
    public const string Id = "bmonitor1";

    public static string Start(bool persistent = false, int padding = 0)
    {
        var unread = padding == 0 ? "" : ",\"unread\":[" + string.Join(',', Enumerable.Repeat('0', padding)) + "]";
        return $$$"""{"type":"user","isSidechain":false,"sessionId":"claude-native","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tool-1","content":"Monitor started"}]},"toolUseResult":{"taskId":"{{{Id}}}","timeoutMs":{{{(persistent ? 0 : 1800000)}}},"persistent":{{{(persistent ? "true" : "false")}}}{{{unread}}}}}""";
    }

    public static string Event(string text = "line 1", string id = Id) =>
        $"<task-notification>\n<task-id>{id}</task-id>\n<summary>Monitor event: \"tests\"</summary>\n<event>{text}</event>\n</task-notification>";

    public static string Notification(string text) => ClaudeSessionLog.User(text);

    public static string Queued(string text) =>
        $$$"""{"type":"attachment","isSidechain":false,"sessionId":"claude-native","attachment":{"type":"queued_command","commandMode":"task-notification","prompt":{{{ClaudeSessionLog.Text(text)}}}}}""";

    /// <summary>"completed", "failed", "old timeout", "new timeout" or "stopped".</summary>
    public static string Ending(string ending) => ending switch
    {
        "completed" => Final("completed", "stream ended"),
        "failed" => Final("failed", "script failed (exit 1)"),
        "old timeout" => Notification(Event("[Monitor timed out — re-arm if needed.]")),
        "new timeout" => Notification(Event("[Monitor expired after 30m with 29 events delivered. Re-arm it if you still need the watch.]")),
        "stopped" => $$$"""{"type":"user","isSidechain":false,"sessionId":"claude-native","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tool-3","content":"Stopped"}]},"toolUseResult":{"message":"Successfully stopped task","task_id":"{{{Id}}}","task_type":"local_bash","command":"run-tests"}}""",
        _ => throw new ArgumentOutOfRangeException(nameof(ending)),
    };

    static string Final(string status, string summary) => Notification(
        $"<task-notification>\n<task-id>{Id}</task-id>\n<tool-use-id>tool-1</tool-use-id>\n<output-file>tasks/{Id}.output</output-file>\n<status>{status}</status>\n<summary>Monitor \"tests\" {summary}</summary>\n</task-notification>");
}
