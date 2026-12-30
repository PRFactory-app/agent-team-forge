using System.Diagnostics;
using System.Globalization;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Backends;

/// <summary>Needs a cgroup that the test user owns; on Linux without one these tests fail.</summary>
public sealed class LinuxRunGroupTests
{
    [Fact]
    public async Task End_stops_a_reparented_helper_with_a_clean_environment()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "cgroups are Linux only");
        using var state = new TempStateDir();
        var run = Guid.NewGuid().ToString("N");
        var pidFile = state.File("helper.pid");
        var info = new ProcessStartInfo("/bin/sh", ["-c", Helper(pidFile)]);
        OrphanedBackendProcess.Mark(info, run);
        using var parent = OrphanedBackendProcess.Start(info, run)!;
        var pid = 0;
        try
        {
            await parent.WaitForExitAsync(TestContext.Current.CancellationToken);
            pid = await Pid(pidFile);
            var group = Path.GetDirectoryName(LinuxRunGroup.Create(run, Environment.ProcessId).Members)!;

            Assert.True(OrphanedBackendProcess.HasMarkedProcess([run]));
            await Bounded.Until(() => OrphanedBackendProcess.Survivors([run]) is [var only] && only == $"sleep (PID {pid})", "only the helper");
            Assert.True(OrphanedBackendProcess.End([run]));

            Assert.False(IsRunning(pid));
            Assert.False(Directory.Exists(group));
        }
        finally { Kill(pid); }
    }

    [Fact]
    public async Task Process_started_by_the_pane_shell_after_the_agent_survives()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "cgroups are Linux only");
        var run = Guid.NewGuid().ToString("N");
        using var shell = Process.Start(new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        async Task<int> Background()
        {
            await shell.StandardInput.WriteLineAsync("sleep 300 >/dev/null 2>&1 & echo $!");
            await shell.StandardInput.FlushAsync();
            return int.Parse((await shell.StandardOutput.ReadLineAsync())!, CultureInfo.InvariantCulture);
        }
        var agent = 0;
        var later = 0;
        try
        {
            var group = LinuxRunGroup.Create(run, shell.Id);
            group.Join();
            agent = await Background();
            Assert.True(group.HasOtherMember());
            group.Leave();
            later = await Background();

            OrphanedBackendProcess.End([run]);

            Assert.False(IsRunning(agent));
            Assert.True(IsRunning(later));
            Assert.False(shell.HasExited);
        }
        finally
        {
            Kill(agent);
            Kill(later);
            if (!shell.HasExited) { shell.Kill(); }
        }
    }

    [Fact]
    public async Task Headless_launch_without_a_run_group_starts_no_process()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "cgroups are Linux only");
        using var f = new JobFixture();
        using var state = new TempStateDir();
        var file = state.File("started");
        var job = f.Submit("no-group");
        using var dispatcher = new DispatchJob(f.Store, new Program($"echo started > '{file}'; " + Helper(state.File("helper.pid"))), f.Limits,
            DurabilityCheckpoints.None, f.Admission, _ => { });
        LinuxRunGroup.RootOverride.Value = state.Path;
        try
        {
            await dispatcher.RunAttemptAsync(f.Store.BeginNextAttempt()!, CancellationToken.None);
        }
        finally { LinuxRunGroup.RootOverride.Value = null; }

        var record = f.Store.GetJob(job.JobId)!;
        Assert.Equal((JobStatus.Failed, "backend_not_started"), (record.Status, record.ReasonCode));
        Assert.Contains(state.Path, record.ResultText);
        Assert.Contains("atf start", record.ResultText);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Launch_step_that_cannot_join_its_group_never_starts_the_program()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the launch step is a shell step");
        using var state = new TempStateDir();
        var file = state.File("started");
        var info = new ProcessStartInfo("/usr/bin/touch", [file]) { RedirectStandardError = true };
        OrphanedBackendProcess.JoinFirst(info, "/usr/bin/touch", state.File("missing/cgroup.procs"));

        using var process = Process.Start(info)!;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(125, process.ExitCode);
        Assert.False(File.Exists(file));
    }

    /// <summary>Starts a helper with a new session and an empty environment, then loses it as a child.</summary>
    static string Helper(string pidFile) =>
        $"setsid env -i /bin/sh -c 'echo $$ > \"{pidFile}\"; exec sleep 300' >/dev/null 2>&1 &";

    static async Task<int> Pid(string file)
    {
        await Bounded.Until(() => File.Exists(file) && File.ReadAllText(file).EndsWith('\n'), "helper pid");
        return int.Parse(File.ReadAllText(file), CultureInfo.InvariantCulture);
    }

    static bool IsRunning(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[(stat.LastIndexOf(')') + 2)..][0] != 'Z';
        }
        catch (IOException) { return false; }
    }

    static void Kill(int pid)
    {
        if (pid <= 0 || !IsRunning(pid)) { return; }
        try { Process.GetProcessById(pid).Kill(); }
        catch (ArgumentException) { }
    }

    sealed class Program(string script) : IJobBackend
    {
        public IBackendRun Start(BackendRequest request)
        {
            OrphanedBackendProcess.Start(new ProcessStartInfo("/bin/sh", ["-c", script]), request.Correlation);
            throw new InvalidOperationException("the launch was not refused");
        }
    }
}
