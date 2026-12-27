using System.Collections.Concurrent;
using AgentTeamForge.DAL.Files;

namespace AgentTeamForge.Business.Features.Agents.Terminals;

/// <summary>
/// The cached read state of one session log, shared by all jobs that read it. Its lock lets only one record of the
/// log be decoded at a time, and the kept text of all turns together has one limit.
/// </summary>
internal sealed class TranscriptLog
{
    const int MaxKeptChars = 3 * 1024 * 1024;
    static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(5);
    static readonly ConcurrentDictionary<string, TranscriptLog> Logs = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<(string Path, long Offset), bool> Oversized = new();
    static long _sweptAt = Environment.TickCount64;

    readonly Dictionary<string, InteractiveTranscriptReader.TurnState> _turns = new(StringComparer.Ordinal);
    readonly Dictionary<string, QueueState> _queues = new(StringComparer.Ordinal);
    long _uses;
    long _readAt = Environment.TickCount64;

    public Lock Gate { get; } = new();

    public int KeptChars
    {
        get { lock (Gate) { return _turns.Values.Sum(turn => turn.KeptChars); } }
    }

    /// <summary>
    /// The largest sum of the read buffer, the parsed copy, the token tables, the decoded record and the kept text,
    /// for the memory test.
    /// </summary>
    public int HighWaterBytes { get; private set; }

    public IEnumerable<string> KeptStrings()
    {
        lock (Gate) { return _turns.Values.SelectMany(turn => turn.KeptStrings().Distinct(ReferenceEqualityComparer.Instance).Cast<string>()).ToList(); }
    }

    public static TranscriptLog For(string path)
    {
        var now = Environment.TickCount64;
        var swept = Interlocked.Read(ref _sweptAt);
        if (now - swept >= 60_000 && Interlocked.CompareExchange(ref _sweptAt, now, swept) == swept)
        {
            foreach (var (other, idle) in Logs)
            {
                if (now - Interlocked.Read(ref idle._readAt) >= IdleLimit.TotalMilliseconds) { Logs.TryRemove(other, out _); }
            }
        }
        var log = Logs.GetOrAdd(path, static _ => new());
        Interlocked.Exchange(ref log._readAt, now);
        return log;
    }

    public InteractiveTranscript? Read(string path, string sessionId, InteractiveAgentKind kind, string marker)
    {
        lock (Gate)
        {
            if (!_turns.TryGetValue(marker, out var turn) || turn.SessionId != sessionId || turn.Kind != kind || !turn.Cursor.Matches(path))
            {
                _turns[marker] = turn = new(sessionId, kind, marker);
            }
            turn.LastUsed = ++_uses;
            return turn.Read(path, (record, copy, buffer) => Measured(turn, record, copy, buffer), at => WarnOversized(path, at));
        }
    }

    /// <summary>The queue records seen so far for one correlation. Call under <see cref="Gate"/>.</summary>
    public QueueState Queue(string path, string correlation)
    {
        if (!_queues.TryGetValue(correlation, out var queue) || !queue.Cursor.Matches(path))
        {
            _queues[correlation] = queue = new();
        }
        return queue;
    }

    void Measured(InteractiveTranscriptReader.TurnState current, int recordBytes, int copyBytes, int bufferBytes)
    {
        var kept = _turns.Values.Sum(turn => turn.KeptChars);
        // A removed state is only a lost cache: its next read starts at the start of the file.
        while (kept > MaxKeptChars && _turns.Count > 1)
        {
            var (marker, oldest) = _turns.Where(turn => turn.Value != current).MinBy(turn => turn.Value.LastUsed);
            _turns.Remove(marker);
            kept -= oldest.KeptChars;
        }
        // Two bytes for each character; a record decodes to at most one character for each of its bytes.
        HighWaterBytes = Math.Max(HighWaterBytes, bufferBytes + copyBytes + TranscriptJson.MaxTableBytes + 2 * recordBytes + 2 * kept);
    }

    static void WarnOversized(string path, long offset)
    {
        if (Oversized.TryAdd((path, offset), true))
        {
            Console.Error.WriteLine($"[atf-daemon] transcript record skipped: {path}: offset {offset}: too large to read in bounded memory");
        }
    }

    internal sealed class QueueState
    {
        public JsonLineCursor Cursor { get; } = new();
        public bool Enqueued { get; set; }
        public bool Dequeued { get; set; }
    }
}
