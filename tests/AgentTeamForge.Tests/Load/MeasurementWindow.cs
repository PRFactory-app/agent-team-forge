namespace AgentTeamForge.Tests.Load;

/// <summary>Running totals of one daemon process at <see cref="Seconds"/> after its ready line.</summary>
public sealed record LoadSnapshot(double Seconds, long ReadBytes, long ReadCalls, long CpuTicks,
    IReadOnlyDictionary<string, (long Calls, long PageMisses)> Queries);

public sealed record QueryLoad(long Calls, long PageMisses, double CallsPerSecond);

/// <summary>Only the work between the window limits. SQLite reads one 4 KB page per cache miss; the rest is the residual.</summary>
public sealed record MeasurementWindow(double Start, double End, long ReadBytes, long ReadCalls, double CpuPercent,
    IReadOnlyDictionary<string, QueryLoad> Queries, long ByteResidual, long CallResidual)
{
    public const double WarmUpSeconds = 10, WindowSeconds = 60, PageBytes = 4096, TicksPerSecond = 100;

    public double Seconds => End - Start;
    public double ReadBytesPerSecond => ReadBytes / Seconds;

    public static MeasurementWindow From(IReadOnlyList<LoadSnapshot> snapshots)
    {
        var first = snapshots.First(s => s.Seconds >= WarmUpSeconds);
        var last = snapshots.First(s => s.Seconds >= first.Seconds + WindowSeconds);
        var seconds = last.Seconds - first.Seconds;
        var queries = last.Queries.ToDictionary(q => q.Key, q =>
        {
            var before = first.Queries.GetValueOrDefault(q.Key);
            var calls = q.Value.Calls - before.Calls;
            return new QueryLoad(calls, q.Value.PageMisses - before.PageMisses, calls / seconds);
        });
        var bytes = last.ReadBytes - first.ReadBytes;
        var readCalls = last.ReadCalls - first.ReadCalls;
        var misses = queries.Values.Sum(q => q.PageMisses);
        return new(first.Seconds, last.Seconds, bytes, readCalls,
            (last.CpuTicks - first.CpuTicks) / TicksPerSecond / seconds * 100,
            queries, bytes - misses * (long)PageBytes, readCalls - misses);
    }
}
