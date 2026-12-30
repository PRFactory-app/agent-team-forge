using System.Net;
using System.Text;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>The time between two heartbeats of the real loop, with a clock that only the fake waits and ticks move.</summary>
public sealed class HeartbeatTimingTests
{
    [Fact]
    public async Task Slow_ticks_delay_the_heartbeat_by_at_most_the_running_tick()
    {
        var events = await RunAsync(3, _ => 8);

        Assert.Equal([18, 18], Gaps(events));
        Assert.All(Passes(events), pass => Assert.Equal(2, pass.Count(e => e.Kind == "tick")));
    }

    [Fact]
    public async Task Fast_ticks_keep_the_heartbeat_interval()
    {
        var events = await RunAsync(3, _ => 0);

        Assert.Equal([15, 15], Gaps(events));
        Assert.All(Passes(events), pass => Assert.Equal([2, 2, 2, 2, 2, 2, 2, 1], pass.Where(e => e.Kind == "wait").Select(e => e.Seconds)));
    }

    [Fact]
    public async Task Idle_machine_keeps_the_heartbeat_interval()
    {
        var events = await RunAsync(3, _ => 0, active: false);

        Assert.Equal([15, 15], Gaps(events));
        Assert.All(Passes(events), pass => Assert.Equal([("tick", 0), ("wait", 15)], pass.Select(e => (e.Kind, e.Seconds))));
    }

    [Fact]
    public async Task Five_minutes_of_slow_ticks_keep_heartbeats_under_45_seconds()
    {
        var events = await RunAsync(20, tick => 7 + tick % 4);

        var gaps = Gaps(events);
        Assert.True(gaps.Sum() >= 300);
        Assert.All(gaps, gap => Assert.InRange(gap, 15, 44));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_tick_counts_in_the_interval(bool active)
    {
        var events = await RunAsync(2, tick => tick == 0 ? 8 : 0, active);

        Assert.Equal([15], Gaps(events));
    }

    [Theory]
    [InlineData(16, 2)]
    [InlineData(0, 20)]
    public async Task Due_heartbeat_goes_out_before_any_other_tick_or_wait(int fastTickSeconds, int firstWaitSeconds)
    {
        var events = await RunAsync(2, tick => tick == 1 ? fastTickSeconds : 0, firstWaitSeconds: firstWaitSeconds);

        var expected = fastTickSeconds > 0 ? new[] { "tick", "wait", "tick" } : ["tick", "wait"];
        Assert.Equal(expected, Passes(events)[0].Select(e => e.Kind));
        Assert.Equal([firstWaitSeconds + fastTickSeconds], Gaps(events));
    }

    [Theory]
    [InlineData(14, 15)]
    [InlineData(20, 20)]
    public async Task Single_tick_between_heartbeats_still_polls_for_new_work(int tickSeconds, int gap)
    {
        var events = await RunAsync(3, _ => tickSeconds);

        Assert.Equal([gap, gap], Gaps(events));
        Assert.All(Passes(events), pass => Assert.True(Assert.Single(pass, e => e.Kind == "tick").Intake));
    }

    /// <summary>An accepted registration or heartbeat ("beat"), a tick or a wait, at its start time.</summary>
    sealed record Event(string Kind, int At, int Seconds = 0, bool Intake = false);

    static int[] Gaps(List<Event> events)
    {
        var beats = events.Where(e => e.Kind == "beat").Select(e => e.At).ToArray();
        return [.. beats.Zip(beats.Skip(1), (first, next) => next - first)];
    }

    /// <summary>The ticks and waits between each pair of heartbeats.</summary>
    static List<List<Event>> Passes(List<Event> events)
    {
        List<List<Event>> passes = [];
        foreach (var e in events)
        {
            if (e.Kind == "beat") { passes.Add([]); }
            else { passes[^1].Add(e); }
        }
        return passes[..^1];
    }

    /// <summary>Runs the loop with an interval of 15 s until the given number of heartbeats; callbacks only record.</summary>
    static async Task<List<Event>> RunAsync(int beats, Func<int, int> tickSeconds, bool active = true, int? firstWaitSeconds = null)
    {
        using var dir = new TempStateDir();
        var state = StateDirectory.Open(dir.Path);
        Assert.Equal(0, PRFactoryConnection.Run(state, "connect",
            new Dictionary<string, string> { ["url"] = "https://example.test", ["token-scope"] = "tenant-wide" }, [], new StringReader("token")));
        var clock = new ManualTimeProvider();
        using var stop = new CancellationTokenSource();
        List<Event> events = [];
        var beaten = 0;
        var ticks = 0;
        var waits = 0;
        int Now() => (int)clock.GetElapsedTime(0).TotalSeconds;
        await PRFactoryHeartbeat.RunAsync(state, stop.Token,
            () => new MachineIdentityTests.Fake(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/capabilities", StringComparison.Ordinal))
                {
                    return new(HttpStatusCode.NotFound);
                }
                events.Add(new("beat", Now()));
                // A tick longer than the interval leaves no wait, so the last heartbeat must stop the loop itself.
                if (++beaten >= beats) { stop.Cancel(); }
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"machineId\":\"8ad6f5c0-a4f0-42dc-8c29-59677ea37949\",\"heartbeatIntervalSeconds\":15}",
                        Encoding.UTF8, "application/json"),
                };
            }),
            (span, _) =>
            {
                var seconds = waits++ == 0 && firstWaitSeconds is { } slow ? slow : (int)span.TotalSeconds;
                events.Add(new("wait", Now(), seconds));
                if (events.Count > 1000) { stop.Cancel(); }
                clock.Advance(TimeSpan.FromSeconds(seconds));
                return Task.CompletedTask;
            },
            onConnected: (_, _, _, intake, _) =>
            {
                // Ends a loop that no longer reaches the wanted heartbeats, instead of filling the memory.
                if (events.Count > 1000) { stop.Cancel(); }
                var seconds = tickSeconds(ticks++);
                events.Add(new("tick", Now(), seconds, intake));
                clock.Advance(TimeSpan.FromSeconds(seconds));
                return Task.CompletedTask;
            },
            activeWork: () => active, clock: clock);
        // Events after the last wanted heartbeat are cut.
        var last = events.Select((e, i) => (e, i)).Where(x => x.e.Kind == "beat").ElementAt(beats - 1).i;
        return events[..(last + 1)];
    }
}
