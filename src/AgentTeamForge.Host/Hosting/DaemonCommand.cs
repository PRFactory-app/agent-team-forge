using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.External;
using AgentTeamForge.Business.Features.Processes;
using AgentTeamForge.Business.Features.Recovery;
using AgentTeamForge.Business.Features.Wake;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Features.External;
using AgentTeamForge.DAL.Features.Wake;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.Drain;
using AgentTeamForge.Host.Features.FakeBackend;
using AgentTeamForge.Host.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Host.Features.Setup;
using AgentTeamForge.Host.Features.WebConsole;
using AgentTeamForge.Host.Transport;

namespace AgentTeamForge.Host.Hosting;

/// <summary>
/// Daemon composition and lifetime. Order: private dir → kernel lock → DB
/// (schema check) → startup recovery → bind socket → serve + dispatch.
/// Only this role composes DAL.
/// </summary>
public static class DaemonCommand
{
    public static async Task<int> RunAsync(StateDirectory state, string? crashAt, string? failAt)
    {
        if (!OperatingSystem.IsWindows())
        {
            // The old shell launcher set this before exec; keep private defaults for
            // daemon-created files even when the invoking client has a loose umask.
            _ = Native.umask(0x3F); // 077
        }
        // A starter that names the log gives this daemon either that same file as stderr (POSIX lazy start)
        // or no stderr at all (Windows), so the line is written to the log only, never twice.
        var starterLog = Environment.GetEnvironmentVariable("ATF_DAEMON_LOG");
        var log = AppendOnlyFile.Open(starterLog ?? Path.Combine(state.Path, "daemon.log"));
        Console.SetError(new DaemonLogWriter(starterLog is null ? Console.Error : null, log));
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) => Log($"fatal: unhandled exception: {eventArgs.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, eventArgs) => Log($"error: unobserved task exception: {eventArgs.Exception}");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Log($"process exit code={Environment.ExitCode}");
        Log($"starting pid={Environment.ProcessId}");
        if (RealtimeLimit.CheckAndRaise() is { } rttimeWarning) { Log("warning: " + rttimeWarning); }
        var profile = ProfileFile.Load(state);
        var launchMode = SetupCommand.ConfiguredMode(state);
        if (launchMode is "herdr" or "terminal" or "wt" && !profile.RealAgents)
        {
            Log($"error: {launchMode} mode requires an agents profile");
            return 78;
        }
        if (launchMode == "wt" && !OperatingSystem.IsWindows() || launchMode == "terminal" && !OperatingSystem.IsMacOS()
            || launchMode == "herdr" && !(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            Log($"error: {launchMode} mode is unavailable on this platform");
            return 64;
        }
        if ((crashAt is not null || failAt is not null) && !profile.TestProfile)
        {
            Log("test controls require an explicit test profile");
            return 64;
        }

        // Retry briefly: a client's momentary liveness probe must not make a starting daemon give up.
        var daemonLock = DaemonLock.TryAcquire(state.LockFile);
        for (var attempt = 0; daemonLock is null && attempt < 20; attempt++)
        {
            await Task.Delay(25);
            daemonLock = DaemonLock.TryAcquire(state.LockFile);
        }
        using var ownedLock = daemonLock;
        if (daemonLock is null)
        {
            // Another live daemon owns the endpoint; touch nothing.
            Log("error: daemon_already_running");
            return 75;
        }

        daemonLock.WriteOwnerPid();
        var skipFirstPrune = TakeSkipFirstPrune(state);

        // Pin a relative CODEX_HOME to this daemon's startup directory before any
        // terminal or transcript reader captures its environment.
        Environment.SetEnvironmentVariable("CODEX_HOME", CodexPaths.LaunchHome(Environment.GetEnvironmentVariable, Environment.CurrentDirectory));

        var limits = profile.Limits;
        var checkpoints = new DurabilityCheckpoints(point =>
        {
            if (point == crashAt)
            {
                Log($"test crash at {point}");
                Process.GetCurrentProcess().Kill();
                // SIGKILL to self can be delivered after kill() returns (macOS kills a
                // multithreaded process asynchronously). Never pass the boundary: a
                // returning checkpoint would commit, respond or launch before death.
                Thread.Sleep(Timeout.Infinite);
            }

            if (point == failAt)
            {
                throw new InjectedFailureException(point);
            }
        });

        if (OpenDatabase(state, limits.BusyTimeout, backup: true) is not { } database) { return 70; }

        var store = new JobStore(database, checkpoints);
        var jobLogs = new JobLogs(state.Path, Log, launchMode is "herdr" or "wt");
        var externalMembers = new ExternalMemberStore(database);
        var prune = new PruneJob(new PruneJobs(database), state.Path, externalMembers);
        var wakeStore = new WakeStore(database);
        void RecoverHerdr()
        {
            if (!Directory.Exists(Path.Combine(state.Path, "herdr")))
            {
                return;
            }
            HerdrOwnedSessions.Recover(state.Path, store.FenceSession, Log);
            HerdrOwnedSessions.SweepStaleBootstraps(state.Path, Log);
        }
        RunProcessSnapshots.Configure(state.Path);
        var quarantined = new RecoverOnStartup(store, () =>
        {
            RecoverHerdr();
            if (OperatingSystem.IsMacOS())
            {
                MacInteractiveBackend.Recover(state.Path, Log);
            }
        }).Execute();
        Log($"recovery: quarantined {quarantined.Count} uncertain attempt(s)");
        RunProcessSnapshots.PruneExited();
        var backendEnv = new Dictionary<string, string>();
        if (profile.TestProfile)
        {
            backendEnv[FakeBackendCommand.BarrierDirVariable] = state.BarrierDir;
        }

        var backends = BackendCatalog.Create(
            new FakeProcessBackend(Environment.ProcessPath!, ["fake-backend"], backendEnv, limits), profile.RealAgents && launchMode is not ("herdr" or "terminal" or "wt"));
        if (profile.RealAgents && launchMode is "herdr" or "terminal" or "wt")
        {
            backends.Register(BackendCatalog.Cursor, () => new HeadlessOnlyBackend(BackendCatalog.Cursor));
            backends.Register(BackendCatalog.Droid, () => new HeadlessOnlyBackend(BackendCatalog.Droid));
            // Antigravity has no pane: it runs headless beside the interactive agents.
            backends.Register(BackendCatalog.Antigravity, () => new AntigravityBackend(ToolExecutable.Resolve("agy")));
        }
        var retentionSettings = new InteractiveRetentionConfiguration(state);
        var interactiveBackends = new List<IInteractiveSessionStop>();
        HerdrTerminal? herdrTerminal = null;
        if (launchMode == "herdr")
        {
            var seed = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value, StringComparer.Ordinal);
            herdrTerminal = new HerdrTerminal(new HerdrTerminalOptions
            {
                Environment = seed,
                SessionEnvironment = OperatingSystem.IsLinux() ? SystemdUser.ReadSessionEnvironment : null,
            });
            HerdrInteractiveBackend Interactive(InteractiveAgentKind kind) => new(herdrTerminal, kind, state.Path, retentionSettings: () => retentionSettings.Current);
            var claude = Interactive(InteractiveAgentKind.Claude);
            var codex = Interactive(InteractiveAgentKind.Codex);
            var pi = Interactive(InteractiveAgentKind.Pi);
            interactiveBackends.AddRange([claude, codex, pi]);
            backends.Register(BackendCatalog.Claude, () => claude);
            backends.Register(BackendCatalog.Codex, () => codex);
            backends.Register(BackendCatalog.Pi, () => pi);
        }
        if (launchMode == "wt")
        {
            var claude = new WtInteractiveBackend(InteractiveAgentKind.Claude, state.Path, retentionSettings: () => retentionSettings.Current);
            var codex = new WtInteractiveBackend(InteractiveAgentKind.Codex, state.Path, retentionSettings: () => retentionSettings.Current);
            var pi = new WtInteractiveBackend(InteractiveAgentKind.Pi, state.Path, retentionSettings: () => retentionSettings.Current);
            interactiveBackends.AddRange([claude, codex, pi]);
            backends.Register(BackendCatalog.Claude, () => claude);
            backends.Register(BackendCatalog.Codex, () => codex);
            backends.Register(BackendCatalog.Pi, () => pi);
        }
        if (launchMode == "terminal")
        {
            var settings = SetupCommand.ConfiguredTerminal(state)!;
            MacInteractiveBackend Interactive(InteractiveAgentKind kind) => new(kind, state.Path,
                settings.TerminalProvider!, settings.KittyAddress, settings.KittyBinary, retentionSettings: () => retentionSettings.Current);
            var claude = Interactive(InteractiveAgentKind.Claude);
            var codex = Interactive(InteractiveAgentKind.Codex);
            var pi = Interactive(InteractiveAgentKind.Pi);
            interactiveBackends.AddRange([claude, codex, pi]);
            backends.Register(BackendCatalog.Claude, () => claude);
            backends.Register(BackendCatalog.Codex, () => codex);
            backends.Register(BackendCatalog.Pi, () => pi);
        }
        Log($"backends: {string.Join(',', backends.Names)}");
        var admission = new AdmissionGate();
        var externalTeam = new ExternalTeam(externalMembers, wakeStore);
        var childContext = new ManagedChildContext(store, externalTeam, state.Path, Environment.ProcessPath!);
        var sandboxSettings = new SandboxConfiguration(state, profile.Sandbox, Log);
        using var dispatcher = new DispatchJob(store, backends, limits, checkpoints, admission, Log, jobLogs, childContext, stateRoot: state.Path)
        {
            SandboxSettings = () => sandboxSettings.Current,
        };
        SandboxedWorktrees.Configure(state.Path);
        SandboxedWorktrees.Restore(store);
        dispatcher.RestoreAfterRestart(store.RestartCandidates());
        var modelDiscovery = new BackendModelDiscovery(Log);
        // Settings and list_backends read the cached catalog; fill it now instead of on the first submit.
        if (profile.RealAgents)
        {
            _ = modelDiscovery.Warm(backends.Names).ContinueWith(_ => Log("model catalog: " + string.Join(' ',
                CatalogBackends.Where(backends.Names.Contains)
                    .Select(name => $"{name}={modelDiscovery.CachedModels(name).Count}"))), TaskScheduler.Default);
        }
        var tierMap = new TierMap(state.Path, modelDiscovery.CachedModels, Log);
        var herdrPlacement = herdrTerminal is null ? null : new HerdrPlacement(state.Path, Log);
        Func<string, string?>? checkHerdrSession = herdrTerminal is null ? null : herdrTerminal.CheckSharedSession;
        // A3: only a headless launch can be sandboxed (ADR 0013), so only then is the sandbox of each installed CLI probed.
        var selfTest = profile.RealAgents && launchMode is null or "headless"
            ? SandboxSelfTest.Run(SandboxSelfTest.Find, SandboxSelfTest.RunProcess) : SandboxSelfTest.None;
        foreach (var line in selfTest.Report()) { Log("sandbox self-test: " + line); }
        var sandboxProbe = selfTest.Probe();
        var contact = new PRFactoryContact();
        var accept = new AcceptJob(store, profile.Bound, limits, profile.TestProfile, admission, backends.Names, modelDiscovery.GetModels, tierMap,
            herdrPlacement, checkHerdrSession, launchMode, profile.SafetyMode, sandboxProbe, stateRoot: state.Path);
        // Remote claims have their own lead identity and cannot borrow the local MCP lead.
        var connectorAccept = new AcceptJob(store, new BoundPrincipal(BoundPrincipal.Connector, "connector", "connector-lead"),
            limits, profile.TestProfile, admission, backends.Names, modelDiscovery.GetModels, tierMap, herdrPlacement, checkHerdrSession, launchMode,
            sandboxProbe: sandboxProbe, stateRoot: state.Path);
        var connectorTeams = new PRFactoryTeamStore(database);
        var connectorSessions = new AgentTeamForge.DAL.Features.Sessions.LeadSessionStore(database);
        var connectorPrincipal = new BoundPrincipal(BoundPrincipal.Connector, "connector", "connector-lead");
        var authorityRows = new PRFactoryAuthorityStore(database);
        var humanWaits = new HumanWaitStore(database);
        var claudeMailbox = new ClaudeWakeMailbox();
        dispatcher.ClaudeBridgeReady = claudeMailbox.HasRecentRelay;
        var leadSessions = new AgentTeamForge.DAL.Features.Sessions.LeadSessionStore(database)
        {
            OwnerLive = owner => LeadOwnerLiveness.IsLive(owner, claudeMailbox),
            BridgeLive = LeadBridgeLiveness.IsLive
        };
        var worktreeCleanup = new WorktreeCleanup(store, backends);
        var interactiveLaunch = launchMode is "herdr" or "terminal" or "wt";
        var connectorWorkspaceStore = new PRFactoryWorkspaceStore(database);
        var workspaceRoot = Path.Combine(state.Path, SandboxLaunch.PRFactoryWorkspaces);
        var connectorPublications = new PRFactoryPublicationStore(database);
        dispatcher.ApprovedMockup = new ApprovedMockupOfJob(authorityRows, connectorTeams, connectorWorkspaceStore).Find;
        dispatcher.CheckoutProblem = new CheckoutProblemOfJob(authorityRows, connectorTeams, connectorWorkspaceStore,
            new PRFactoryRepositorySetStore(database)).Find;
        var connectorHandovers = new PRFactoryHandoverStore(database);
        using var workspaceCleanup = new PhaseWorkspaceCleanup(store, connectorWorkspaceStore, connectorTeams, authorityRows, connectorHandovers,
            connectorPublications, worktreeCleanup, workspaceRoot, (server, id) => PRFactoryUploads.Read(connectorTeams, server, id));
        using var workspacePrune = new PhaseWorkspacePrune(workspaceCleanup);
        var stopAgent = new StopAgent(store, profile.Bound, backends, dispatcher.SettleCompletedInteractive,
            cancelRunning: dispatcher.CancelRunning, executionStopped: dispatcher.ExecutionStopped);
        var stopIdleAgents = new StopIdleAgents(store, profile.Bound, backends, stopAgent);
        var endpoint = new JobsEndpoint(accept, new GetJob(store, profile.Bound, interactiveLaunch), new FollowUpJob(store, profile.Bound, accept, dispatcher.InterruptRunning, reconcileIdleInteractive: dispatcher.ReconcileIdleInteractive, hasIdleInteractive: dispatcher.HasIdleInteractive, settleCompletedInteractive: dispatcher.SettleCompletedInteractive),
            new ListJobs(store, profile.Bound, jobLogs, interactiveLaunch),
            new StopJob(store, profile.Bound, dispatcher.CancelRunning, dispatcher.CloseUnclaimedFollowUp, dispatcher.StopReconciled, dispatcher.ForgetReconciledOwnership, dispatcher.InterruptRunning, dispatcher.ReleaseNative, dispatcher.Signal), checkpoints, dispatcher.Signal, wakeStore, prune, jobLogs, store,
            leadSessions, externalTeam, stopAgent, backends.Names, tierMap, modelDiscovery, herdrPlacement, claudeMailbox, launchMode,
            (token, _, _) => PRFactoryInteraction.RequestFromManagedChild(externalTeam.ManagedChildName(token)),
            externalMembers, new GetJob(store, connectorPrincipal), dispatcher.TakeNativeClaude,
            new RemoveWorktree(store, profile.Bound, worktreeCleanup), worktreeCleanup,
            (backend, session, _) =>
            {
                if (backend is null || session is null
                    || backends.Resolve(backend) is not IInteractiveSessionStop interactive) { return null; }
                return interactive.HasLiveSession(session);
            }, retentionSettings, dispatcher.ReleaseNativeTurn, new AgentTeamForge.Business.Features.Usage.SessionTokenUsage(),
            stopIdleAgents, new ArchiveJobs(store, profile.Bound), sandboxSettings,
            // Settings are read on each request, so connect and disconnect take effect at once.
            () =>
            {
                var settings = PRFactoryConnection.LoadSettings(state);
                return PRFactoryConnection.FenceLines(connectorTeams, settings?.Url,
                    settings is null ? null : PRFactoryConnection.ReadToken(state, settings.Url));
            }, workspacePrune, () => contact.Read(PRFactoryConnection.SettingsVersion(state)));

        var credential = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(StateDirectory.ReadPrivateFile(state.CredentialFile)).Trim());
        // The socket serves before dispatch resolves restart candidates; a request must not
        // observe a quarantined job that recovery is about to fail or reattach.
        IpcResponse Handle(IpcRequest request)
        {
            dispatcher.RestartResolved.Wait();
            return endpoint.Handle(request);
        }
        using var server = new IpcServer(state.Socket, credential, profile.Bound, limits, Handle, Log, endpoint.AfterReply,
            request => request.Op is IpcProtocol.JobSubmit or IpcProtocol.JobFollowUp or IpcProtocol.JobStop or IpcProtocol.JobRelease ? dispatcher.PauseClaims() : null);

        using var lifetime = new CancellationTokenSource();
        using var sigterm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; Log("stopping: SIGTERM"); lifetime.Cancel(); });
        // Uncaught SIGHUP/SIGUSR1/SIGUSR2/SIGALRM kill a detached daemon silently; log and ignore them (raw numbers, Linux only).
        PosixSignalRegistration? Ignore(PosixSignal signal, string name) => OperatingSystem.IsWindows() ? null
            : PosixSignalRegistration.Create(signal, context => { context.Cancel = true; Log($"received {name}; ignored"); });
        using var sighup = Ignore(PosixSignal.SIGHUP, "SIGHUP");
        using var sigusr1 = !OperatingSystem.IsLinux() ? null : Ignore((PosixSignal)10, "SIGUSR1");
        using var sigusr2 = !OperatingSystem.IsLinux() ? null : Ignore((PosixSignal)12, "SIGUSR2");
        using var sigalrm = !OperatingSystem.IsLinux() ? null : Ignore((PosixSignal)14, "SIGALRM");
        using var sigint = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; Log("stopping: SIGINT"); lifetime.Cancel(); });

        using var listener = OperatingSystem.IsWindows() ? null : server.Bind();
        var serving = OperatingSystem.IsWindows() ? server.ServeWindowsAsync(lifetime.Token) : server.ServeAsync(listener!, lifetime.Token);
        WebConsoleServer? webConsole = null;
        // Test daemons must never take the operator's console port.
        var webPort = profile.TestProfile && SetupCommand.ConfiguredMode(state) is null ? 0 : SetupCommand.ConfiguredWebPort(state);
        try
        {
            WebConsoleToken.Ensure(state);
            var webClient = new IpcClient(state, limits, TimeSpan.FromSeconds(15));
            webConsole = await WebConsoleServer.StartAsync(webPort, () => WebConsoleToken.Read(state), webClient.SendAsync);
            Log($"web console listening on {webConsole.Url}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log($"web console unavailable on 127.0.0.1:{webPort}: {ex.GetType().Name}: {ex.Message}");
        }
        Log($"ready pid={Environment.ProcessId}");
        // Recovery may have queued connector turns before the first heartbeat. Install a
        // fail-closed gate before starting dispatch; ordinary jobs remain independent.
        dispatcher.LaunchGate = id => store.GetJob(id)?.Principal != connectorPrincipal.Principal;
        var dispatching = dispatcher.RunAsync(lifetime.Token);
        var waking = new WakeCoordinator(wakeStore, new NativeWakePoster(state.Path, claudeMailbox), Log,
            pendingNativeInterrupt: store.HasPendingNativeInterruptForWake).RunAsync(lifetime.Token);
        var restoreSweep = herdrTerminal is null ? Task.CompletedTask : RunRestoreSweepAsync(herdrTerminal, state.Path, lifetime.Token);
        var pruning = profile.AutoPrune ? RunPruneAsync(prune, worktreeCleanup, workspacePrune, profile.PruneOlderThanDays, skipFirstPrune, lifetime.Token) : Task.CompletedTask;
        var connectorStop = new StopJob(store, connectorPrincipal,
            dispatcher.CancelRunning, dispatcher.CloseUnclaimedFollowUp, dispatcher.StopReconciled, dispatcher.ForgetReconciledOwnership,
            releaseNative: dispatcher.ReleaseNative, interruptRunning: dispatcher.InterruptRunning, signal: dispatcher.Signal,
            interruptOnlyRunning: true);
        var connectorStopAgent = new StopAgent(store, connectorPrincipal, backends, dispatcher.SettleCompletedInteractive,
            cancelRunning: dispatcher.CancelRunning, executionStopped: dispatcher.ExecutionStopped);
        // The daemon is the sole writer of team workspaces; the singleton serializes Git mutations.
        using var teamWorkspaces = new TeamWorkspace(connectorWorkspaceStore);
        var connectorWorkspaces = new PRFactoryWorkspace(teamWorkspaces);
        var connectorRepositorySets = new PRFactoryRepositorySet(new PRFactoryRepositorySetStore(database),
            connectorWorkspaces, connectorWorkspaceStore, connectorHandovers);
        // One long-lived authority per connected server; ticks construct the adapter afresh.
        PRFactoryAuthority? authority = null;
        var accounts = new AccountAdmission(new AccountWindowStore(database));
        MachineDrain? drain = null;
        using var drainOwner = new Disposer(() => drain?.Dispose());
        dispatcher.LaunchGate = jobId =>
        {
            // A handover starts no turn of any job.
            if (drain?.Active == true) { return false; }
            if (store.GetJob(jobId) is not { } job || job.Principal != connectorPrincipal.Principal) { return true; }
            // An exhausted account blocks only its own backend's connector turns; others keep claiming.
            if (!accounts.CanStart(job.Backend, PRFactoryWorkItems.DefaultAccount, DateTimeOffset.UtcNow)) { return false; }
            // Connector turns launch only under fresh server confirmation; unmapped ones wait for their mapping.
            var owner = authorityRows.OwnerOf(jobId);
            var current = authority;
            return owner is { } o && current is not null && o.Server == current.Server && current.MayLaunch(o.WorkItemId);
        };
        dispatcher.AgentErrorObserved = (job, code, details) =>
        {
            if (job.Principal != connectorPrincipal.Principal) { return; }
            PRFactoryWorkItems.RecordLimit(accounts, connectorTeams, authorityRows.OwnerOf(job.JobId), job, code, details, Log);
        };
        var connectorFollowUp = new FollowUpJob(store, connectorPrincipal, connectorAccept, dispatcher.InterruptRunning,
            reconcileIdleInteractive: dispatcher.ReconcileIdleInteractive);
        var connectorInteraction = new PRFactoryInteraction(humanWaits, connectorTeams, store, connectorFollowUp.Execute, externalTeam);
        PRFactoryAuthority AuthorityFor(string url)
        {
            lock (connectorPrincipal)
            {
                if (authority?.Server != url)
                {
                    authority?.Dispose();
                    authority = new PRFactoryAuthority(url, authorityRows, connectorTeams,
                        connectorStopAgent.CancelAndClose, externalTeam.RevokeMember, dispatcher.ExecutionStopped);
                }
                return authority;
            }
        }
        PRFactoryWorkItems AdapterFor(PRFactoryClient client, PRFactorySettings settings) =>
            new(settings.Url, settings.Repositories, connectorTeams, client,
                connectorAccept.Execute, store.GetJob, dispatcher.Signal,
                cwd => connectorSessions.Start(cwd, "prfactory:" + settings.Url).SessionId, Log, externalTeam,
                connectorStop.Execute,
                connectorFollowUp.Execute, jobLogs, AuthorityFor(settings.Url), connectorWorkspaces, workspaceRoot, accounts,
                publications: connectorPublications, interaction: connectorInteraction, humanWaits: humanWaits,
                allowRepoLess: settings.TenantWideToken && settings.RepoLess,
                handovers: connectorHandovers, repositorySets: connectorRepositorySets,
                reconcileIdleInteractive: dispatcher.ReconcileIdleInteractive,
                onLimit: limit => PRFactoryConnection.PublishLimit(state, limit),
                hasAccepted: connectorAccept.HasAccepted,
                sessionUsage: job => job.SessionId is null ? null : AgentTeamForge.Business.Features.Usage.SessionTokenUsage.ReadFinal(job.Backend, job.SessionId, null, job.Cwd),
                sandboxDowngrade: backend => connectorAccept.SandboxDowngrade(backend, null),
                cancelAndClose: connectorStopAgent.CancelAndClose,
                interruptJob: id => connectorStop.Execute(id, interrupt: true), interruptBlock: dispatcher.InterruptBlock,
                pullRequests: new PRFactoryPullRequests(settings.Url, settings.Repositories, settings.GitHubUser, client,
                    connectorPublications, Log),
                intakeOff: () => PRFactoryConnection.IntakeIsOff(state), isSessionFenced: store.IsSessionFenced);
        // The handover of a drain uses its own HTTP client, and the same authority as the ticks.
        DrainConnection? ConnectForDrain()
        {
            if (PRFactoryConnection.LoadSettings(state) is not { } settings
                || PRFactoryConnection.ReadToken(state, settings.Url) is not { } token) { return null; }
            var http = PRFactoryClient.CreateHttpClient(settings.Url, token,
                settings.CaFile is null ? null : PRFactoryTrust.CreateHandler(settings.CaFile));
            return new DrainConnection(settings.Url, () => AdapterFor(new PRFactoryClient(http), settings), http);
        }
        drain = new MachineDrain(new MachineWork(database), connectorTeams, humanWaits, store.GetJob,
            () => PRFactoryConnection.IntakeIsOff(state), dispatcher.PauseClaims, dispatcher.Signal,
            job => (job.Principal == connectorPrincipal.Principal ? connectorStopAgent : stopAgent).CancelAndClose(job.JobId),
            dispatcher.ExecutionStopped, ConnectForDrain, () => PRFactoryConnection.LoadSettings(state)?.Url,
            id => authority?.MayLaunch(id) == true, Log);
        endpoint.Drain = drain.Handle;
        var prfactory = PRFactoryHeartbeat.RunAsync(state, lifetime.Token, log: Log, contact: contact,
            onConnected: (client, settings, machineId, intake, ct) => drain.TickAsync(async (claim, token) =>
            {
                await AdapterFor(client, settings).TickAsync(machineId, token, claim);
                PRFactoryConnection.PublishJoinTickets(state, connectorTeams, settings.Url, client.Bearer);
            }, intake, ct),
            onTokenRejected: ct => authority?.TransportFailureAsync(Guid.Empty, System.Net.HttpStatusCode.Unauthorized, ct) ?? Task.CompletedTask,
            activeWork: () => authority is { } current && connectorTeams.Pending(current.Server).Count > 0,
            // A failed heartbeat must not clear the confirmations that a handover uses.
            onUnavailable: ct => drain.Active ? Task.CompletedTask : authority?.SuspendAsync(ct) ?? Task.CompletedTask);
        var firstStopped = await Task.WhenAny(serving, dispatching);

        // Stop admission before tearing down either service. A serving fault
        // must be reported as such, including its stack in daemon.log.
        var halted = !lifetime.IsCancellationRequested;
        if (halted)
        {
            if (firstStopped == serving)
            {
                admission.Close("daemon_unhealthy");
                Log(serving.IsFaulted
                    ? $"error: serving_halted reason=serving_fault; admission stopped: {serving.Exception!.GetBaseException()}"
                    : "error: serving_halted reason=serving_stopped; admission stopped");
            }
            else
            {
                Log($"error: dispatcher_halted reason={dispatcher.HaltReason ?? "dispatcher_fault"}; admission stopped");
            }
            lifetime.Cancel();
        }

        try { await serving; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            halted = true;
            if (firstStopped != serving)
            {
                Log($"error: serving_halted reason=serving_fault; admission stopped: {ex}");
            }
        }
        await waking;
        await pruning;
        await workspacePrune.StopAsync();
        await restoreSweep;
        await prfactory;
        await drain.StopAsync();
        authority?.Dispose(); // Only after connector ticks and a handover have stopped.
        if (webConsole is not null)
        {
            await webConsole.StopAsync();
            await webConsole.DisposeAsync();
        }
        try
        {
            await dispatching;
        }
        catch (Exception ex)
        {
            halted = true;
            Log($"error: dispatcher_halted reason=dispatcher_fault: {ex}");
        }
        foreach (var backend in interactiveBackends)
        {
            (backend as IDisposable)?.Dispose();
            // Windows tabs retain their wrapper and PID sidecars for explicit stop after restart.
            if (backend is WtInteractiveBackend or MacInteractiveBackend) { continue; }
            try { backend.StopAllIdleSessions(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log($"idle agent cleanup failed: {ex.GetType().Name}");
            }
        }

        // Submits admitted before closure finish their bounded transaction before
        // the dispatcher they signal is disposed. A lost reply is a same-key retry.
        try
        {
            await admission.Drained.WaitAsync(limits.BusyTimeout * 2);
        }
        catch (TimeoutException)
        {
            Log("warning: admitted submissions still in flight at exit");
        }

        var exitCode = halted ? 70 : 0;
        Log($"stopped reason={(halted ? dispatcher.HaltReason ?? "service_fault" : "requested_shutdown")} code={exitCode}");
        return exitCode;
    }

    // Verify before the backup: a damaged database must neither serve jobs nor rotate out a good backup. Null = logged.
    static JobDatabase? OpenDatabase(StateDirectory state, TimeSpan busyTimeout, bool backup)
    {
        try
        {
            JobDatabase.Verify(state.Database, busyTimeout);
            if (backup) { StartupBackup.Run(state, busyTimeout, Log); }
            return JobDatabase.Open(state.Database, busyTimeout);
        }
        catch (StorageException ex) when (ex.Failure == StorageFailure.Corrupt)
        {
            LogCorruptDatabase(state, ex.Message);
        }
        catch (StorageException ex)
        {
            Log($"error: storage_{ex.Failure}: {ex.Message}");
        }
        return null;
    }

    /// <summary>
    /// One-shot mode for <c>atf drain</c>: prints the stored work and exits. It runs no recovery, serves no socket, starts no
    /// job and takes no work. It makes no backup, because the backup copies the complete database; the next daemon start makes it.
    /// </summary>
    public static async Task<int> InspectWorkAsync(StateDirectory state)
    {
        var daemonLock = DaemonLock.TryAcquire(state.LockFile);
        for (var attempt = 0; daemonLock is null && attempt < 20; attempt++)
        {
            await Task.Delay(25);
            daemonLock = DaemonLock.TryAcquire(state.LockFile);
        }
        using var ownedLock = daemonLock;
        if (daemonLock is null) { return 75; }
        daemonLock.WriteOwnerPid();
        IReadOnlyList<DrainWork> found = [];
        if (File.Exists(state.Database))
        {
            var limits = ProfileFile.Load(state).Limits;
            if (OpenDatabase(state, limits.BusyTimeout, backup: false) is not { } database) { return 70; }
            var jobs = new JobStore(database, new DurabilityCheckpoints(_ => { }));
            var connected = PRFactoryConnection.LoadSettings(state)?.Url;
            found = [.. MachineDrain.Snapshot(new MachineWork(database), new PRFactoryTeamStore(database), new HumanWaitStore(database),
                jobs.GetJob, connected, null).Select(e => e.Work)];
        }
        Console.Out.WriteLine(JsonSerializer.Serialize(new DrainState(DrainState.Waiting, null, true, found), IpcJson.Default.DrainState));
        return 0;
    }

    sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    static readonly string[] CatalogBackends = ["codex", "pi", "cursor"];

    static void LogCorruptDatabase(StateDirectory state, string report)
    {
        Log($"error: storage_corrupt: {state.Database} failed SQLite's integrity check: {report}");
        var backups = StartupBackup.List(state);
        Log(backups.Length == 0
            ? $"the daemon will not start on a damaged database; no backups found in {StartupBackup.BackupDirectory(state)}"
            : $"the daemon will not start on a damaged database; backups, newest first: {string.Join(", ", backups)}");
        Log($"to restore: with the daemon stopped, move {state.Database} and any {state.Database}-wal and {state.Database}-shm out of "
            + $"{state.Path}, copy a backup to {state.Database}{(OperatingSystem.IsWindows() ? "" : ", chmod 600 it")}, then run atf start");
    }

    static void Log(string message) => DaemonLog.Write(message);

    /// <summary>Copies stderr to the log one whole line per append, so concurrent writers never split a line.</summary>
    sealed class DaemonLogWriter(TextWriter? stderr, AppendOnlyFile file) : TextWriter
    {
        readonly Lock _gate = new();
        readonly StringBuilder _pending = new();
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value)
        {
            lock (_gate)
            {
                stderr?.WriteLine(value);
                file.WriteLine(_pending.Append(value).ToString());
                _pending.Clear();
            }
        }
        public override void Write(char value)
        {
            lock (_gate)
            {
                stderr?.Write(value);
                if (value == '\n')
                {
                    file.WriteLine(_pending.ToString().TrimEnd('\r'));
                    _pending.Clear();
                }
                else
                {
                    _pending.Append(value);
                }
            }
        }
    }

    static async Task RunRestoreSweepAsync(HerdrTerminal terminal, string statePath, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                HerdrOwnedSessions.SweepRestored(statePath,
                    (name, records, settled) => terminal.CloseRestoredPanesAsync(name, records, cancellationToken, Log, settled).GetAwaiter().GetResult(), Log);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log($"restore sweep failed: {ex.GetType().Name}");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        }
    }

    /// <summary>A dry run that started this daemon leaves this file: the first daily prune must not remove what the dry run shows.</summary>
    static bool TakeSkipFirstPrune(StateDirectory state)
    {
        var marker = Path.Combine(state.Path, ClientCommand.SkipFirstPruneFile);
        if (!File.Exists(marker)) { return false; }
        var fresh = DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromMinutes(5);
        File.Delete(marker);
        return fresh;
    }

    static async Task RunPruneAsync(PruneJob prune, WorktreeCleanup worktrees, PhaseWorkspacePrune workspaces, int days, bool skipFirst,
        CancellationToken cancellationToken)
    {
        if (skipFirst)
        {
            try { await Task.Delay(TimeSpan.FromDays(1), cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        }
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                int removed = 0, kept = 0;
                foreach (var path in worktrees.ListWorktrees())
                {
                    var result = await worktrees.RemoveAsync(path, force: false, dryRun: false, auto: true, cancellationToken);
                    if (result.Outcome == "removed") { removed++; } else { kept++; }
                }
                if (removed + kept > 0) { Log($"worktrees: removed {removed}, kept {kept}"); }
            }
            // Shutdown (requested or after a dispatcher halt) cancels a Git call in flight; that is a stop, not a fault.
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                Log($"worktree cleanup failed: {StorageException.Describe(ex)}");
            }

            // Before the job rows go: a completed job still names the checkout that it used.
            try
            {
                int removed = 0, kept = 0;
                await workspaces.RunAsync(dryRun: false, result =>
                {
                    if (result.Outcome == "removed") { removed++; } else { kept++; }
                    if (result.Reason is PhaseWorkspaceReasons.GitRefused or PhaseWorkspaceReasons.RemoveFailed or PhaseWorkspaceReasons.ExaminationFailed)
                    {
                        Log($"prfactory workspaces: {result.Reason} {result.Path}: {string.Join("; ", result.Details ?? [])}");
                    }
                }, cancellationToken);
                if (removed + kept > 0) { Log($"prfactory workspaces: removed {removed}, kept {kept}"); }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                Log($"prfactory workspace cleanup failed: {StorageException.Describe(ex)}");
            }

            try
            {
                var count = prune.Execute(days, dryRun: false);
                if (count > 0)
                {
                    Log($"pruned {count} expired job(s)");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log($"prune failed: {StorageException.Describe(ex)}");
            }

            try { await Task.Delay(TimeSpan.FromDays(1), cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        }
    }
}
