using System.Text.Json;

namespace AgentTeamForge.Business.Features.Agents.Terminals;

/// <summary>
/// Parses one log record with a bounded token table. <see cref="JsonDocument"/> keeps 12 bytes for each token, so
/// a record with many tokens first loses the values that the transcript reader never reads.
/// </summary>
internal static class TranscriptJson
{
    const int MaxTokens = 128 * 1024;

    /// <summary>The most that the token tables use: 12 bytes for each token, twice while the table grows.</summary>
    public const int MaxTableBytes = MaxTokens * 12 * 2;

    /// <summary>Every property that the transcript reader reads.</summary>
    static readonly byte[][] Read = Names(
        "agentId", "attachment", "backgroundTaskId", "codex_error_info", "commandMode", "content", "content_item_kinds",
        "error", "id", "input", "internal_chat_message_metadata_passthrough", "interruptedMessageId", "isApiErrorMessage",
        "isCompactSummary", "isMeta", "isSidechain", "last_agent_message", "message", "operation", "parentSession",
        "parentUuid", "payload", "prompt", "rate_limit_info", "reason", "resetsAt", "role", "run_in_background",
        "sessionId", "source", "status", "stop_reason", "subagent", "subtype", "task", "taskId", "task_id", "task_type", "text",
        "timeoutMs", "timestamp", "toolUseResult", "tool_use_id", "turn_id", "type", "uuid");
    static readonly byte[][] ReadOfInput = Names("run_in_background");
    static readonly byte[][] ReadOfToolResult = Names(
        "agentId", "backgroundTaskId", "status", "task", "taskId", "task_id", "task_type", "timeoutMs");

    enum Scope { Record, Input, ToolResult, Everything }

    /// <summary>
    /// Null when the record has too many tokens also without the unread values. <paramref name="copyBytes"/> is the
    /// size of the copy that such a record needs.
    /// </summary>
    public static JsonDocument? Parse(ReadOnlyMemory<byte> line, out int copyBytes)
    {
        copyBytes = 0;
        // Each token takes at least one byte of the record.
        if (line.Length <= MaxTokens || Fits(line.Span)) { return JsonDocument.Parse(line); }
        var copy = new Copy(line.Length);
        var reader = new Utf8JsonReader(line.Span);
        reader.Read();
        if (!copy.Value(ref reader, line.Span, Scope.Record)) { return null; }
        if (reader.Read()) { return null; }
        copyBytes = line.Length;
        return JsonDocument.Parse(copy.Written);
    }

    static bool Fits(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);
        var tokens = 0;
        while (reader.Read())
        {
            if (++tokens > MaxTokens) { return false; }
        }
        return true;
    }

    static byte[][] Names(params string[] names) => [.. names.Select(System.Text.Encoding.UTF8.GetBytes)];

    static bool Contains(byte[][] names, ref Utf8JsonReader reader)
    {
        foreach (var name in names)
        {
            if (reader.ValueTextEquals(name)) { return true; }
        }
        return false;
    }

    /// <summary>The pruned record. It is never longer than the record, because it only removes parts.</summary>
    struct Copy(int capacity)
    {
        readonly byte[] _bytes = new byte[capacity];
        int _length;
        int _tokens;

        public readonly ReadOnlyMemory<byte> Written => _bytes.AsMemory(0, _length);

        /// <summary>Copies the value at the reader. False when the copy has too many tokens.</summary>
        public bool Value(ref Utf8JsonReader reader, ReadOnlySpan<byte> line, Scope scope)
        {
            if (++_tokens > MaxTokens) { return false; }
            return reader.TokenType switch
            {
                JsonTokenType.StartObject => Object(ref reader, line, scope),
                JsonTokenType.StartArray => Array(ref reader, line, scope),
                _ => Raw(line[(int)reader.TokenStartIndex..(int)reader.BytesConsumed]),
            };
        }

        bool Object(ref Utf8JsonReader reader, ReadOnlySpan<byte> line, Scope scope)
        {
            Add((byte)'{');
            var first = true;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var names = scope switch { Scope.Input => ReadOfInput, Scope.ToolResult => ReadOfToolResult, _ => Read };
                if (scope != Scope.Everything && !Contains(names, ref reader))
                {
                    reader.Skip();
                    continue;
                }
                // The variants of codex_error_info have names of their own, so all of it stays.
                var child = scope == Scope.Everything || reader.ValueTextEquals("codex_error_info"u8) ? Scope.Everything
                    : reader.ValueTextEquals("input"u8) ? Scope.Input
                    : reader.ValueTextEquals("toolUseResult"u8) ? Scope.ToolResult
                    : scope;
                if (++_tokens > MaxTokens) { return false; }
                if (!first) { Add((byte)','); }
                first = false;
                // The name with its quotes, as it stands in the record.
                Raw(line.Slice((int)reader.TokenStartIndex, reader.ValueSpan.Length + 2));
                Add((byte)':');
                reader.Read();
                if (!Value(ref reader, line, child)) { return false; }
            }
            Add((byte)'}');
            return true;
        }

        bool Array(ref Utf8JsonReader reader, ReadOnlySpan<byte> line, Scope scope)
        {
            Add((byte)'[');
            var written = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                // Only objects and strings are read from a list; two other items keep "empty", "one" and "more".
                var read = scope == Scope.Everything || reader.TokenType is JsonTokenType.StartObject or JsonTokenType.String;
                if (!read && written >= 2)
                {
                    reader.Skip();
                    continue;
                }
                if (written++ > 0) { Add((byte)','); }
                if (!read && reader.TokenType == JsonTokenType.StartArray)
                {
                    reader.Skip();
                    if (++_tokens > MaxTokens) { return false; }
                    Raw("null"u8);
                    continue;
                }
                if (!Value(ref reader, line, scope)) { return false; }
            }
            Add((byte)']');
            return true;
        }

        void Add(byte value) => _bytes[_length++] = value;

        bool Raw(ReadOnlySpan<byte> value)
        {
            value.CopyTo(_bytes.AsSpan(_length));
            _length += value.Length;
            return true;
        }
    }
}
