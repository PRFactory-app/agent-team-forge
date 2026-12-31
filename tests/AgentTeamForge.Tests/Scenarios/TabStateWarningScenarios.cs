using System.Net;
using System.Net.Sockets;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Host.Features.Setup;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Scenarios;

public sealed class TabStateWarningScenarios
{
    static string Profile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string Below => Path.Combine(LocalAppData, "Temp");

    [Fact]
    public async Task Start_warns_when_tabs_cannot_read_the_state_directory()
    {
        SkipUnlessWindows();
        using var tools = new TempStateDir(Below);
        using var rig = await Init(Below, "wt", tools);

        var (exit, _, stderr) = await Run(rig, tools, "start");

        Assert.Equal(0, exit);
        Assert.Single(Warnings(rig, stderr));
        Assert.True((await rig.ClientAsync("list")).Ok);
    }

    [Fact]
    public async Task Doctor_shows_the_same_warning_as_start()
    {
        SkipUnlessWindows();
        using var tools = new TempStateDir(Below);
        using var rig = await Init(Below, "wt", tools);

        var doctor = await Run(rig, tools, "doctor");
        var start = await Run(rig, tools, "start");

        Assert.Equal(Assert.Single(Warnings(rig, start.Stderr)), Assert.Single(Warnings(rig, doctor.Stderr)));
    }

    [Theory]
    [InlineData(false, "wt")]
    [InlineData(true, "headless")]
    public async Task No_warning_outside_local_app_data_or_in_headless_mode(bool below, string mode)
    {
        SkipUnlessWindows();
        using var tools = new TempStateDir(Below);
        using var rig = await Init(below ? Below : Profile, mode, tools);

        var start = await Run(rig, tools, "start");
        var doctor = await Run(rig, tools, "doctor");

        Assert.Equal(0, start.Exit);
        Assert.Empty(Warnings(rig, start.Stderr));
        Assert.Empty(Warnings(rig, doctor.Stderr));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("doctor")]
    public async Task Warning_shows_once_on_stderr_and_keeps_the_exit_code(string command)
    {
        SkipUnlessWindows();
        using var tools = new TempStateDir(Below);
        using var rig = await Init(Below, "wt", tools);

        var warned = await Run(rig, tools, command);
        if (command == "start")
        {
            // Stop needs PowerShell, so it keeps the normal PATH.
            var stop = await rig.RunToExitAsync(["stop", "--state-dir", rig.StateDir]);
            Assert.True(stop.Exit == 0, stop.Stdout + stop.Stderr);
        }
        SetupCommand.WriteMode(StateDirectory.Open(rig.StateDir), new LaunchModeSettings("headless") { WebPort = FreePort() });
        var plain = await Run(rig, tools, command);

        Assert.Single(Warnings(rig, warned.Stderr));
        Assert.Empty(Warnings(rig, warned.Stdout));
        Assert.Empty(Warnings(rig, plain.Stderr));
        Assert.Equal(plain.Exit, warned.Exit);
    }

    [Fact]
    public async Task Start_warns_again_and_keeps_the_running_daemon()
    {
        SkipUnlessWindows();
        using var tools = new TempStateDir(Below);
        using var rig = await Init(Below, "wt", tools);

        var first = await Run(rig, tools, "start");
        var second = await Run(rig, tools, "start");

        Assert.Equal(0, second.Exit);
        Assert.Single(Warnings(rig, second.Stderr));
        Assert.Equal(first.Stdout.Trim(), second.Stdout.Trim());
    }

    [Fact]
    public async Task Client_start_of_the_daemon_shows_no_warning()
    {
        SkipUnlessWindows();
        using var tools = new TempStateDir(Below);
        using var rig = await Init(Below, "wt", tools);

        var (exit, stdout, stderr) = await Run(rig, tools, "client", "list");

        Assert.Equal(0, exit);
        Assert.Empty(Warnings(rig, stderr));
        Assert.Empty(Warnings(rig, stdout));
    }

    [Fact]
    public void Paths_below_local_app_data_cannot_be_read()
    {
        SkipUnlessWindows();

        Assert.True(WindowsTerminalPaths.CannotRead(LocalAppData));
        Assert.True(WindowsTerminalPaths.CannotRead(Path.Combine(LocalAppData, "atf")));
        Assert.True(WindowsTerminalPaths.CannotRead(LocalAppData.ToUpperInvariant() + Path.DirectorySeparatorChar));
        Assert.False(WindowsTerminalPaths.CannotRead(LocalAppData + "2"));
        Assert.False(WindowsTerminalPaths.CannotRead(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)));
    }

    static void SkipUnlessWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows Terminal limit");

    // No test profile: a daemon in mode wt refuses one.
    static async Task<SpikeRig> Init(string root, string mode, TempStateDir tools)
    {
        var rig = new SpikeRig(root);
        Assert.Equal(0, (await rig.RunToExitAsync(["init", "--state-dir", rig.StateDir], Isolated(tools))).Exit);
        SetupCommand.WriteMode(StateDirectory.Open(rig.StateDir), new LaunchModeSettings(mode) { WebPort = FreePort() });
        return rig;
    }

    static Task<(int Exit, string Stdout, string Stderr)> Run(SpikeRig rig, TempStateDir tools, params string[] command)
    {
        string[] args = command is ["client", var verb]
            ? ["client", verb, "--state-dir", rig.StateDir]
            : [.. command, "--state-dir", rig.StateDir];
        return rig.RunToExitAsync(args, Isolated(tools));
    }

    // The daemon inherits this PATH, so it finds no real agent program.
    static Dictionary<string, string> Isolated(TempStateDir tools) =>
        new() { ["PATH"] = tools.Path + Path.PathSeparator + Environment.SystemDirectory };

    static string[] Warnings(SpikeRig rig, string output) => [.. output.Split('\n', StringSplitOptions.TrimEntries)
        .Where(line => line.Contains(rig.StateDir, StringComparison.Ordinal) && line.Contains("--state-dir", StringComparison.Ordinal))];

    static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
