namespace AgentTeamForge.Tests.Load;

public sealed class MeasurementWindowTests
{
    const string Polled = "SELECT polled", Insert = "INSERT INTO jobs";

    static LoadSnapshot Snapshot(double at, long calls, long misses, long bytes, long readCalls, long ticks, long inserts) =>
        new(at, bytes, readCalls, ticks, new Dictionary<string, (long, long)> { [Polled] = (calls, misses), [Insert] = (inserts, 0) });

    [Fact]
    public void Window_values_exclude_setup_warm_up_and_later_work()
    {
        var window = MeasurementWindow.From(
        [
            Snapshot(9.5, 40, 400, 3_000_000, 900, 150, 8),
            Snapshot(10.4, 100, 1_000, 5_000_000, 2_000, 200, 8),
            Snapshot(69.9, 695, 10_900, 46_600_000, 12_380, 795, 8),
            Snapshot(70.6, 702, 11_000, 47_000_000, 12_500, 802, 8),
            Snapshot(71.6, 900, 15_000, 70_000_000, 20_000, 950, 9),
        ]);

        Assert.Equal(10.4, window.Start);
        Assert.Equal(70.6, window.End);
        Assert.Equal(602, window.Queries[Polled].Calls);
        Assert.Equal(10.0, window.Queries[Polled].CallsPerSecond, 3);
        Assert.Equal(10_000, window.Queries[Polled].PageMisses);
        Assert.Equal(1_040_000, window.ByteResidual);
        Assert.Equal(500, window.CallResidual);
        Assert.Equal(10.0, window.CpuPercent, 3);
        Assert.Equal(0, window.Queries[Insert].Calls);
    }
}
