using System.Text;
using AgentTeamForge.DAL.Files;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Hosting;

public sealed class JsonLineCursorTests
{
    [Fact]
    public void Oversized_record_is_skipped_once_with_a_bounded_buffer()
    {
        using var state = new TempStateDir();
        var path = state.File("log.jsonl");
        // The two-byte character starts one byte before the first 64 KiB read ends.
        var first = "{\"a\":\"" + new string('x', 64 * 1024 - 7) + "å\"}";
        var oversized = "{\"big\":\"" + new string('y', JsonLineCursor.MaxRecordBytes + 1024);
        File.WriteAllText(path, first + "\n" + oversized);
        var cursor = new JsonLineCursor();
        List<string> records = [];
        List<long> skipped = [];
        void Read() => cursor.Read(path, line => { records.Add(Encoding.UTF8.GetString(line.Span)); return true; }, skipped.Add);

        Read();
        Assert.Equal([first], records);
        Assert.True(cursor.HasPartialTail);

        File.AppendAllText(path, "\"}\n{\"n\":2}\n");
        Read();
        Assert.Equal([first, "{\"n\":2}"], records);
        Assert.False(cursor.HasPartialTail);
        Read();
        Assert.Equal(2, records.Count);

        var split = Encoding.UTF8.GetBytes("{\"c\":\"ö\"}\n");
        Append(path, split.AsSpan(0, 7));
        Read();
        Assert.Equal(2, records.Count);
        Assert.True(cursor.HasPartialTail);
        Append(path, split.AsSpan(7));
        Read();
        Assert.Equal("{\"c\":\"ö\"}", records[^1]);
        Assert.Equal(3, records.Count);
        Assert.False(cursor.HasPartialTail);
        Assert.Equal([Encoding.UTF8.GetByteCount(first) + 1L], skipped);
        Assert.InRange(cursor.PeakBufferBytes, 1, JsonLineCursor.MaxRecordBytes);
    }

    static void Append(string path, ReadOnlySpan<byte> bytes)
    {
        using var stream = new FileStream(path, FileMode.Append);
        stream.Write(bytes);
    }
}
