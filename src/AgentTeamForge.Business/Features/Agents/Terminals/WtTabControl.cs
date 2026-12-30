using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Files;

namespace AgentTeamForge.Business.Features.Agents.Terminals;

/// <summary>Windows Terminal hands off the tab; the wrapper PID and creation time own its lifetime.</summary>
internal sealed class WtTabControl : IWtTabControl
{
    readonly ConcurrentDictionary<string, OwnedTab> _tabs = [];
    // Job Object handles of live tabs, by wrapper path. A held handle also keeps the wrapper's kill-on-close from acting.
    readonly ConcurrentDictionary<string, nint> _jobs = [];
    readonly ConcurrentDictionary<string, bool> _watched = [];
    readonly string? _codexHome = CodexPaths.LaunchHome(Environment.GetEnvironmentVariable, Environment.CurrentDirectory);

    // Launch seams: tests substitute real, windowless processes for wt.exe and the console.
    readonly Func<string?> _findWt;
    readonly Func<string, IEnumerable<string>, WindowsConsoleProcess> _startTab;
    readonly Func<string, WindowsConsoleProcess> _startConsole;

    public WtTabControl() : this(() => FindExecutable("wt.exe"),
        (wt, args) => WindowsConsoleProcess.Start(wt, args, newConsole: false), WindowsConsoleProcess.StartConsole)
    { }

    internal WtTabControl(Func<string?> findWt, Func<string, IEnumerable<string>, WindowsConsoleProcess> startTab,
        Func<string, WindowsConsoleProcess> startConsole) => (_findWt, _startTab, _startConsole) = (findWt, startTab, startConsole);

    public void Preflight(InteractiveAgentKind kind)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new BackendNotStartedException("wt interactive mode requires Windows");
        }
        if (FindExecutable("powershell.exe") is null)
        {
            throw new BackendNotStartedException("Windows PowerShell is unavailable");
        }
        if (kind == InteractiveAgentKind.Pi)
        {
            ValidateWindowsAgentBinary(WindowsPiLauncher()[0]);
        }
        else
        {
            var binary = WindowsAgentBinary(kind == InteractiveAgentKind.Claude ? "claude" : "codex");
            EnsureInteractiveCodexNative(kind, binary);
            ValidateWindowsAgentBinary(binary);
        }
    }

    public async Task StartAsync(InteractiveLaunch launch, string prompt, CancellationToken cancellationToken)
    {
        Preflight(launch.Kind);
        var wrapper = launch.BootstrapPath;
        var sidecar = Path.ChangeExtension(wrapper, ".pid");
        var startError = Path.ChangeExtension(wrapper, ".start-error");
        var promptFile = Path.ChangeExtension(wrapper, ".prompt.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(wrapper)!);
        if (File.Exists(sidecar))
        {
            File.Delete(sidecar);
        }
        if (File.Exists(startError)) { File.Delete(startError); }
        File.Delete(Path.ChangeExtension(wrapper, ".claim"));

        if (launch.JobId is { } jobId)
        {
            await File.WriteAllTextAsync(Path.ChangeExtension(wrapper, ".job"), jobId, Encoding.ASCII, cancellationToken);
        }
        await File.WriteAllTextAsync(promptFile, prompt, Encoding.UTF8, cancellationToken);
        if (launch.Kind == InteractiveAgentKind.Codex)
        {
            await File.WriteAllTextAsync(HookScript(launch), CodexHookScript(launch), Encoding.UTF8, cancellationToken);
            await File.WriteAllTextAsync(HookLauncher(launch), CodexHookLauncher(launch), Encoding.ASCII, cancellationToken);
        }
        await File.WriteAllBytesAsync(wrapper, WrapperBytes(launch, prompt, sidecar, _codexHome), cancellationToken);

        var wt = _findWt();
        var args = WtCommandLine.Arguments(
            ["-w", "wt-atf", "nt", "--title", launch.TabLabel ?? launch.AgentName, "--suppressApplicationTitle"],
            ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", wrapper]);
        if (wt is null || args is null)
        {
            await StartConsoleAsync(launch, wrapper, sidecar, cancellationToken);
            return;
        }
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (localAppData.Length > 0 && Path.GetFullPath(wrapper).StartsWith(
            Path.TrimEndingDirectorySeparator(localAppData) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            // Windows Terminal is MSIX-packaged; its tabs see a virtualized AppData\Local and cannot find the wrapper.
            throw new IOException($"state directory is under {localAppData}, which Windows Terminal tabs cannot read; use a --state-dir outside it");
        }
        WindowsConsoleProcess? launcher = null;
        try
        {
            try { launcher = _startTab(wt, args); }
            catch (System.ComponentModel.Win32Exception) { }
            if (launcher is not null)
            {
                if (await AwaitTabAsync(launch, wrapper, sidecar, () => (launcher.HasExited, launcher.HasExited ? launcher.ExitCode : 0), cancellationToken) is null)
                {
                    return;
                }
            }
        }
        finally { launcher?.Dispose(); }
        // Keep the existing console fallback when wt.exe did not return a launcher or
        // failed before any wrapper claimed the launch. A tab that shows up late
        // loses that claim, so only one copy ever starts the agent.
        // A fresh console remains interactive; never switch to a pipe/headless run.
        await StartConsoleAsync(launch, wrapper, sidecar, cancellationToken);
    }

    async Task StartConsoleAsync(InteractiveLaunch launch, string wrapper, string sidecar, CancellationToken token)
    {
        WindowsConsoleProcess started;
        try { started = _startConsole(wrapper); }
        catch (System.ComponentModel.Win32Exception ex) { throw new IOException("interactive console could not start", ex); }
        using var process = started;
        if (await AwaitTabAsync(launch, wrapper, sidecar, () => (process.HasExited, process.ExitCode), token) is { } code)
        {
            throw new IOException($"interactive launcher exited {code}");
        }
    }

    /// <summary>Null when the wrapper reported; otherwise the exit code of a launcher that failed with the launch unclaimed.</summary>
    async Task<int?> AwaitTabAsync(InteractiveLaunch launch, string wrapper, string sidecar, Func<(bool Exited, int Code)> status, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = InteractiveStartup.Timeout;
        deadline.CancelAfter(timeout);
        try
        {
            return await PollTabAsync(launch, wrapper, sidecar, status, deadline.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"interactive agent did not report its PID within {timeout.TotalSeconds:0} seconds (wrapper {wrapper})", ex);
        }
    }

    async Task<int?> PollTabAsync(InteractiveLaunch launch, string wrapper, string sidecar, Func<(bool Exited, int Code)> status, CancellationToken token)
    {
        while (true)
        {
            if (TryReadOwned(sidecar, wrapper) is { } tab)
            {
                if (TryIdentity(tab.Pid) != tab.Created) { return null; }
                _tabs[launch.AgentName] = tab;
                Watch(launch.AgentName, tab);
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                if (!IsAlive(launch))
                {
                    // The wrapper ran. A retry could launch the agent twice; evidence
                    // distinguishes its proven pre-ack exit from an uncertain handoff.
                    return null;
                }
                return null;
            }
            var (exited, code) = status();
            // Checked after seeing the exit: a claimed launch may still report, so keep polling.
            if (exited && code != 0 && !File.Exists(sidecar) && !File.Exists(Path.ChangeExtension(wrapper, ".claim")))
            {
                return code;
            }
            await Task.Delay(100, token);
        }
    }

    OwnedTab? Owned(InteractiveLaunch launch)
    {
        if (_tabs.TryGetValue(launch.AgentName, out var existing) && MayBeLive(existing))
        {
            return existing;
        }
        // The wrapper may write its sidecar after the launch wait expired.
        var sidecar = Path.ChangeExtension(launch.BootstrapPath, ".pid");
        var found = TryReadOwned(sidecar, launch.BootstrapPath);
        if (found is null || !MayBeLive(found)) { return null; }
        _tabs[launch.AgentName] = found;
        Watch(launch.AgentName, found);
        return found;
    }

    public int? ProcessId(InteractiveLaunch launch) => Owned(launch)?.Pid;

    public bool IsAlive(InteractiveLaunch launch) => Owned(launch) is not null;

    public bool IsUnverified(InteractiveLaunch launch) =>
        Owned(launch) is { } tab && TryIdentity(tab.Pid) is null && PidAlive(tab.Pid);

    public string? StartFailure(InteractiveLaunch launch)
    {
        var error = Path.ChangeExtension(launch.BootstrapPath, ".start-error");
        try
        {
            var file = new FileInfo(error);
            if (file.Exists && file.LinkTarget is null && file.Length <= 4096)
            {
                return "interactive agent could not start: " + File.ReadAllText(error).Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    public bool WrapperExited(InteractiveLaunch launch) =>
        TryReadOwned(Path.ChangeExtension(launch.BootstrapPath, ".pid"), launch.BootstrapPath) is { } tab
        && !MayBeLive(tab);

    public void StopOwned(InteractiveLaunch launch)
    {
        var tab = Owned(launch) ?? TryReadOwned(Path.ChangeExtension(launch.BootstrapPath, ".pid"), launch.BootstrapPath);
        if (tab is null)
        {
            return;
        }

        // Proof that the descendants ended is read from the job, so it is opened while the wrapper still holds it.
        var job = _jobs.GetValueOrDefault(tab.Wrapper);
        if (OperatingSystem.IsWindows() && MayBeLive(tab) && File.Exists(Path.ChangeExtension(tab.Wrapper, ".agent")))
        {
            if (job == 0 && (job = WindowsRunJobs.Open(JobName(launch.AgentName))) != 0) { _jobs[tab.Wrapper] = job; }
            if (job == 0 || WindowsRunJobs.Pids(job) is null)
            {
                throw new InvalidOperationException($"the Job Object of agent {launch.AgentName} cannot be read; retaining terminal ownership");
            }
        }

        if (!StopOwned(tab, job))
        {
            throw new InvalidOperationException($"PID {tab.Pid} is still live; retaining terminal ownership");
        }
        _tabs.TryRemove(launch.AgentName, out _);
        _watched.TryRemove(tab.Wrapper, out _);
        if (_jobs.TryRemove(tab.Wrapper, out var held)) { WindowsRunJobs.Close(held); }
    }

    internal static string JobName(string agentName) => @"Local\atf-" + agentName;

    /// <summary>Holds the job of a reported agent and ends what is left in it when the wrapper ends, as on a closed tab.</summary>
    void Watch(string agentName, OwnedTab tab)
    {
        if (!OperatingSystem.IsWindows() || !_watched.TryAdd(tab.Wrapper, true)) { return; }
        _ = Task.Run(async () =>
        {
            var reported = Path.ChangeExtension(tab.Wrapper, ".agent");
            while (MayBeLive(tab) && !File.Exists(reported)) { await Task.Delay(100); }
            if (!MayBeLive(tab)) { return; }
            var job = WindowsRunJobs.Open(JobName(agentName));
            if (job == 0)
            {
                // A live agent that ATF could not stop with proof must not keep running.
                if (TryReadOwned(reported, tab.Wrapper) is { } agent && TryIdentity(agent.Pid) == agent.Created) { KillIfSame(tab.Pid, tab.Created); }
                return;
            }
            if (!_jobs.TryAdd(tab.Wrapper, job)) { WindowsRunJobs.Close(job); }
            while (MayBeLive(tab)) { await Task.Delay(500); }
            if (_jobs.TryGetValue(tab.Wrapper, out var held)) { WindowsRunJobs.Terminate(held); }
        });
    }

    static bool StopOwned(OwnedTab tab, nint job)
    {
        if (TryIdentity(tab.Pid) == tab.Created)
        {
            // Ending the recorded agent lets the wrapper close its kill-on-close job
            // (taking descendants down) and exit 0, which closes its tab. Killing the
            // wrapper is the fallback; its job handle closes with it.
            if (TryReadOwned(Path.ChangeExtension(tab.Wrapper, ".agent"), tab.Wrapper) is { } agent)
            {
                KillIfSame(agent.Pid, agent.Created);
                WaitForExit(tab);
            }
            if (TryIdentity(tab.Pid) == tab.Created)
            {
                KillIfSame(tab.Pid, tab.Created);
                WaitForExit(tab);
            }
        }
        if (MayBeLive(tab))
        {
            // Preserve the sidecar so the next daemon can retry owned cleanup.
            return false;
        }
        if (job != 0) { EndJob(job); }
        try { File.Delete(tab.Sidecar); } catch (IOException) { }
        try { File.Delete(tab.Wrapper); } catch (IOException) { }
        try { File.Delete(Path.ChangeExtension(tab.Wrapper, ".prompt.txt")); } catch (IOException) { }
        try { File.Delete(Path.ChangeExtension(tab.Wrapper, ".job")); } catch (IOException) { }
        try { File.Delete(Path.ChangeExtension(tab.Wrapper, ".agent")); } catch (IOException) { }
        try { File.Delete(Path.ChangeExtension(tab.Wrapper, ".claim")); } catch (IOException) { }
        try { File.Delete(Path.ChangeExtension(tab.Wrapper, ".hook.ps1")); } catch (IOException) { }
        try { File.Delete(Path.ChangeExtension(tab.Wrapper, ".hook.cmd")); } catch (IOException) { }
        try { File.Delete(Path.ChangeExtension(tab.Wrapper, ".start-error")); } catch (IOException) { }
        try { File.Delete(Path.ChangeExtension(tab.Wrapper, ".session")); } catch (IOException) { }
        return true;
    }

    static void EndJob(nint job)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (true)
        {
            WindowsRunJobs.Terminate(job);
            var pids = WindowsRunJobs.Pids(job) ?? throw new InvalidOperationException("the Job Object of the agent cannot be read");
            if (pids.Count == 0) { return; }
            if (Stopwatch.GetTimestamp() >= deadline)
            {
                throw new AgentProcessSurvivedException([.. pids.Select(pid => $"{ProcessName(pid)} (PID {pid})")]);
            }
            Thread.Sleep(50);
        }
    }

    static string ProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return "unknown"; }
    }

    public bool ProvenGone(InteractiveLaunch launch) => WrapperExited(launch);

    public void Busy(InteractiveLaunch launch)
    {
        try { File.Delete(Path.ChangeExtension(launch.BootstrapPath, ".session")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Retained(InteractiveLaunch launch, string sessionId)
    {
        // Best effort: without the record a restarted daemon only loses the ability to reuse this agent.
        try
        {
            using var file = new FileStream(Path.ChangeExtension(launch.BootstrapPath, ".session"), PrivateFiles.Options(FileMode.Create, FileAccess.Write));
            file.Write(Encoding.UTF8.GetBytes(launch.Kind + "\n" + sessionId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Idle agents of <paramref name="kind"/> whose wrapper still runs from before a daemon restart, by native session.
    /// Ownership is the wrapper's PID and creation time, which a restarted daemon re-proves the same way.
    /// </summary>
    internal static IEnumerable<(string SessionId, InteractiveLaunch Launch)> Survivors(string stateRoot, InteractiveAgentKind kind)
    {
        var directory = Path.Combine(stateRoot, "wt");
        if (!Directory.Exists(directory)) { yield break; }
        foreach (var path in Directory.EnumerateFiles(directory, "*.launch.session"))
        {
            string[] fields;
            try
            {
                var file = new FileInfo(path);
                if (file.LinkTarget is not null || file.Length > 512) { continue; }
                fields = File.ReadAllText(path).Split('\n');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            var wrapper = Path.ChangeExtension(path, ".ps1");
            if (fields is not [var recordedKind, { Length: > 0 } sessionId] || recordedKind != kind.ToString()
                || TryReadOwned(Path.ChangeExtension(path, ".pid"), wrapper) is not { } tab || !MayBeLive(tab))
            {
                continue;
            }
            var agentName = Path.GetFileName(path)[..^".launch.session".Length];
            yield return (sessionId, new InteractiveLaunch(kind, agentName, stateRoot, sessionId, null, wrapper));
        }
    }

    internal static byte[] WrapperBytes(InteractiveLaunch launch, string prompt, string sidecar, string? codexHome = null)
    {
        var args = AgentArguments(launch, prompt);
        var shim = args[0].EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
        var shimCommand = shim ? "& " + Quote(args[0]) + " "
            + string.Join(' ', args.Skip(1).Select(WindowsCliLaunch.ShimArgument).Select(Quote)) : null;
        var executable = shim ? "powershell.exe" : args[0];
        var arguments = shim ? "-NoProfile -EncodedCommand "
            + Convert.ToBase64String(Encoding.Unicode.GetBytes(shimCommand!)) : CommandLine(args.Skip(1));
        var identityNames = string.Join(',', LaunchEnvironment.IdentityNames.Select(Quote));
        var identityPrefixes = string.Join(" -or ", LaunchEnvironment.IdentityPrefixes.Select(prefix =>
            "$_.Name.StartsWith(" + Quote(prefix) + ", [System.StringComparison]::OrdinalIgnoreCase)"));
        var lines = new List<string>
        {
            "$ErrorActionPreference = 'Stop'",
            // A tab attached to an existing WT window inherits that window's environment.
            // Remove the caller's agent/session identity before starting a child agent.
            "Get-ChildItem Env: | Where-Object { $_.Name -in @(" + identityNames + ") -or " + identityPrefixes
                + " } | ForEach-Object { Remove-Item -LiteralPath ('Env:' + $_.Name) }",
            "Set-Location -LiteralPath " + Quote(launch.WorkingDirectory),
            // One wrapper owns a launch: a second copy (late tab or fallback console) leaves quietly.
            "try { [System.IO.File]::Open(" + Quote(Path.ChangeExtension(sidecar, ".claim")) + ", [System.IO.FileMode]::CreateNew).Dispose() } catch { exit 0 }",
            "($PID.ToString() + '|' + (Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks) | Out-File -FilePath " + Quote(sidecar) + " -Encoding ascii",
            // Windows PowerShell 5.1 does not escape embedded double quotes when it
            // passes arguments to a native program, which splits or rewrites the
            // prompt. Start the agent with a pre-built command line instead.
            "$start = New-Object System.Diagnostics.ProcessStartInfo",
            "$start.FileName = " + Quote(executable),
            "$start.Arguments = " + Quote(arguments),
            "$start.WorkingDirectory = " + Quote(launch.WorkingDirectory),
            "$start.UseShellExecute = $false",
            // The wrapper owns this handle. Closing the tab or stopping the
            // recorded agent kills its descendants without daemon ownership.
            WindowsAgentJobScript.Replace("__AGENT_SIDECAR__", Quote(Path.ChangeExtension(sidecar, ".agent")), StringComparison.Ordinal)
                .Replace("__JOB_NAME__", Quote(JobName(launch.AgentName)), StringComparison.Ordinal)
                .Replace("__START_ERROR__", Quote(Path.ChangeExtension(sidecar, ".start-error")), StringComparison.Ordinal),
            "exit 0"
        };
        if (launch.LongPaths)
        {
            // Same rule as GitLongPaths.Apply: keep an existing value, and the entry is the last one.
            const string variable = "$env:" + GitLongPaths.Variable;
            lines.Insert(lines.FindIndex(line => line.StartsWith("Set-Location ", StringComparison.Ordinal)) + 1,
                $"if (-not \"{variable}\".EndsWith({Quote(GitLongPaths.Entry)})) {{ {variable} = (\"{variable} \" + {Quote(GitLongPaths.Entry)}).Trim() }}");
        }
        if (Jobs.UnattendedGit.Requested(launch.GitOptions))
        {
            var after = lines.FindIndex(line => line.StartsWith("Set-Location ", StringComparison.Ordinal)) + 1;
            lines.InsertRange(after, Jobs.UnattendedGit.Variables.Select(v => "$env:" + v.Name + " = " + Quote(v.Value)));
        }
        if (launch.Sandbox is not null)
        {
            lines.Insert(2, SandboxEnvironment.PowerShellPrologue());
        }
        if (InteractiveAgentCommand.WorkspaceTrustEnvironment(launch.Kind) is { } trust)
        {
            lines.Insert(2, "$env:" + trust.Name + " = " + Quote(trust.Value));
        }
        if (launch.Kind == InteractiveAgentKind.Codex)
        {
            var home = codexHome ?? CodexPaths.LaunchHome(Environment.GetEnvironmentVariable, Environment.CurrentDirectory);
            lines.Insert(2, home is null ? "Remove-Item Env:CODEX_HOME -ErrorAction SilentlyContinue"
                : "$env:CODEX_HOME = " + Quote(home));
        }
        if (launch.Kind == InteractiveAgentKind.Pi && InteractiveAgentCommand.ManagedConfigPath(launch) is { } config && File.Exists(config))
        {
            lines.Insert(2, "$env:PI_MCP_CONFIG_MODE = 'exclusive'");
        }
        // PowerShell 5.1 needs a UTF-8 BOM. Joining lines explicitly preserves
        // literal newlines within a quoted prompt (no text-mode LF conversion).
        return [.. new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetPreamble()
            .Concat(Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n"))];
    }

    const string WindowsAgentJobScript = """
        $source = @'
        using System;
        using System.Runtime.InteropServices;
        public static class AtfAgentJob {
            [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
            public static extern IntPtr CreateJobObject(IntPtr attributes, string name);
            [DllImport("kernel32.dll", SetLastError=true)]
            public static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
            [DllImport("kernel32.dll", SetLastError=true)]
            public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
            [DllImport("kernel32.dll", SetLastError=true)]
            public static extern bool CloseHandle(IntPtr handle);
        }
        '@
        $native = Add-Type -TypeDefinition $source -PassThru
        $job = $native::CreateJobObject([IntPtr]::Zero, __JOB_NAME__)
        if ($job -eq [IntPtr]::Zero) { throw 'agent job creation failed' }
        try {
            $size = if ([IntPtr]::Size -eq 8) { 144 } else { 112 }
            $limits = New-Object byte[] $size
            [BitConverter]::GetBytes([uint32]0x2000).CopyTo($limits, 16)
            $memory = [Runtime.InteropServices.Marshal]::AllocHGlobal($size)
            try {
                [Runtime.InteropServices.Marshal]::Copy($limits, 0, $memory, $size)
                if (-not $native::SetInformationJobObject($job, 9, $memory, [uint32]$size)) {
                    throw 'agent job limits failed'
                }
            } finally { [Runtime.InteropServices.Marshal]::FreeHGlobal($memory) }
            # A recorded start error proves the agent never ran. WT's default
            # close-on-graceful-exit policy closes the failed tab.
            try { $agent = [System.Diagnostics.Process]::Start($start) } catch {
                [System.IO.File]::WriteAllText(__START_ERROR__, $_.Exception.GetBaseException().Message)
                exit 0
            }
            if (-not $native::AssignProcessToJobObject($job, $agent.Handle) -and -not $agent.HasExited) {
                $agent.Kill()
                throw 'agent job assignment failed'
            }
            try {
                ($agent.Id.ToString() + '|' + $agent.StartTime.ToUniversalTime().Ticks) | Out-File -FilePath __AGENT_SIDECAR__ -Encoding ascii
            } catch { }
            $agent.WaitForExit()
        } finally { [void]$native::CloseHandle($job) }
        """;

    internal static IReadOnlyList<string> AgentArguments(InteractiveLaunch launch, string prompt) =>
        AgentArguments(launch, prompt, OperatingSystem.IsWindows());

    internal static IReadOnlyList<string> AgentArguments(InteractiveLaunch launch, string prompt, bool windowsCommandLine)
    {
        var executable = launch.Kind switch
        {
            InteractiveAgentKind.Claude => [WindowsAgentBinary("claude")],
            InteractiveAgentKind.Codex => [WindowsAgentBinary("codex")],
            InteractiveAgentKind.Pi => WindowsPiLauncher(),
            _ => throw new ArgumentOutOfRangeException(nameof(launch)),
        };
        var args = new List<string>(executable);
        EnsureInteractiveCodexNative(launch.Kind, args[0]);
        args.AddRange(InteractiveAgentCommand.ManagedArguments(launch, piShortApprove: true));
        if (launch.Kind == InteractiveAgentKind.Codex && OperatingSystem.IsWindows())
        {
            // Hooks only feed the Windows tab state marker; elsewhere they would replace user hooks.
            // Keep them before a trailing `resume <id>` subcommand.
            args.InsertRange(launch.ResumeSessionId is null ? args.Count : args.Count - 2, CodexHookArguments(HookLauncher(launch)));
        }
        if (launch.Kind == InteractiveAgentKind.Claude)
        {
            args.Add("--");
        }
        var command = args[0];
        if (command.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            args.Add(ShimPrompt(launch.Kind, Path.ChangeExtension(launch.BootstrapPath, ".prompt.txt"), prompt));
            WindowsCliLaunch.EnsureCmdSafe(args);
            return args;
        }
        args.Add(launch.Kind == InteractiveAgentKind.Pi && prompt.Length > 0 && prompt[0] is '@' or '/' or '-'
            || launch.Kind == InteractiveAgentKind.Codex && prompt.StartsWith('-', StringComparison.Ordinal)
            ? "\n" + prompt : prompt);
        if (windowsCommandLine && CommandLine(args).Length > MaxWindowsCommandLineChars)
        {
            // CreateProcess caps the whole command line at 32 Ki chars; hand a long prompt over in its private file.
            args[^1] = ShimPrompt(launch.Kind, Path.ChangeExtension(launch.BootstrapPath, ".prompt.txt"), prompt);
        }
        return args;
    }

    internal const int MaxWindowsCommandLineChars = 32_000;

    internal static void EnsureInteractiveCodexNative(InteractiveAgentKind kind, string binary)
    {
        if (kind == InteractiveAgentKind.Codex && binary.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            throw new BackendNotStartedException("interactive Codex requires native codex.exe; install the native Codex CLI instead of the .cmd shim");
        }
    }

    internal static void ValidateWindowsAgentBinary(string binary)
    {
        try
        {
            using var stream = File.OpenRead(binary);
            if (binary.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && stream.Length > 0) { return; }
            if (!binary.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new BackendNotStartedException($"agent launcher is not an executable or command script: {binary}");
            }
            using var pe = new PEReader(stream);
            if (pe.PEHeaders.PEHeader is null ||
                !pe.PEHeaders.CoffHeader.Characteristics.HasFlag(Characteristics.ExecutableImage))
            {
                throw new BadImageFormatException("missing executable PE header");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            throw new BackendNotStartedException($"agent launcher is missing or invalid: {binary}", ex);
        }
    }

    static string Quote(string value) => PowerShellText.Quote(value);

    /// <summary>Joins arguments so CommandLineToArgvW and the MSVC runtime split them back unchanged.</summary>
    internal static string CommandLine(IEnumerable<string> args) => string.Join(' ', args.Select(arg =>
    {
        if (arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '\n' or '\r' or '\v' or '"'))
        {
            return arg;
        }

        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            // Backslashes are literal unless they precede a quote.
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }));

    /// <summary>Points the agent at the prompt file. Pi inlines @file content; others need the correlation marker inline to bind the turn.</summary>
    internal static string ShimPrompt(InteractiveAgentKind kind, string path, string prompt = "")
    {
        if (kind == InteractiveAgentKind.Pi) { return "@" + path; }
        var marker = prompt.LastIndexOf(InteractiveStartup.TrailerStart, StringComparison.Ordinal);
        return InteractiveStartup.ShimSentence + path + (marker < 0 ? "" : " " + prompt[marker..].TrimEnd());
    }

    internal static IReadOnlyList<string> CodexHookArguments(string launcher)
    {
        if (launcher.Contains('\''))
        {
            throw new BackendNotStartedException("Codex hook path contains an unsupported quote");
        }
        var args = new List<string>();
        foreach (var evt in new[] { "SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "Stop" })
        {
            args.Add("-c");
            args.Add($"hooks.{evt}=[{{hooks=[{{type='command',command='true',commandWindows='{launcher}'}}]}}]");
        }
        args.Add("--dangerously-bypass-hook-trust");
        return args;
    }

    static string HookScript(InteractiveLaunch launch) => Path.ChangeExtension(launch.BootstrapPath, ".hook.ps1");
    static string HookLauncher(InteractiveLaunch launch) => Path.ChangeExtension(launch.BootstrapPath, ".hook.cmd");

    static string CodexHookLauncher(InteractiveLaunch launch) => "@echo off\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File \""
        + HookScript(launch) + "\"\r\nexit /b %errorlevel%\r\n";

    static string CodexHookScript(InteractiveLaunch launch)
    {
        var marker = Path.ChangeExtension(launch.BootstrapPath, ".state.json");
        return "$ErrorActionPreference = 'Stop'\r\n"
            + "$eventJson = [Console]::In.ReadToEnd() | ConvertFrom-Json\r\n"
            + "$state = if ($eventJson.hook_event_name -eq 'Stop') { 'waiting' } else { 'running' }\r\n"
            + "$record = @{ state = $state; event = $eventJson.hook_event_name; ts = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() / 1000.0 } | ConvertTo-Json -Compress\r\n"
            + "$target = " + Quote(marker) + "\r\n"
            + "$temporary = $target + '.' + $PID + '.tmp'\r\n"
            + "$record | Set-Content -LiteralPath $temporary -Encoding UTF8\r\n"
            + "Move-Item -LiteralPath $temporary -Destination $target -Force\r\n";
    }


    internal static string WindowsAgentBinary(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            return name;
        }

        if (FindExecutable(name + ".exe") is { } direct)
        {
            return direct;
        }

        var shim = FindExecutable(name + ".cmd")
            ?? throw new BackendNotStartedException($"{name} is unavailable");

        var root = Path.GetDirectoryName(shim)!;
        if (name == "claude")
        {
            var native = Path.Combine(root, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
            if (File.Exists(native))
            {
                return native;
            }
        }
        if (name == "codex")
        {
            var (arch, triple) = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => ("x64", "x86_64-pc-windows-msvc"),
                Architecture.Arm64 => ("arm64", "aarch64-pc-windows-msvc"),
                _ => ("", "")
            };
            if (arch.Length > 0)
            {
                var package = Path.Combine(root, "node_modules", "@openai", "codex");
                var platform = "codex-win32-" + arch;
                foreach (var basePath in new[] { Path.Combine(package, "node_modules", "@openai", platform),
                    Path.Combine(root, "node_modules", "@openai", platform), package })
                {
                    foreach (var subdir in new[] { "bin", "codex" })
                    {
                        var native = Path.Combine(basePath, "vendor", triple, subdir, "codex.exe");
                        if (File.Exists(native))
                        {
                            return native;
                        }
                    }
                }
            }
        }
        return shim;
    }

    internal static IReadOnlyList<string> WindowsPiLauncher()
    {
        if (!OperatingSystem.IsWindows())
        {
            return ["pi"];
        }

        if (FindExecutable("pi.exe") is { } direct)
        {
            return [direct];
        }

        if (FindExecutable("pi.cmd") is { } shim)
        {
            var entry = Path.Combine(Path.GetDirectoryName(shim)!, "node_modules", "@earendil-works", "pi-coding-agent", "dist", "cli.js");
            if (File.Exists(entry) && FindExecutable("node.exe") is { } node)
            {
                return [node, entry];
            }
            return [shim];
        }
        throw new BackendNotStartedException("native Pi launcher is unavailable");
    }

    internal static OwnedTab? TryReadOwned(string path, string wrapper)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget is not null || file.Length > 128)
            {
                return null;
            }
            var parts = File.ReadAllText(path).Trim().Split('|');
            return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
                && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks > 0 && ticks <= DateTime.MaxValue.Ticks
                ? new OwnedTab(pid, new DateTime(ticks, DateTimeKind.Utc), wrapper, path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static DateTime? TryIdentity(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    static bool MayBeLive(OwnedTab tab)
    {
        var current = TryIdentity(tab.Pid);
        return current == tab.Created || (current is null && PidAlive(tab.Pid));
    }

    static bool PidAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; } // Access denied leaves identity unverified.
        catch (InvalidOperationException) { return true; }
    }

    static void WaitForExit(OwnedTab tab)
    {
        // A killed process can linger briefly with an unreadable start time (a Unix zombie until reaped).
        for (var i = 0; i < 50 && MayBeLive(tab); i++)
        {
            Thread.Sleep(100);
        }
    }

    // Terminates only this process (never a tree), and only while its start time still matches.
    static void KillIfSame(int pid, DateTime created)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var started = process.StartTime.ToUniversalTime();
            if (started == created)
            {
                process.Kill();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    static string? FindExecutable(string name)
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

    internal sealed record OwnedTab(int Pid, DateTime Created, string Wrapper, string Sidecar);
}
