using AgentTeamForge.DAL.Files;
using System.Diagnostics;
using AgentTeamForge.Business.Features.Processes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using System.Runtime.Versioning;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Host.Transport;

namespace AgentTeamForge.Host.Features.Setup;

/// <summary>Local setup and daemon process controls.</summary>
public static class SetupCommand
{
    const string SettingsFile = "launch-mode.json";
    public const int DefaultWebPort = 8765;

    public static int Run(IReadOnlyDictionary<string, string> options, Func<string, IReadOnlyList<string>, (int ExitCode, string Output)>? commandRunner = null,
        string? executablePath = null, string? claudeSettingsPath = null, string? homePath = null, string? extensionPath = null,
        TextReader? input = null, bool? interactive = null, Func<string, string?>? clientEnvironment = null)
    {
        var check = options.ContainsKey("check");
        var apply = options.ContainsKey("apply");
        var autostart = options.GetValueOrDefault("autostart");
        if (autostart == "on")
        {
            autostart = "true";
        }
        if (autostart is not null and not ("true" or "off"))
        {
            Console.Error.WriteLine("error: --autostart must be on or off");
            return 64;
        }
        if (check && apply)
        {
            Console.Error.WriteLine("error: --check and --apply are mutually exclusive");
            return 64;
        }
        if (options.TryGetValue("web-port", out var webPortText)
            && (!int.TryParse(webPortText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort) || parsedPort is < 1 or > 65535))
        {
            Console.Error.WriteLine("error: --web-port must be between 1 and 65535");
            return 64;
        }
        int? idleMinutes = null;
        if (options.TryGetValue("idle-close-minutes", out var idleText))
        {
            if (idleText == "off") { idleMinutes = -1; }
            else if (int.TryParse(idleText, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes <= 1440) { idleMinutes = minutes; }
            else
            {
                Console.Error.WriteLine("error: --idle-close-minutes must be between 0 and 1440 or off");
                return 64;
            }
        }
        int? maxRetained = null;
        if (options.TryGetValue("max-retained-sessions", out var maxText))
        {
            if (!int.TryParse(maxText, NumberStyles.None, CultureInfo.InvariantCulture, out var cap) || cap > 64)
            {
                Console.Error.WriteLine("error: --max-retained-sessions must be between 0 and 64");
                return 64;
            }
            maxRetained = cap;
        }
        var dir = ResolveStateDir(options);
        if (LegacyWindowsStateDir(options, dir) is { } legacy)
        {
            // Never silently orphan jobs, keys and registrations left in the old default.
            Console.Error.WriteLine($"{(check ? "warning" : "error")}: existing state is in the old default {legacy}; the default is now {dir}.");
            Console.Error.WriteLine($"Stop its daemon (atf stop --state-dir \"{legacy}\"), move the directory to {dir}, then rerun setup; or pass --state-dir \"{legacy}\" (not usable with --mode wt).");
            if (!check)
            {
                return 64;
            }
            // The old state must be moved before registrations can be checked against
            // the new default. Reporting missing registrations here is misleading.
            return 1;
        }
        // Refuse before anything is created; a read-only check reports it with the rest instead of failing harder.
        var pathProblem = StateDirectory.SocketPathProblem(dir);
        if (pathProblem is not null && !check)
        {
            Console.Error.WriteLine($"error: {StateDirectory.PathTooLong}: {pathProblem}");
            return 78;
        }
        var mode = options.GetValueOrDefault("mode");
        string? configuredMode = null;
        string? stateProblem = null;
        if (Directory.Exists(dir) && pathProblem is null)
        {
            try
            {
                var existing = StateDirectory.Open(dir);
                configuredMode = ConfiguredMode(existing);
                if (check && File.Exists(existing.ProfileFile))
                {
                    // The same private-file and content checks the daemon and clients apply.
                    _ = ProfileFile.Load(existing);
                    _ = StateDirectory.ReadPrivateFile(existing.CredentialFile);
                }
            }
            // A read-only check reports the state problem with the rest instead of stopping at it.
            catch (StateDirectoryException ex) when (check) { stateProblem = ex.Message; }
        }
        mode ??= configuredMode;
        commandRunner ??= RunCommand;
        if (mode is null && !check && autostart is null)
        {
            if (!(interactive ?? !Console.IsInputRedirected))
            {
                Console.Error.WriteLine("error: fresh non-interactive setup needs --mode headless or --mode herdr (or run in a terminal to choose)");
                return 64;
            }
            mode = ChooseMode(input ?? Console.In, commandRunner);
            if (mode is null)
            {
                return 64;
            }
        }
        if (mode is not ("headless" or "herdr" or "terminal" or "wt")
            && !(check && mode is null) && !(autostart == "off" && !check && configuredMode is null))
        {
            Console.Error.WriteLine("usage: atf setup [--mode headless|herdr|terminal|wt] [--web-port PORT] [--idle-close-minutes MINUTES|off] [--max-retained-sessions COUNT] [--autostart[=off]] [--state-dir DIR] [--check|--apply] [--force]");
            return 64;
        }
        if (mode is not null && !ModeAvailable(mode))
        {
            Console.Error.WriteLine($"error: launch mode {mode} is unavailable on this platform");
            return 64;
        }
        if (mode == "herdr" && !check && HerdrProblem(commandRunner) is { } herdrProblem)
        {
            Console.Error.WriteLine($"error: herdr is unavailable: {herdrProblem}; choose --mode headless explicitly if desired");
            return 64;
        }

        var home = homePath ?? ClientHome();
        var executable = executablePath ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("Executable path unavailable");
        var binary = ClientSetup.StableBinary(executable, home);
        var settingsPath = claudeSettingsPath ?? Path.Combine(home, ".claude", "settings.json");
        if (check)
        {
            Console.Out.WriteLine($"Login autostart: {(LoginAutostart.IsInstalled(home) ? "on" : "off")}");
            var configured = new[] { BackendCatalog.Claude, BackendCatalog.Codex, BackendCatalog.Pi,
                BackendCatalog.Cursor, BackendCatalog.Droid, BackendCatalog.Antigravity };
            var installed = BackendAvailability.ReadInstalled(configured);
            var available = BackendAvailability.Read(configured, mode);
            var signIn = BackendAvailability.ReadSignIn(installed);
            foreach (var backend in configured)
            {
                Console.Out.WriteLine($"Backend {backend}: {(installed[backend] ? "installed" : "not installed")}, " +
                    $"{(available[backend] ? "available" : "unavailable")}, sign-in {signIn[backend]}");
            }
            // The same probe the daemon runs at start for headless launches (A3); interactive launches never run sandboxed.
            foreach (var line in SandboxSelfTest.Run(SandboxSelfTest.Find, SandboxSelfTest.RunProcess).Report())
            {
                Console.Out.WriteLine("Sandbox " + line);
            }
            if (pathProblem is not null)
            {
                Console.Error.WriteLine($"error: {StateDirectory.PathTooLong}: {pathProblem}");
            }
            if (stateProblem is not null)
            {
                Console.Error.WriteLine($"error: {stateProblem}");
            }
            WarnIfTabsCannotStart(mode, dir);
            return ClientSetup.Reconcile(binary, dir, home, settingsPath, extensionPath, commandRunner, apply: false)
                && pathProblem is null && stateProblem is null ? 0 : 1;
        }

        if (!(autostart == "off" && !options.ContainsKey("mode"))
            && ClientConfigProblem(dir, home, options.ContainsKey("force"),
                clientEnvironment ?? (homePath is null ? Environment.GetEnvironmentVariable : _ => null)) is { } configProblem)
        {
            Console.Error.WriteLine($"error: {configProblem}");
            return 64;
        }

        var unsafeBinary = UnsafeRegistrationPath(executable, home);
        var unsafeState = UnsafeRegistrationPath(dir, home);
        // Temporary or worktree state belongs only in an isolated HOME; --force never overrides this.
        if (!(autostart == "off" && !options.ContainsKey("mode")) && unsafeState is not null && UnsafeRegistrationPath(home, home) is null)
        {
            Console.Error.WriteLine($"error: setup would register {unsafeState} in the client configs of HOME={home}; --force cannot override this.");
            Console.Error.WriteLine("For isolated tests, set HOME (and CODEX_HOME, CLAUDE_CONFIG_DIR) to a temporary directory as well.");
            return 64;
        }
        // Disabling autostart removes registrations only, so it never needs the guard.
        if (!(autostart == "off" && !options.ContainsKey("mode")) && !options.ContainsKey("force") && (unsafeBinary is not null || unsafeState is not null))
        {
            Console.Error.WriteLine($"error: setup would write global client registrations using an unsafe {(unsafeBinary is not null ? "binary" : "state directory")} path: {unsafeBinary ?? unsafeState}");
            Console.Error.WriteLine("Use --force only if this is intentional. For testing, use atf start --state-dir DIR or atf mcp --state-dir DIR.");
            return 64;
        }

        if (autostart is not null && !options.ContainsKey("mode"))
        {
            return LoginAutostart.Apply(home, binary, dir, enable: autostart == "true", commandRunner);
        }

        if (!File.Exists(Path.Combine(dir, "profile.json")))
        {
            var result = InitCommand.Run(dir, testProfile: false, queueLimit: null, maxRuntimeSeconds: null);
            if (result != 0)
            {
                return result;
            }
        }

        var state = StateDirectory.Open(dir);
        if (!ProfileFile.Load(state).RealAgents)
        {
            Console.Error.WriteLine("error: setup requires an agents profile");
            return 78;
        }
        // A daemon reads its launch settings when it starts; one already running keeps the old ones.
        int? runningPid = LockIsFree(state) ? null : DaemonLock.ReadOwnerPid(state.LockFile) ?? 0;
        var kittyAddress = Environment.GetEnvironmentVariable("KITTY_LISTEN_ON");
        var settings = mode == "terminal" ? SelectMacTerminal(kittyAddress, commandRunner) : new LaunchModeSettings(mode!);
        if (settings.TerminalProvider == "terminal")
        {
            Console.Out.WriteLine((kittyAddress is { Length: > 0 } ? $"kitty remote control at {kittyAddress} did not answer (needs allow_remote_control); " : "")
                + "Terminal.app hosts agents; allow the app that runs the ATF daemon to control Terminal in System Settings > Privacy & Security > Automation.");
        }
        var webPort = options.TryGetValue("web-port", out webPortText)
            ? int.Parse(webPortText, CultureInfo.InvariantCulture) : ConfiguredWebPort(state);
        WriteMode(state, settings with { WebPort = webPort, IdleCloseMinutes = idleMinutes ?? ConfiguredIdleCloseMinutes(state), MaxRetainedSessions = maxRetained ?? ConfiguredMaxRetainedSessions(state) });

        // A failed client `mcp add` is non-fatal (launch config is written; --check is the health gate). Other failures keep exit 1.
        if (!ClientSetup.Reconcile(binary, state.Path, home, settingsPath, extensionPath, commandRunner, apply: true,
            registrationFailureNonFatal: true))
        {
            return 1;
        }
        if (autostart is not null && LoginAutostart.Apply(home, binary, state.Path, autostart == "true", commandRunner) != 0)
        {
            return 1;
        }

        Console.Out.WriteLine($"Launch mode: {mode}{(mode == "terminal" ? " (" + settings.TerminalProvider + ")" : "")}");
        Console.Out.WriteLine($"Binary: {binary}");
        Console.Out.WriteLine($"State: {state.Path}");
        Console.Out.WriteLine(DaemonStatus(state, runningPid, launchdStarts: autostart == "true" && OperatingSystem.IsMacOS()));
        return 0;
    }

    /// <summary>Setup itself never starts the daemon; on macOS, loading the LaunchAgent does (RunAtLoad).</summary>
    static string DaemonStatus(StateDirectory state, int? runningPid, bool launchdStarts)
    {
        if (runningPid is { } previous)
        {
            return $"Daemon: already running{(previous > 0 ? $" (pid {previous})" : "")} with its previous settings; atf stop applies these from its next start.";
        }
        for (var i = 0; launchdStarts && i < 50 && LockIsFree(state); i++)
        {
            Thread.Sleep(100);
        }
        return LockIsFree(state) ? "The daemon starts on first use."
            : $"Daemon: running{(DaemonLock.ReadOwnerPid(state.LockFile) is { } pid ? $" (pid {pid})" : "")}{(launchdStarts ? ", started by launchd" : "")}.";
    }

    static string? ChooseMode(TextReader input, Func<string, IReadOnlyList<string>, (int ExitCode, string Output)> run)
    {
        var problem = HerdrProblem(run);
        Console.Out.WriteLine(problem is null
            ? "Recommended launch mode: herdr (interactive agent windows are available)."
            : $"Recommended launch mode: headless (Herdr unavailable: {problem}).");
        Console.Out.Write("Choose launch mode by typing herdr or headless: ");
        var choice = input.ReadLine()?.Trim().ToLowerInvariant();
        if (choice is "headless" or "herdr")
        {
            return choice;
        }
        Console.Error.WriteLine("error: type herdr or headless to confirm a launch mode");
        return null;
    }

    static string? HerdrProblem(Func<string, IReadOnlyList<string>, (int ExitCode, string Output)> run)
    {
        if (!ModeAvailable("herdr"))
        {
            return "unsupported platform";
        }
        if (OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            return "no graphical desktop session (WAYLAND_DISPLAY or DISPLAY)";
        }
        var (exitCode, output) = run("herdr", ["--version"]);
        return exitCode == 0 ? null : exitCode == 127 ? "herdr executable not found" : exitCode == ClientSetup.TimedOut ? output :
            $"herdr --version failed: {ClientSetup.BoundedError(output)}";
    }

    static string? UnsafeRegistrationPath(string path, string home)
    {
        var full = Path.GetFullPath(path);
        // Canonical: on macOS the OS reports /tmp and $TMPDIR paths as /private/tmp and /private/var/folders.
        if (!OperatingSystem.IsWindows() && CanonicalPath.Within(full, "/tmp") || CanonicalPath.Within(full, Path.GetTempPath()))
        {
            return $"{full} is under a temporary directory";
        }
        if (full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part is ".worktrees" or "artifacts"))
        {
            return $"{full} is inside .worktrees or artifacts";
        }
        // Stop at HOME: a dotfiles repository in HOME must not flag every normal install.
        for (var parent = Path.GetDirectoryName(full); parent is not null && !CanonicalPath.Within(home, parent); parent = Path.GetDirectoryName(parent))
        {
            if (File.Exists(Path.Combine(parent, ".git")) || Directory.Exists(Path.Combine(parent, ".git")))
            {
                return $"{full} is inside a git worktree";
            }
        }
        return null;
    }

    internal static string ClientHome() => OperatingSystem.IsWindows()
        ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        : Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home
            ? Path.GetFullPath(home)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static string? ClientConfigProblem(string stateDir, string home, bool force, Func<string, string?> environment)
    {
        var defaultState = Path.GetFullPath(Path.Combine(
            environment("XDG_STATE_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(home, ".local", "state"),
            "agentteamforge"));
        var nonDefault = !CanonicalPath.Same(stateDir, defaultState);
        if (nonDefault && !force)
        {
            return $"non-default state directory {stateDir} would change client registrations; use --force only with the intended client HOME";
        }
        foreach (var name in new[] { "CODEX_HOME", "CLAUDE_CONFIG_DIR" })
        {
            if (environment(name) is { Length: > 0 } configured && !CanonicalPath.Within(configured, home))
            {
                return $"{name}={configured} is outside HOME={home}; refusing client config writes for state directory {stateDir}";
            }
        }
        return null;
    }

    static void WarnIfTabsCannotStart(string? mode, string stateDir)
    {
        if (mode == "wt" && WindowsTerminalPaths.CannotRead(stateDir))
        {
            Console.Error.WriteLine($"warning: the state directory {stateDir} is below AppData\\Local; jobs in Windows Terminal tabs do not start from it. Use --state-dir to select a folder outside AppData.");
        }
    }

    public static async Task<int> StartAsync(IReadOnlyDictionary<string, string> options, string? executablePath = null, bool quiet = false, IReadOnlyList<string>? setsidSearch = null)
    {
        var state = StateDirectory.Open(ResolveStateDir(options));
        var profile = ProfileFile.Load(state);
        var mode = ConfiguredMode(state) ?? (profile.TestProfile ? "headless" : ReadMode(state));
        if (!ModeAvailable(mode))
        {
            Console.Error.WriteLine($"error: launch mode {mode} is unavailable on this platform");
            return 64;
        }
        if (!quiet)
        {
            WarnIfTabsCannotStart(mode, state.Path);
        }
        // Concurrent starters (several MCP bridges) queue here so only one probes and
        // launches; a probe must never overlap a starting daemon's own lock attempt.
        DaemonLock? gate;
        try
        {
            // Check the endpoint before taking a start lock: an existing daemon may
            // belong to another user, whose state directory also denies the lock.
            _ = await EndpointReadyAsync(state);
            gate = await AcquireStartGateAsync(state);
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: {IpcProtocol.AccessDenied}: {IpcClient.AccessDeniedDetail}");
            return 1;
        }
        using var acquiredGate = gate;
        if (gate is null)
        {
            Console.Error.WriteLine($"error: another daemon start did not finish; see {state.Path}/daemon.log");
            return 1;
        }
        try
        {
            using var probe = DaemonLock.TryAcquire(state.LockFile);
            if (probe is null)
            {
                return await WaitForReadyAsync(state, quiet);
            }
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: {IpcProtocol.AccessDenied}: {IpcClient.AccessDeniedDetail}");
            return 1;
        }

        var binary = Path.GetFullPath(executablePath ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("Executable path unavailable"));
        if (!profile.TestProfile)
        {
            binary = ClientSetup.CurrentRelease(binary, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }
        NoteVanishedDaemon(state);
        try
        {
            return OperatingSystem.IsWindows()
                ? await StartWindowsAsync(state, binary, quiet)
                : await StartPosixAsync(state, binary, quiet, profile.TestProfile, setsidSearch);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine($"error: daemon could not start: {ex.Message}");
            return 1;
        }
    }

    static async Task<int> StartPosixAsync(StateDirectory state, string binary, bool quiet, bool testProfile, IReadOnlyList<string>? setsidSearch = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsLinux()
            && LoginAutostart.UseSystemdUserUnit(home, ClientSetup.StableBinary(binary, home), state.Path))
        {
            var service = new ProcessStartInfo("systemctl")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            service.ArgumentList.Add("--user");
            service.ArgumentList.Add("start");
            service.ArgumentList.Add("agentteamforge.service");
            DaemonEnvironment.Scrub(service.Environment);
            SystemdUser.EnsureRuntimeDir(service.Environment);
            using var starter = NonInteractiveProcess.Start(service) ?? throw new InvalidOperationException("systemctl launch failed");
            var output = starter.StandardOutput.ReadToEndAsync();
            var error = starter.StandardError.ReadToEndAsync();
            await starter.WaitForExitAsync();
            if (starter.ExitCode != 0)
            {
                Console.Error.WriteLine($"error: systemd user daemon start failed: {(await error).Trim()} {(await output).Trim()}".Trim());
                return 1;
            }
            await Task.WhenAll(output, error);
            return await WaitForReadyAsync(state, quiet);
        }
        if (OperatingSystem.IsMacOS()
            && LoginAutostart.LaunchdService(home, ClientSetup.StableBinary(binary, home), state.Path, RunCommand) is { } launchdService)
        {
            // Kickstart starts the loaded job only if it is not running; a launchd-owned daemon outlives this client.
            var (code, output) = RunCommand("launchctl", ["kickstart", launchdService]);
            if (code != 0)
            {
                Console.Error.WriteLine($"error: launchd daemon start failed: {ClientSetup.BoundedError(output)}");
                return 1;
            }
            return await WaitForReadyAsync(state, quiet);
        }
        using var input = File.OpenHandle("/dev/null", FileMode.Open, FileAccess.Read);
        var logPath = Path.Combine(state.Path, "daemon.log");
        using var log = AppendOnlyFile.Open(logPath);
        var info = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            StartDetached = true,
            StandardInputHandle = input,
            StandardOutputHandle = log.Handle,
            StandardErrorHandle = log.Handle,
            InheritedHandles = [],
        };
        DaemonEnvironment.Scrub(info.Environment);
        // Its stderr is this log already; naming it keeps the daemon from writing each line twice.
        info.Environment["ATF_DAEMON_LOG"] = logPath;
        SystemdUser.EnsureRuntimeDir(info.Environment);
        // A transient service leaves the caller's cgroup, so its teardown cannot SIGKILL the daemon, and
        // systemd records the exit status. Test profiles never create units.
        var asService = !testProfile && SystemdUser.ServiceAvailable(
            name => info.Environment.TryGetValue(name, out var value) ? value : null, FindExecutable);
        var envFile = Path.Combine(state.Path, SystemdUser.EnvFile);
        // Any failure from here on (file write, process start, readiness) must not leave credentials behind.
        try
        {
            if (asService)
            {
                // A service inherits nothing from this process: hand the scrubbed environment over in a 0600 file.
                var unit = SystemdUser.NewUnitName();
                File.WriteAllText(Path.Combine(state.Path, SystemdUser.UnitFile), unit);
                File.Delete(Path.Combine(state.Path, SystemdUser.ExitFile));
                SystemdUser.WriteEnvironmentFile(envFile, info.Environment);
                info.FileName = "systemd-run";
                foreach (var arg in SystemdUser.ServicePrefix(state.Path, unit, logPath, WorkingDirectory())) { info.ArgumentList.Add(arg); }
                info.ArgumentList.Add(binary);
            }
            info.ArgumentList.Add("daemon");
            info.ArgumentList.Add("--state-dir");
            info.ArgumentList.Add(state.Path);
            // The scope leaves the cgroup but the daemon stays a child of this process, so a host that tree-kills
            // by ppid (Claude Code does) would take it down. `setsid --fork` makes it a grandchild whose parent exits
            // at once, so it is reparented to the subreaper. Without setsid the launch stays a direct child.
            // systemd-run returns as soon as the unit is queued, so a service launch has no daemon handle to follow.
            var detached = asService;
            string? detachWarning = null;
            if (OperatingSystem.IsLinux())
            {
                if (ResolveSetsid(setsidSearch) is { } setsid)
                {
                    detached = Detach(info, setsid);
                }
                else if (!asService)
                {
                    const string warning = "warning: setsid (util-linux) not found; the daemon stays attached to its starter and can be killed with it";
                    Console.Error.WriteLine(warning);
                    detachWarning = warning;
                }
            }
            var logOffset = RandomAccess.GetLength(log.Handle);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Daemon launch failed");
            var ready = detached
                ? await WaitForReadyAsync(state, quiet, null, logOffset)
                : await WaitForReadyAsync(state, quiet, process);
            if (detachWarning is not null)
            {
                // Logged after the launch so it follows the daemon's own start record.
                log.WriteLine($"[atf-daemon] {DateTime.UtcNow:O} {detachWarning}");
            }
            return ready;
        }
        finally
        {
            if (asService) { File.Delete(envFile); }
        }
    }

    static string? WorkingDirectory()
    {
        try { return Environment.CurrentDirectory; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static readonly string[] SetsidLocations = ["/usr/bin/setsid", "/bin/setsid"];

    /// <summary>PATH first, then the fixed util-linux locations; <paramref name="search"/> (tests) replaces both.</summary>
    static string? ResolveSetsid(IReadOnlyList<string>? search) =>
        search is null
            ? FindExecutable("setsid") ?? SetsidLocations.FirstOrDefault(File.Exists)
            : search.FirstOrDefault(File.Exists);

    static bool Detach(ProcessStartInfo info, string setsid)
    {
        var args = info.ArgumentList.ToList();
        info.ArgumentList.Clear();
        info.ArgumentList.Add("--fork");
        info.ArgumentList.Add(info.FileName);
        foreach (var arg in args) { info.ArgumentList.Add(arg); }
        info.FileName = setsid;
        return true;
    }

    /// <summary>With no process handle: the daemon this start launched logged "starting pid=N" after <paramref name="logOffset"/> and N is gone.</summary>
    static bool DetachedDaemonGone(StateDirectory state, long logOffset)
    {
        try
        {
            var path = Path.Combine(state.Path, "daemon.log");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(Math.Min(logOffset, stream.Length), SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            int? started = null;
            while (reader.ReadLine() is { } line)
            {
                if (line.Contains(" starting pid=", StringComparison.Ordinal)
                    && int.TryParse(line[(line.LastIndexOf("pid=", StringComparison.Ordinal) + 4)..].Trim(), out var pid))
                {
                    started = pid;
                }
            }
            return started is { } n && !Directory.Exists($"/proc/{n}");
        }
        catch (IOException) { return false; }
    }

    public static int Stop(IReadOnlyDictionary<string, string> options, TimeSpan? wait = null)
    {
        var limit = wait ?? TimeSpan.FromSeconds(5);
        // Loose permissions do not block stop: it reads no secret and signals only a PID verified as this
        // state's own daemon (IsOurDaemon), and refusing would leave that daemon serving an exposed directory.
        var state = StateDirectory.Open(ResolveStateDir(options),
            problem => Console.Error.WriteLine($"warning: {problem}; stopping the daemon anyway"));
        if (OperatingSystem.IsWindows())
        {
            return StopWindows(state, limit);
        }

        if (LockIsFree(state))
        {
            Console.Out.WriteLine("Daemon is not running.");
            return 0;
        }

        var pid = DaemonLock.ReadOwnerPid(state.LockFile);
        if (pid is null)
        {
            Console.Error.WriteLine("error: daemon lock is held but its PID is unavailable");
            return 1;
        }

        if (OperatingSystem.IsMacOS())
        {
            var token = DarwinProcess.CreationToken(pid.Value);
            if (token is null)
            {
                return StoppedDuringCheck(state);
            }

            if (!IsOurDaemon(pid.Value, state.Path))
            {
                Console.Error.WriteLine("error: lock PID is not this state's atf daemon; no signal sent");
                return 1;
            }
            if (!DarwinProcess.SignalIfSame(pid.Value, token.Value, Native.SigTerm))
            {
                return StoppedDuringCheck(state);
            }

            return AwaitExit(pid.Value, limit, () => DarwinProcess.Info(pid.Value) is not { } entry || entry.Token != token || entry.IsZombie);
        }

        using var process = Pidfd.Open(pid.Value);
        if (process is null)
        {
            return StoppedDuringCheck(state);
        }

        if (!IsOurDaemon(pid.Value, state.Path))
        {
            if (LockIsFree(state))
            {
                Console.Out.WriteLine("Daemon is not running.");
                return 0;
            }

            Console.Error.WriteLine("error: lock PID is not this state's atf daemon; no signal sent");
            return 1;
        }

        if (!Pidfd.Signal(process, Native.SigTerm))
        {
            return StoppedDuringCheck(state);
        }

        // The pidfd pins this process: signal 0 fails once it is reaped, even if the PID is reused.
        return AwaitExit(pid.Value, limit, () => !Pidfd.Signal(process, 0) || LinuxZombie(pid.Value));
    }

    /// <summary>
    /// Waits for the signalled process itself, not for the lock: a waiting starter (a bridge or launchd)
    /// may take the lock over the moment this daemon releases it, and that is not a failed stop.
    /// </summary>
    static int AwaitExit(int pid, TimeSpan limit, Func<bool> exited)
    {
        for (var i = 0; i < limit.TotalSeconds * 10; i++)
        {
            if (exited())
            {
                Console.Out.WriteLine($"Stopped daemon {pid}.");
                return 0;
            }
            Thread.Sleep(100);
        }
        Console.Error.WriteLine($"error: daemon {pid} did not stop within {limit.TotalSeconds:0} seconds");
        return 1;
    }

    static bool LinuxZombie(int pid)
    {
        try
        {
            // Field 3 of /proc/PID/stat follows the parenthesised command name, which may itself contain ") ".
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var end = stat.LastIndexOf(')');
            return end < 0 || end + 2 >= stat.Length || stat[end + 2] is 'Z' or 'X';
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    static int StoppedDuringCheck(StateDirectory state)
    {
        if (LockIsFree(state))
        {
            Console.Out.WriteLine("Daemon is not running.");
            return 0;
        }

        Console.Error.WriteLine("error: daemon process could not be signaled; no signal sent");
        return 1;
    }

    [SupportedOSPlatform("windows")]
    static async Task<int> StartWindowsAsync(StateDirectory state, string binary, bool quiet)
    {
        using var process = WindowsDaemonLauncher.Start(binary, state.Path);
        return await WaitForReadyAsync(state, quiet, process);
    }

    static async Task<int> WaitForReadyAsync(StateDirectory state, bool quiet, Process? launched = null, long? detachedLogOffset = null)
    {
        for (var i = 0; i < 200; i++)
        {
            var pid = DaemonLock.ReadOwnerPid(state.LockFile);
            try
            {
                if (pid is > 0 && (launched is null && detachedLogOffset is null || launched is not null && pid != launched.Id || OperatingSystem.IsWindows() || ReadyLogged(state, pid.Value))
                    && await EndpointReadyAsync(state))
                {
                    return PrintRunningPid(state, quiet);
                }
            }
            catch (UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"error: {IpcProtocol.AccessDenied}: {IpcClient.AccessDeniedDetail}");
                return 1;
            }
            if (detachedLogOffset is { } offset && DetachedDaemonGone(state, offset))
            {
                using var other = DaemonLock.TryAcquire(state.LockFile);
                if (other is not null)
                {
                    EchoStartupFailure(state, null);
                    Console.Error.WriteLine($"error: daemon exited; see {state.Path}/daemon.log");
                    return 1;
                }
            }
            if (launched?.HasExited == true)
            {
                using var other = DaemonLock.TryAcquire(state.LockFile);
                if (other is not null)
                {
                    EchoStartupFailure(state, OperatingSystem.IsWindows() ? null : launched.Id);
                    Console.Error.WriteLine(OperatingSystem.IsWindows()
                        ? $"error: daemon exited; see {state.Path}/daemon.log"
                        : $"error: daemon exited ({launched.ExitCode}); see {state.Path}/daemon.log");
                    return 1;
                }
            }
            await Task.Delay(50);
        }
        Console.Error.WriteLine($"error: daemon did not become ready; see {state.Path}/daemon.log");
        return 1;
    }

    /// <summary>
    /// A daemon that refused to start (corrupt database, bad profile) says why in its log; show the caller
    /// what the daemon with <paramref name="pid"/> (or, when unknown, the most recently started one) logged.
    /// </summary>
    static void EchoStartupFailure(StateDirectory state, int? pid)
    {
        try
        {
            var path = Path.Combine(state.Path, "daemon.log");
            if (!File.Exists(path))
            {
                return;
            }
            var lines = LiveFiles.ReadLines(path).ToList();
            var start = lines.FindLastIndex(line => pid is null
                ? line.Contains(" starting pid=", StringComparison.Ordinal)
                : line.EndsWith($" starting pid={pid}", StringComparison.Ordinal));
            if (start < 0)
            {
                return;
            }
            foreach (var line in lines.Skip(start + 1).TakeLast(10))
            {
                Console.Error.WriteLine(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static async Task<DaemonLock?> AcquireStartGateAsync(StateDirectory state)
    {
        for (var i = 0; i < 300; i++)
        {
            if (DaemonLock.TryAcquire(Path.Combine(state.Path, "start.lock")) is { } gate)
            {
                return gate;
            }
            await Task.Delay(50);
        }
        return null;
    }

    /// <summary>Dates a silent death: the last logged daemon reported ready and never logged a stop, yet the lock is free.</summary>
    internal static void NoteVanishedDaemon(StateDirectory state)
    {
        try
        {
            var path = Path.Combine(state.Path, "daemon.log");
            if (!File.Exists(path))
            {
                return;
            }

            string? starting = null, live = null;
            foreach (var line in LiveFiles.ReadLines(path))
            {
                if (line.Contains(" starting pid=", StringComparison.Ordinal))
                {
                    starting = line[(line.LastIndexOf("pid=", StringComparison.Ordinal) + 4)..].Trim();
                }
                else if (starting is not null && line.EndsWith(" ready pid=" + starting, StringComparison.Ordinal))
                {
                    live = starting;
                }
                else if (line.Contains("daemon_already_running", StringComparison.Ordinal))
                {
                    starting = null; // The failed second daemon; the ready one is still live.
                }
                else if (line.Contains(" stopped reason=", StringComparison.Ordinal) || line.Contains(" stopping: ", StringComparison.Ordinal)
                    || line.Contains(" fatal:", StringComparison.Ordinal) || line.Contains(" gone without stop", StringComparison.Ordinal))
                {
                    live = null;
                }
            }

            if (live is not null)
            {
                using var log = AppendOnlyFile.Open(path);
                var result = SystemdUser.LastExitResult(state.Path);
                log.WriteLine($"[atf-daemon] {DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss.fff'Z'} previous daemon {live} gone without stop"
                    + (result is null ? "" : " " + result));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static bool ReadyLogged(StateDirectory state, int pid)
    {
        try
        {
            return File.Exists(Path.Combine(state.Path, "daemon.log")) && LiveFiles.ReadLines(Path.Combine(state.Path, "daemon.log"))
                .Any(line => line.StartsWith("[atf-daemon] ", StringComparison.Ordinal) && line.EndsWith($" ready pid={pid}", StringComparison.Ordinal));
        }
        catch (IOException) { return false; }
    }

    static async Task<bool> EndpointReadyAsync(StateDirectory state)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var timeout = new CancellationTokenSource(50);
                using var pipe = await WindowsPipe.ConnectAsync(state.Socket, timeout.Token);
            }
            else
            {
                using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
                using var timeout = new CancellationTokenSource(50);
                await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(state.Socket), timeout.Token);
            }
            return true;
        }
        catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.AccessDenied)
        {
            throw new UnauthorizedAccessException(IpcClient.AccessDeniedDetail, ex);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException or TimeoutException) { return false; }
    }

    static int StopWindows(StateDirectory state, TimeSpan limit)
    {
        if (LockIsFree(state))
        {
            Console.Out.WriteLine("Daemon is not running.");
            return 0;
        }
        var pid = DaemonLock.ReadOwnerPid(state.LockFile);
        if (pid is null || !IsOurWindowsDaemon(pid.Value, state.Path))
        {
            Console.Error.WriteLine("error: lock PID is not this state's atf daemon; no signal sent");
            return 1;
        }
        try
        {
            using var process = Process.GetProcessById(pid.Value);
            process.Kill();
            return AwaitExit(pid.Value, limit, () => process.HasExited);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return StoppedDuringCheck(state);
        }
    }

    static bool IsOurWindowsDaemon(int pid, string statePath)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!Path.GetFullPath(process.MainModule?.FileName ?? "").Equals(Path.GetFullPath(Environment.ProcessPath!), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add($"(Get-CimInstance Win32_Process -Filter 'ProcessId={pid}').CommandLine");
            using var query = NonInteractiveProcess.Start(info);
            if (query is null)
            {
                return false;
            }

            var commandLine = query.StandardOutput.ReadToEnd();
            query.WaitForExit(5000);
            var args = query.ExitCode == 0 ? WindowsCommandLine.Split(commandLine.Trim()) : null;
            return args is { Length: >= 4 } && args[1] == "daemon" && args[2] == "--state-dir"
                && CanonicalPath.Same(args[3], statePath);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    internal static bool LockIsFree(StateDirectory state)
    {
        using var probe = DaemonLock.TryAcquire(state.LockFile);
        return probe is not null;
    }

    static bool IsOurDaemon(int pid, string statePath)
    {
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                var args = DarwinProcess.Arguments(pid)?.Args;
                if (args is not { Length: >= 4 } || Path.GetFileName(args[0]) != "atf"
                    || args[1] != "daemon" || args[2] != "--state-dir")
                {
                    return false;
                }
                // A daemon started by hand with a relative --state-dir resolved it against its own cwd.
                var daemonState = Path.IsPathFullyQualified(args[3]) ? args[3]
                    : DarwinProcess.WorkingDirectory(pid) is { } cwd ? Path.Combine(cwd, args[3]) : null;
                return daemonState is not null && CanonicalPath.Same(daemonState, statePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
        try
        {
            var proc = $"/proc/{pid}";
            var exe = new FileInfo(Path.Combine(proc, "exe")).LinkTarget;
            const string deleted = " (deleted)";
            if (exe is null || Path.GetFileName(exe.EndsWith(deleted, StringComparison.Ordinal) ? exe[..^deleted.Length] : exe) != "atf")
            {
                return false;
            }

            var uid = File.ReadLines(Path.Combine(proc, "status"))
                .FirstOrDefault(line => line.StartsWith("Uid:", StringComparison.Ordinal))?
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (uid is not { Length: >= 2 } || !uint.TryParse(uid[1], out var owner) || owner != Native.geteuid())
            {
                return false;
            }

            var args = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(proc, "cmdline")))
                .Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (args.Length < 4 || Path.GetFileName(args[0]) != "atf"
                || args[1] != "daemon" || args[2] != "--state-dir")
            {
                return false;
            }

            var cwd = Path.IsPathFullyQualified(args[3]) ? null : new DirectoryInfo(Path.Combine(proc, "cwd")).LinkTarget;
            if (!Path.IsPathFullyQualified(args[3]) && cwd is null)
            {
                return false;
            }

            var daemonState = cwd is null ? args[3] : Path.Combine(cwd, args[3]);
            return CanonicalPath.Same(daemonState, statePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static string ResolveStateDir(IReadOnlyDictionary<string, string> options) => Path.GetFullPath(
        options.TryGetValue("state-dir", out var specified) ? specified :
        // One home-based default on every OS. Not %LOCALAPPDATA% on Windows: Windows Terminal is a
        // packaged (MSIX) app whose tabs see a virtualized AppData\Local where directories created by
        // unpackaged processes are invisible, so `wt ... powershell -File <state>\wt\*.ps1` fails.
        Path.Combine(Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } xdg ? xdg :
            Path.Combine(ClientHome(), ".local", "state"), "agentteamforge"));

    /// <summary>The pre-move Windows default (%LOCALAPPDATA%\AgentTeamForge) when it holds state and the new default does not.</summary>
    static string? LegacyWindowsStateDir(IReadOnlyDictionary<string, string> options, string dir)
    {
        if (!OperatingSystem.IsWindows() || options.ContainsKey("state-dir") || Directory.Exists(dir))
        {
            return null;
        }
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var legacy = localAppData.Length > 0 ? Path.Combine(localAppData, "AgentTeamForge") : null;
        return legacy is not null && File.Exists(Path.Combine(legacy, "profile.json")) ? legacy : null;
    }

    static int PrintRunningPid(StateDirectory state, bool quiet = false)
    {
        var pid = DaemonLock.ReadOwnerPid(state.LockFile);
        if (pid is null)
        {
            Console.Error.WriteLine("error: daemon running but PID unavailable");
            return 1;
        }

        if (!quiet)
        {
            Console.Out.WriteLine(pid.Value);
        }
        return 0;
    }

    internal static void WriteMode(StateDirectory state, LaunchModeSettings settings)
    {
        var path = Path.Combine(state.Path, SettingsFile);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, PrivateFiles.Options(FileMode.CreateNew, FileAccess.Write)))
            {
                JsonSerializer.Serialize(file, settings, SetupCommandJson.Default.LaunchModeSettings);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    internal static void EnableClaudeInbound(string path)
    {
        var parent = Path.GetDirectoryName(path)!;
        StateDirectory.CreatePrivateDirectory(parent);
        using var existing = File.Exists(path)
            ? ClientSetup.ReadClaudeSettings(path)
            : null;
        if (existing is not null && existing.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Claude settings must be an object");
        }
        if (existing?.RootElement.TryGetProperty("crossSessionInbound", out var inbound) == true
            && inbound.ValueKind == JsonValueKind.String && inbound.GetString() == "accept")
        {
            return;
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, PrivateFiles.Options(FileMode.CreateNew, FileAccess.Write)))
            {
                using var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
                writer.WriteStartObject();
                if (existing is not null)
                {
                    foreach (var property in existing.RootElement.EnumerateObject())
                    {
                        if (property.Name == "crossSessionInbound")
                        {
                            continue;
                        }
                        property.WriteTo(writer);
                    }
                }
                writer.WriteString("crossSessionInbound", "accept");
                writer.WriteEndObject();
                writer.Flush();
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    internal static LaunchModeSettings ReadSettings(StateDirectory state)
    {
        var path = Path.Combine(state.Path, SettingsFile);
        var settings = StateJson.Read(path, "launch_mode_invalid", SetupCommandJson.Default.LaunchModeSettings, "mode");
        if (settings.Mode is not ("headless" or "herdr" or "terminal" or "wt")
            || settings.Mode == "terminal" && (settings.TerminalProvider is not ("terminal" or "kitty")
                || settings.TerminalProvider == "kitty" && (settings.KittyAddress is null || settings.KittyBinary is null))
            || settings.WebPort is not (>= 1 and <= 65535) || settings.IdleCloseMinutes is < -1 or > 1440 || settings.MaxRetainedSessions is < 0 or > 64)
        {
            throw new StateDirectoryException("launch_mode_invalid", $"{path} has an unsupported mode, terminal, port or limit value; run atf setup to rewrite it");
        }

        return settings;
    }

    static string ReadMode(StateDirectory state) => ReadSettings(state).Mode;

    internal static LaunchModeSettings SelectMacTerminal(string? address,
        Func<string, IReadOnlyList<string>, (int ExitCode, string Output)> runner, string? kittyBinary = null)
    {
        if (address is { Length: > 0 } && address.StartsWith("unix:", StringComparison.Ordinal)
            && (kittyBinary ?? FindExecutable("kitty")) is { } binary)
        {
            try
            {
                if (runner(binary, ["@", "--to", address, "ls"]).ExitCode == 0)
                {
                    return new("terminal", "kitty", address, binary);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return new("terminal", "terminal");
    }

    internal static string? FindExecutable(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (directory.Length > 0 && File.Exists(Path.Combine(directory, name)))
            {
                return Path.Combine(directory, name);
            }
        }
        return null;
    }

    static bool ModeAvailable(string mode) => mode switch
    {
        "wt" => OperatingSystem.IsWindows(),
        "terminal" => OperatingSystem.IsMacOS(),
        "herdr" => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
        _ => true,
    };

    internal static LaunchModeSettings? ConfiguredSettings(StateDirectory state) =>
        File.Exists(Path.Combine(state.Path, SettingsFile)) ? ReadSettings(state) : null;

    internal static string? ConfiguredMode(StateDirectory state) =>
        File.Exists(Path.Combine(state.Path, SettingsFile)) ? ReadMode(state) : null;

    internal static LaunchModeSettings? ConfiguredTerminal(StateDirectory state) =>
        File.Exists(Path.Combine(state.Path, SettingsFile)) && ReadSettings(state) is { Mode: "terminal" } settings ? settings : null;

    internal static int ConfiguredMaxRetainedSessions(StateDirectory state) =>
        File.Exists(Path.Combine(state.Path, SettingsFile)) ? ReadSettings(state).MaxRetainedSessions : 16;

    internal static int ConfiguredIdleCloseMinutes(StateDirectory state) =>
        File.Exists(Path.Combine(state.Path, SettingsFile)) ? ReadSettings(state).IdleCloseMinutes : 5;

    public static int ConfiguredWebPort(StateDirectory state) =>
        File.Exists(Path.Combine(state.Path, SettingsFile)) ? ReadSettings(state).WebPort : DefaultWebPort;

    internal static (int ExitCode, string Output) RunCommand(string tool, IReadOnlyList<string> args) =>
        RunCommand(tool, args, args is ["--version"] ? ProbeTimeout : CommandTimeout);

    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Runs a client command, bounded by <paramref name="timeout"/>: a looping wrapper ends in
    /// <see cref="ClientSetup.TimedOut"/> and a clear message instead of hanging setup.
    /// </summary>
    internal static (int ExitCode, string Output) RunCommand(string tool, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : ToolExecutable.Resolve(tool))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // `claude mcp get` health-checks the registration by spawning `atf mcp`; that bridge must not start the daemon.
        info.Environment[Jobs.JobsMcpBridge.HealthCheckVariable] = "1";
        // Run from "/" so mise never walks an ancestor chain containing the caller's (or an isolated HOME's parent) configs.
        if (!OperatingSystem.IsWindows())
        {
            info.WorkingDirectory = "/";
        }
        if (OperatingSystem.IsWindows())
        {
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-Command");
            // Keep the not-installed (127) and native exit-code contract of the direct launch.
            info.ArgumentList.Add($"if (-not (Get-Command -Name {QuotePowerShell(tool)} -CommandType Application,ExternalScript -ErrorAction SilentlyContinue)) {{ exit 127 }}; & "
                + string.Join(' ', new[] { tool }.Concat(args).Select(QuotePowerShell)) + "; exit $LASTEXITCODE");
        }
        else
        {
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }
        }

        try
        {
            using var process = NonInteractiveProcess.Start(info) ?? throw new InvalidOperationException($"Cannot start {tool}");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                OwnedProcessTermination.Kill(process);
                return (ClientSetup.TimedOut, ClientSetup.NoResponse(tool, timeout));
            }
            var output = stdout.GetAwaiter().GetResult();
            var error = stderr.GetAwaiter().GetResult();
            return (process.ExitCode, process.ExitCode == 0 ? output : error.Length > 0 ? error : output);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (127, "");
        }
    }

    static string QuotePowerShell(string value) => PowerShellText.Quote(value);
}

public sealed record LaunchModeSettings(string Mode, string? TerminalProvider = null, string? KittyAddress = null, string? KittyBinary = null)
{
    public int MaxRetainedSessions { get; init; } = 16;
    public int IdleCloseMinutes { get; init; } = 5;
    public int WebPort { get; init; } = SetupCommand.DefaultWebPort;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(LaunchModeSettings))]
public sealed partial class SetupCommandJson : JsonSerializerContext;
