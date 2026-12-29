using AgentTeamForge.Host.Features.Setup;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Scenarios;

/// <summary>`atf doctor` run as a real process with a PATH that holds only the test's own tools.</summary>
[Trait("Category", "Scenario")]
public sealed class DoctorScenarios : IDisposable
{
    const string Installed = "Backend antigravity: installed, available, sign-in not_checked";
    const string Missing = "Backend antigravity: not installed, unavailable, sign-in not_installed";

    readonly SpikeRig _rig = new();
    readonly TempStateDir _tools = new();

    string Marker => _tools.File("agy-ran");

    public void Dispose()
    {
        _rig.Dispose();
        _tools.Dispose();
    }

    [Fact]
    public async Task Doctor_ReportsInstalledAntigravityAsAvailable()
    {
        await _rig.InitAsync();
        WriteFake("agy");

        var (_, lines) = await DoctorAsync();

        Assert.Contains(Installed, lines);
    }

    [Fact]
    public async Task Doctor_ReportsMissingAntigravityWithoutChangingTheExitCode()
    {
        await _rig.InitAsync();

        var (without, lines) = await DoctorAsync();
        WriteFake("agy");
        var (with, _) = await DoctorAsync();

        Assert.Contains(Missing, lines);
        Assert.Equal(0, without);
        Assert.Equal(0, with);
    }

    [Fact]
    public async Task Doctor_DoesNotStartAntigravity()
    {
        await _rig.InitAsync();
        WriteFake("agy");

        var (_, lines) = await DoctorAsync();

        var line = Assert.Single(lines, l => l.StartsWith("Backend antigravity:", StringComparison.Ordinal));
        Assert.EndsWith("sign-in not_checked", line);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task Doctor_KeepsAntigravityAvailableInInteractiveMode()
    {
        await _rig.InitAsync();
        WriteFake("agy");
        UseInteractiveMode();

        var (_, lines) = await DoctorAsync();

        Assert.Contains(Installed, lines);
    }

    [Fact]
    public async Task Doctor_KeepsTheOtherBackendLines()
    {
        await _rig.InitAsync();
        WriteFake("droid");
        UseInteractiveMode();

        var (_, lines) = await DoctorAsync();

        Assert.Equal(
            [
                "Backend claude: not installed, unavailable, sign-in not_installed",
                "Backend codex: not installed, unavailable, sign-in not_installed",
                "Backend pi: not installed, unavailable, sign-in not_installed",
                "Backend cursor: not installed, unavailable, sign-in not_installed",
                "Backend droid: installed, unavailable, sign-in not_checked",
            ],
            lines.Where(l => l.StartsWith("Backend ", StringComparison.Ordinal)).Take(5));
    }

    /// <summary>A fake CLI that leaves a marker file next to itself if anything runs it.</summary>
    void WriteFake(string name)
    {
        if (OperatingSystem.IsWindows())
        {
            FakeExecutable.Write(_tools.File(name + ".cmd"), $"@echo off\r\necho ran> \"%~dp0{name}-ran\"\r\n");
        }
        else
        {
            FakeExecutable.Write(_tools.File(name), $"#!/bin/sh\necho ran > \"${{0%/*}}/{name}-ran\"\n");
        }
    }

    void UseInteractiveMode()
    {
        var settings = OperatingSystem.IsWindows() ? new LaunchModeSettings("wt")
            : OperatingSystem.IsMacOS() ? new LaunchModeSettings("terminal", "terminal")
            : new LaunchModeSettings("herdr");
        SetupCommand.WriteMode(StateDirectory.Open(_rig.StateDir), settings);
    }

    async Task<(int Exit, string[] Lines)> DoctorAsync()
    {
        var environment = new Dictionary<string, string> { ["PATH"] = _tools.Path, ["HOME"] = _tools.File("home") };
        var (exit, stdout, _) = await _rig.RunToExitAsync(["doctor", "--state-dir", _rig.StateDir], environment);
        return (exit, stdout.ReplaceLineEndings("\n").Split('\n'));
    }
}
