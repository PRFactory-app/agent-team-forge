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
                wait => { Stops.Add(wait); return StopExit; },
                _ => Task.FromResult(Inventory is { } found ? new DrainInspection(0, found) : new DrainInspection(-1, Error: InventoryError)),
                (_, ct) => Task.Delay(5, ct), Clock), Out, Error, Ct);
        }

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
            _ => Task.FromResult(new DrainInspection(0, fake.Inventory)), Task.Delay, fake.Clock), fake.Out, fake.Error, Ct);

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
        using var fake = new Fake { Inventory = null, InventoryError = "it did not end in 15 seconds" };

        Assert.Equal(1, await fake.RunAsync());

        Assert.StartsWith("error: ATF could not read the stored work", Assert.Single(fake.ErrorLines), StringComparison.Ordinal);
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
            () => true, _ => 0, _ => Task.FromResult(new DrainInspection(75)), Task.Delay, fake.Clock), fake.Out, fake.Error, Ct);

        // The job was accepted immediately before the stop.
        Assert.Equal(1, exit);
        Assert.Contains("local job job-1", Assert.Single(fake.ErrorLines), StringComparison.Ordinal);
    }

    [Fact]
    public void Usage_page_has_the_command_line_of_the_command_table()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AgentTeamForge.slnx"))) { directory = directory.Parent; }

        var usage = File.ReadAllText(Path.Combine(directory!.FullName, "docs", "usage.md"));

        Assert.Contains("atf " + CommandLine.UsageOf("drain"), usage, StringComparison.Ordinal);
    }
}
