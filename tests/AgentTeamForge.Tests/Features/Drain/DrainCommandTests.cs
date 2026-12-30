using AgentTeamForge.Host.Features.Drain;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Drain;

/// <summary>The logic of <c>atf drain</c>; the daemon, the stop, the inspection and the clock are delegates.</summary>
public sealed class DrainCommandTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static DrainWork Ticket(string id, string? name, string state, string? reason = null, bool holds = true) =>
        new(DrainWork.Ticket, id, name, state, holds, reason);
    static readonly DrainWork Job = new(DrainWork.LocalJob, "job-1", "worker", "is running", true);

    sealed class Fake : IDisposable
    {
        readonly TempStateDir dir = new();
        public ManualTimeProvider Clock { get; } = new();
        public volatile DrainWork[] Work = [];
        public Func<IpcRequest, IpcResponse>? Handover;
        public DrainState? Inventory = new(DrainState.Waiting, null, true, []);
        public string? InventoryError;
        public int StopExit;
        public readonly List<TimeSpan> Stops = [];
        public readonly List<string> Requests = [];
        public int Polls;
        public Func<CancellationToken, Task<DrainInspection>>? Check;
        public TimeSpan StopTakes;
        public readonly List<TimeSpan> CheckTimes = [];
        public readonly List<TimeSpan> Delays = [];
        public readonly StringWriter Out = new();
        public readonly StringWriter Error = new();

        public Task<int> RunAsync(int? seconds = null)
        {
            var options = new Dictionary<string, string> { ["state-dir"] = dir.Path };
            if (seconds is { } limit) { options["timeout-seconds"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture); }
            return DrainCommand.RunAsync(options, (_, _) => new DrainPorts(
                (request, _) =>
                {
                    lock (Requests) { Requests.Add(request.Op); }
                    var response = request.Op == IpcProtocol.DrainStatus && request.DrainRun is null
                        ? new IpcResponse(true) { Drain = new DrainState(DrainState.Waiting, null, true, Work) }
                        : Handover!(request);
                    Interlocked.Increment(ref Polls);
                    return Task.FromResult(response);
                },
                () => true,
                wait => { Stops.Add(wait); Clock.Advance(StopTakes); return StopExit; },
                (time, ct) => { CheckTimes.Add(time); return Check is { } check ? check(ct) : Task.FromResult(Inspection()); },
                (time, ct) => { lock (Delays) { Delays.Add(time); } return Task.Delay(5, ct); }, Clock), Out, Error, Ct);
        }

        public DrainInspection Inspection() =>
            Inventory is { } found ? new DrainInspection(0, found) : new DrainInspection(-1, Error: InventoryError);

        public Task PollsAsync(int more)
        {
            var target = Volatile.Read(ref Polls) + more;
            return Bounded.Until(() => Volatile.Read(ref Polls) >= target, "more status polls");
        }

        public string[] ErrorLines => Error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        public string[] OutLines => Out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        public void Dispose() => dir.Dispose();
    }

    [Fact]
    public async Task Without_a_limit_the_command_waits_for_the_work_and_never_sends_a_handover()
    {
        using var fake = new Fake { Work = [Ticket("a", "PRF-42", "lead is running")] };
        var command = fake.RunAsync();

        await fake.PollsAsync(2);
        fake.Clock.Advance(TimeSpan.FromHours(24));
        await fake.PollsAsync(2);
        Assert.False(command.IsCompleted);
        Assert.Empty(fake.Stops);
        fake.Work = [];

        Assert.Equal(0, await command.WaitAsync(Bounded.ScenarioDeadline, Ct));
        Assert.Single(fake.Stops);
        Assert.DoesNotContain(IpcProtocol.DrainHandover, fake.Requests);
    }

    [Fact]
    public async Task Wait_names_each_ticket_and_local_job_and_its_cause()
    {
        var person = Ticket("b", "PRF-43", "waits for an answer from a person");
        var unnamed = Ticket("c", null, "the step is not complete");
        using var fake = new Fake { Work = [Ticket("a", "PRF-42", "lead is running"), person, unnamed, Job] };
        var command = fake.RunAsync();

        await fake.PollsAsync(3);
        fake.Work = [Ticket("a", "PRF-42", "worker is running"), person, unnamed, Job];
        await fake.PollsAsync(3);
        fake.Work = [];
        await command.WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.Equal(
        [
            "Waiting for ticket PRF-42 (work item a): lead is running",
            "Waiting for ticket PRF-43 (work item b): waits for an answer from a person",
            "Waiting for ticket (work item c): the step is not complete",
            "Waiting for local job job-1 (worker): is running",
            "Waiting for ticket PRF-42 (work item a): worker is running",
        ], fake.OutLines);
    }

    [Fact]
    public async Task Daemon_that_does_not_stop_gives_exit_code_1_and_says_that_it_still_runs()
    {
        using var fake = new Fake { StopExit = 1 };

        Assert.Equal(1, await fake.RunAsync());

        Assert.Contains("error: the daemon still runs", fake.ErrorLines);
        Assert.Equal(TimeSpan.FromSeconds(15), Assert.Single(fake.Stops));
    }

    [Fact]
    public async Task Daemon_that_is_older_than_the_command_is_not_stopped()
    {
        using var fake = new Fake();
        using var dir = new TempStateDir();
        var options = new Dictionary<string, string> { ["state-dir"] = dir.Path };
        var stops = 0;

        var exit = await DrainCommand.RunAsync(options, (_, _) => new DrainPorts(
            (_, _) => Task.FromResult(new IpcResponse(false, IpcProtocol.UnknownOp)), () => true, _ => { stops++; return 0; },
            (_, _) => Task.FromResult(new DrainInspection(0, fake.Inventory)), Task.Delay, fake.Clock), fake.Out, fake.Error, Ct);

        Assert.Equal(1, exit);
        Assert.Equal(0, stops);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retained_failure_gives_exit_code_1_when_the_final_inventory_is_empty(bool reportsDone)
    {
        using var fake = new Fake { Work = [Job] };
        // Second row: a restarted daemon no longer knows the run, so it answers with the waiting view.
        fake.Handover = request => new IpcResponse(true)
        {
            Drain = reportsDone
                ? new DrainState(DrainState.Done, request.DrainRun, true, [Job with { Reason = "not finished at the time limit; ATF stopped it" }])
                : new DrainState(DrainState.Waiting, null, true, [])
        };

        var exit = await fake.RunAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct);

        Assert.Equal(1, exit);
        var line = Assert.Single(fake.ErrorLines);
        Assert.Equal("error: local job job-1 (worker) is not finished: " + (reportsDone
            ? "not finished at the time limit; ATF stopped it" : "the daemon did not report a result"), line);
    }

    [Fact]
    public async Task Inventory_that_cannot_be_read_gives_exit_code_1()
    {
        using var fake = new Fake { Inventory = null, InventoryError = "it did not end in 120 seconds" };

        Assert.Equal(1, await fake.RunAsync());

        Assert.StartsWith("error: ATF could not read the stored work", Assert.Single(fake.ErrorLines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_of_40_seconds_without_work_gives_exit_code_0()
    {
        using var fake = new Fake();
        fake.Check = _ => { fake.Clock.Advance(TimeSpan.FromSeconds(40)); return Task.FromResult(fake.Inspection()); };

        Assert.Equal(0, await fake.RunAsync());

        Assert.Equal(TimeSpan.FromMinutes(2), Assert.Single(fake.CheckTimes));
        Assert.Empty(fake.ErrorLines);
    }

    [Fact]
    public async Task Slow_check_reports_the_unfinished_work_with_exit_code_1()
    {
        using var fake = new Fake { Inventory = new(DrainState.Waiting, null, true, [Job with { Reason = "it waits" }]) };
        fake.Check = async ct => { await Task.Delay(100, ct); return fake.Inspection(); };

        Assert.Equal(1, await fake.RunAsync());

        Assert.Equal("error: local job job-1 (worker) is not finished: it waits", Assert.Single(fake.ErrorLines));
    }

    [Fact]
    public async Task Check_of_more_than_5_seconds_writes_one_line_that_ATF_reads_the_stored_work()
    {
        using var fast = new Fake();
        Assert.Equal(0, await fast.RunAsync());
        Assert.Empty(fast.OutLines);

        using var slow = new Fake();
        var end = new TaskCompletionSource<DrainInspection>();
        slow.Check = _ => end.Task;
        var command = slow.RunAsync();
        await Bounded.Until(() => slow.Out.ToString().Length > 0, "the line about the stored work");
        end.SetResult(slow.Inspection());

        Assert.Equal(0, await command.WaitAsync(Bounded.ScenarioDeadline, Ct));
        Assert.Equal("ATF reads the stored work. This can take up to 120 seconds.", Assert.Single(slow.OutLines));
        Assert.Equal(TimeSpan.FromSeconds(5), Assert.Single(slow.Delays));
    }

    [Fact]
    public async Task Check_gets_only_the_time_up_to_5_minutes_after_the_limit_of_the_user()
    {
        using var fake = new Fake { StopTakes = new TimeSpan(0, 4, 40) };
        Assert.Equal(0, await fake.RunAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct));
        Assert.Equal(TimeSpan.FromSeconds(20), Assert.Single(fake.CheckTimes));

        using var late = new Fake { StopTakes = TimeSpan.FromMinutes(5) };
        Assert.Equal(1, await late.RunAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct));
        Assert.Empty(late.CheckTimes);
        Assert.Equal("error: ATF could not read the stored work: it did not end in 0 seconds", Assert.Single(late.ErrorLines));
    }

    [Theory]
    [InlineData(0, 120)]
    [InlineData(280, 20)]
    public async Task Error_text_names_the_time_that_the_check_had(int stopSeconds, int time)
    {
        using var fake = new Fake { StopTakes = TimeSpan.FromSeconds(stopSeconds) };
        fake.Check = _ => Task.FromResult(new DrainInspection(-1, Error: DrainCommand.DidNotEnd(fake.CheckTimes[0])));

        Assert.Equal(1, await fake.RunAsync(0).WaitAsync(Bounded.ScenarioDeadline, Ct));

        Assert.Equal($"error: ATF could not read the stored work: it did not end in {time} seconds", Assert.Single(fake.ErrorLines));
    }

    // A program that does not end and writes its process id; null on Windows, which has no POSIX shell.
    static string? Sleeper(TempStateDir dir)
    {
        if (OperatingSystem.IsWindows()) { return null; }
        var path = dir.File("sleeper");
        FakeExecutable.Write(path, $"#!/bin/sh\necho $$ > '{dir.File("pid")}'\nexec sleep 60\n");
        return path;
    }

    [Fact]
    public async Task Check_that_does_not_end_is_killed_and_the_error_names_its_time()
    {
        using var dir = new TempStateDir();
        var sleeper = Sleeper(dir);
        if (sleeper is null) { return; }
        var state = StateDirectory.Open(dir.Path);

        var result = await DrainCommand.InspectAsync(state, sleeper, TimeSpan.FromSeconds(1), Ct);

        Assert.Equal("it did not end in 1 seconds", result.Error);
        var id = int.Parse(File.ReadAllText(dir.File("pid")), System.Globalization.CultureInfo.InvariantCulture);
        // A killed process can stay a short time as a zombie until the runtime collects it.
        await Bounded.Until(() => !Directory.Exists($"/proc/{id}") || File.ReadAllText($"/proc/{id}/stat").Contains(") Z ", StringComparison.Ordinal),
            "the end of the check process");
        using var free = DaemonLock.TryAcquire(dir.File("start.lock"));
        Assert.NotNull(free);
    }

    [Fact]
    public void Usage_page_gives_the_limit_of_the_check_and_the_5_minutes()
    {
        var usage = Usage();
        var drain = usage[usage.IndexOf("atf " + CommandLine.UsageOf("drain"), StringComparison.Ordinal)..usage.IndexOf("## Job states", StringComparison.Ordinal)]
            .ReplaceLineEndings(" ");

        var sentences = System.Text.RegularExpressions.Regex.Split(drain, @"(?<=\.)\s+");
        Assert.Equal(["2 minutes", "5 minutes"],
            System.Text.RegularExpressions.Regex.Matches(drain, @"\d+ minutes").Select(m => m.Value).Distinct().Order());
        Assert.All(sentences.Where(s => s.Contains("2 minutes", StringComparison.Ordinal)),
            s => Assert.Contains("check", s, StringComparison.OrdinalIgnoreCase));
        var total = Assert.Single(sentences, s => s.Contains("5 minutes", StringComparison.Ordinal));
        Assert.All<string>(["handover", "daemon stop", "check"],
            part => Assert.Contains(part, total, StringComparison.OrdinalIgnoreCase));
    }

    static string Usage()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AgentTeamForge.slnx"))) { directory = directory.Parent; }

        return File.ReadAllText(Path.Combine(directory!.FullName, "docs", "usage.md"));
    }

    [Fact]
    public async Task Inventory_uses_the_status_of_a_daemon_that_a_client_started()
    {
        using var fake = new Fake();
        using var dir = new TempStateDir();
        var statuses = 0;

        var exit = await DrainCommand.RunAsync(new Dictionary<string, string> { ["state-dir"] = dir.Path }, (_, _) => new DrainPorts(
            (_, _) => Task.FromResult(new IpcResponse(true)
            {
                Drain = new DrainState(DrainState.Waiting, null, true, ++statuses == 1 ? [] : [Job])
            }),
            () => true, _ => 0, (_, _) => Task.FromResult(new DrainInspection(75)), Task.Delay, fake.Clock), fake.Out, fake.Error, Ct);

        // The job was accepted immediately before the stop.
        Assert.Equal(1, exit);
        Assert.Contains("local job job-1", Assert.Single(fake.ErrorLines), StringComparison.Ordinal);
    }

    [Fact]
    public void Usage_page_has_the_command_line_of_the_command_table()
    {
        Assert.Contains("atf " + CommandLine.UsageOf("drain"), Usage(), StringComparison.Ordinal);
    }
}
