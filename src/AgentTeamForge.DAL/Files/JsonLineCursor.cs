using System.Text.Json;

namespace AgentTeamForge.DAL.Files;

/// <summary>
/// Reads the new complete lines of a live JSONL file, from the byte offset where the last read ended.
/// The buffer exists only during <see cref="Read"/>, and no line above <see cref="MaxRecordBytes"/> is loaded.
/// </summary>
public sealed class JsonLineCursor
{
    public const int MaxRecordBytes = 4 * 1024 * 1024;
    const int BlockBytes = 64 * 1024;
    const int AnchorBytes = 64;

    long _offset;
    bool _skipping; // Inside an oversized line whose end has not arrived yet.
    byte[] _anchor = []; // The bytes just before the offset; a different file rarely has the same.

    /// <summary>The file ends in a line that is not complete.</summary>
    public bool HasPartialTail { get; private set; }

    /// <summary>The position after the last consumed byte.</summary>
    public long Offset => _offset;

    /// <summary>The size of the buffer of the running read; zero between reads.</summary>
    public int BufferBytes { get; private set; }

    internal int PeakBufferBytes { get; private set; }

    /// <summary>False if the file became shorter or changed before the offset: start again with a new cursor.</summary>
    public bool Matches(string path)
    {
        using var stream = Open(path);
        if (stream.Length < _offset) { return false; }
        var current = new byte[_anchor.Length];
        stream.Position = _offset - current.Length;
        stream.ReadExactly(current);
        return current.AsSpan().SequenceEqual(_anchor);
    }

    /// <summary>
    /// Gives each new non-blank line to <paramref name="record"/>, which returns false to stop. An unterminated
    /// last line counts when it is valid JSON. <paramref name="skipped"/> gets the offset of an oversized line, once.
    /// </summary>
    public void Read(string path, Func<ReadOnlyMemory<byte>, bool> record, Action<long>? skipped = null)
    {
        using var stream = Open(path);
        stream.Position = _offset;
        var buffer = Buffer(new byte[BlockBytes]);
        var count = 0;
        HasPartialTail = false;
        try
        {
            while (true)
            {
                if (count == buffer.Length)
                {
                    if (buffer.Length < MaxRecordBytes)
                    {
                        var larger = new byte[Math.Min(buffer.Length * 2, MaxRecordBytes)];
                        buffer.AsSpan(0, count).CopyTo(larger);
                        buffer = Buffer(larger);
                    }
                    else
                    {
                        _skipping = true;
                        skipped?.Invoke(_offset);
                        Advance(buffer.AsSpan(0, count));
                        count = 0;
                    }
                }
                var read = stream.Read(buffer, count, buffer.Length - count);
                if (read == 0) { break; }
                count += read;
                var start = 0;
                while (buffer.AsSpan(start, count - start).IndexOf((byte)'\n') is var length && length >= 0)
                {
                    var line = new ReadOnlyMemory<byte>(buffer, start, length);
                    Advance(buffer.AsSpan(start, length + 1));
                    start += length + 1;
                    if (_skipping) { _skipping = false; continue; }
                    if (!Emit(line, record)) { return; }
                }
                buffer.AsSpan(start, count - start).CopyTo(buffer);
                count -= start;
                if (_skipping)
                {
                    Advance(buffer.AsSpan(0, count));
                    count = 0;
                }
            }
            if (_skipping) { HasPartialTail = true; return; }
            if (count == 0) { return; }
            var tail = new ReadOnlyMemory<byte>(buffer, 0, count);
            // A part of a JSON object is never valid JSON, so a valid tail is a whole record without its line end.
            if (!IsJson(tail.Span)) { HasPartialTail = true; return; }
            Advance(tail.Span);
            Emit(tail, record);
        }
        finally { BufferBytes = 0; }
    }

    byte[] Buffer(byte[] buffer)
    {
        BufferBytes = buffer.Length;
        PeakBufferBytes = Math.Max(PeakBufferBytes, buffer.Length);
        return buffer;
    }

    static bool Emit(ReadOnlyMemory<byte> line, Func<ReadOnlyMemory<byte>, bool> record)
    {
        // Only the first line can start with a byte order mark.
        if (line.Span.StartsWith("\uFEFF"u8)) { line = line[3..]; }
        return line.Span.IndexOfAnyExcept(" \t\r"u8) < 0 || record(line);
    }

    void Advance(ReadOnlySpan<byte> consumed)
    {
        _offset += consumed.Length;
        if (consumed.Length >= AnchorBytes)
        {
            _anchor = consumed[^AnchorBytes..].ToArray();
            return;
        }
        var keep = Math.Min(_anchor.Length, AnchorBytes - consumed.Length);
        _anchor = [.. _anchor.AsSpan(_anchor.Length - keep), .. consumed];
    }

    // A scan, not a JsonDocument: that would keep 12 bytes for each token of the line.
    static bool IsJson(ReadOnlySpan<byte> line)
    {
        try
        {
            var reader = new Utf8JsonReader(line);
            if (!reader.Read()) { return false; }
            reader.Skip();
            return !reader.Read(); // Throws when more text follows the value.
        }
        catch (JsonException) { return false; }
    }

    static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
}
