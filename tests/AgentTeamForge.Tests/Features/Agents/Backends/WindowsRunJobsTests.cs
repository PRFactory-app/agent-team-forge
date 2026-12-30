using System.Diagnostics;
using System.Runtime.InteropServices;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Backends;

public sealed class WindowsRunJobsTests
{
    static string NewCorrelation() => Guid.NewGuid().ToString("N");
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<string?> Reply(Process agent, string line)
    {
        await agent.StandardInput.WriteLineAsync(line);
        var reply = await agent.StandardOutput.ReadLineAsync(Ct);
        await agent.WaitForExitAsync(Ct);
        return reply;
    }

    [Fact]
    public async Task Agent_starts_when_the_job_object_cannot_be_made()
    {
        using var agents = new WindowsAgents();
        var (proven, without) = (NewCorrelation(), NewCorrelation());

        var (control, _) = agents.Headless(proven);
        Assert.Equal(RunProof.Live, WindowsRunJobs.Check([proven]).Proof);
        var (agent, _) = agents.Headless(without, createJob: () => 0);
        Assert.Equal(RunProof.None, WindowsRunJobs.Check([without]).Proof);

        Assert.Equal("got a", await Reply(control, "a"));
        Assert.Equal("got b", await Reply(agent, "b"));
        Assert.Equal((0, 0), (control.ExitCode, agent.ExitCode));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("pi")]
    [InlineData("antigravity")]
    [InlineData("fake")]
    public async Task Each_headless_backend_starts_its_agent_in_a_job_object(string name)
    {
        using var agents = new WindowsAgents();
        var script = Path.Combine(agents.Dir, "stub.cmd");
        FakeExecutable.Write(script, "@echo off\r\nping -n 60 127.0.0.1 >nul\r\n");
        IJobBackend backend = name switch
        {
            "claude" => new ClaudeCodeBackend(script),
            "codex" => new CodexExecBackend(script),
            "pi" => new PiBackend(script),
            "antigravity" => new AntigravityBackend(script),
            _ => new FakeProcessBackend(script, [], new Dictionary<string, string>(), new AgentTeamForge.Business.SpikeLimits()),
        };
        var correlation = NewCorrelation();
        agents.Track(correlation);

        var run = backend.Start(new BackendRequest("job", correlation, "task", "behavior=complete;hold=0") { WorkingDirectory = agents.Dir });
        var check = WindowsRunJobs.Check([correlation]);
        var pid = run.ProcessId;
        using var process = agents.Own(Process.GetProcessById(pid!.Value));

        Assert.Equal(RunProof.Live, check.Proof);
        Assert.Contains(check.Processes, p => p.EndsWith($"(PID {pid})", StringComparison.Ordinal));
        Assert.Equal(RunProof.Ended, WindowsRunJobs.End([correlation]).Proof);
        await process.WaitForExitAsync(Ct);
        await run.DisposeAsync();
    }

    [Fact]
    public async Task Handle_closes_when_the_last_process_ends_after_the_job()
    {
        using var agents = new WindowsAgents();
        using var f = new JobFixture();
        var name = @"Local\atf-test-" + NewCorrelation();
        WindowsRunJobs.CreateSeam.Value = () => WindowsRunJobs.CreateJobObject(0, name);
        var backend = new WindowsStubBackend(agents);
        var job = f.Submit("normal-end");
        using var dispatcher = new DispatchJob(f.Store, backend, f.Limits, DurabilityCheckpoints.None, f.Admission, _ => { });
        var attempt = dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, Ct);
        await Bounded.Until(() => backend.Programs.Count == 1, "program");
        await backend.Agent!.StandardInput.WriteLineAsync("finish");
        await attempt.WaitAsync(Bounded.ScenarioDeadline, Ct);
        var correlation = f.Store.GetRuns(job.JobId).Single().Correlation;
        Assert.Equal(JobStatus.Completed, f.Store.GetJob(job.JobId)!.Status);

        WindowsRunJobs.CloseEnded();
        Assert.Equal(0, Open(name));
        Assert.False(backend.Programs[0].HasExited);

        backend.Programs[0].Kill();
        await backend.Programs[0].WaitForExitAsync(Ct);
        await Bounded.Until(() =>
        {
            WindowsRunJobs.CloseEnded();
            return Open(name) == 2;
        }, "handle closed");
        Assert.Equal(RunProof.Ended, WindowsRunJobs.Check([correlation]).Proof);
    }

    /// <summary>0 when the name opens (the test handle is closed again), else the error.</summary>
    static int Open(string name)
    {
        var handle = WindowsRunJobs.OpenJobObject(0x1F001F, false, name);
        if (handle == 0) { return Marshal.GetLastPInvokeError(); }
        WindowsRunJobs.CloseHandle(handle);
        return 0;
    }

    [Fact]
    public async Task Marked_program_outside_the_job_object_is_named_and_ended()
    {
        using var agents = new WindowsAgents();
        var correlation = NewCorrelation();
        var (agent, _) = agents.Headless(correlation);
        // As a program that Windows started outside the Job Object: not in it, but with the marker of the run.
        var info = new ProcessStartInfo("ping", ["-n", "120", "127.0.0.1"])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        OrphanedBackendProcess.Mark(info, correlation);
        var escaped = agents.Own(Process.Start(info)!);
        var person = agents.Person();
        Assert.Equal("got done", await Reply(agent, "done"));

        WindowsRunJobs.CloseEnded();
        var check = WindowsRunJobs.Check([correlation]);

        Assert.Equal(RunProof.Live, check.Proof);
        Assert.Contains($"PING (PID {escaped.Id})", check.Processes);
        Assert.DoesNotContain(check.Processes, p => p.EndsWith($"(PID {person.Id})", StringComparison.Ordinal));
        Assert.Equal(RunProof.Ended, WindowsRunJobs.End([correlation]).Proof);
        Assert.True(escaped.HasExited);
        Assert.False(person.HasExited);
    }

    [Fact]
    public async Task Program_of_an_installed_PowerShell_7_is_ended_by_a_stop()
    {
        using var agents = new WindowsAgents();
        var pwsh = Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator)
            .Select(directory => Path.Combine(directory, "pwsh.exe")).FirstOrDefault(File.Exists);
        Assert.SkipUnless(pwsh is not null, "PowerShell 7 is not installed");
        var file = Path.Combine(agents.Dir, "pwsh-child.pid");
        var correlation = NewCorrelation();
        agents.Track(correlation);
        var info = new ProcessStartInfo(pwsh!,
            ["-NoProfile", "-Command", "(Start-Process ping -ArgumentList '-n','120','127.0.0.1' -PassThru -WindowStyle Hidden).Id | "
                + "Set-Content -LiteralPath " + WindowsAgents.Quote(file) + "; Start-Sleep 120"])
        { UseShellExecute = false, CreateNoWindow = true };
        OrphanedBackendProcess.Mark(info, correlation);
        agents.Own(WindowsRunJobs.Start(info, correlation)!);
        await Bounded.Until(() => File.Exists(file) && File.ReadAllText(file).Trim().Length > 0, "program");
        var program = agents.Own(Process.GetProcessById(int.Parse(File.ReadAllText(file).Trim())));
        _ = program.Handle;

        Assert.Contains(WindowsRunJobs.Check([correlation]).Processes, p => p.EndsWith($"(PID {program.Id})", StringComparison.Ordinal));
        Assert.Equal(RunProof.Ended, WindowsRunJobs.End([correlation]).Proof);
        Assert.True(program.HasExited);
    }

    [Fact]
    public async Task Closing_the_handle_does_not_end_the_processes()
    {
        using var agents = new WindowsAgents();
        var correlation = NewCorrelation();
        var (agent, programs) = agents.Headless(correlation, detached: 1);
        Assert.Equal(RunProof.Live, WindowsRunJobs.Check([correlation]).Proof);

        WindowsRunJobs.Forget(correlation);
        await Task.Delay(1000, Ct);

        Assert.False(programs[0].HasExited);
        Assert.Equal("got still", await Reply(agent, "still"));
    }
}
