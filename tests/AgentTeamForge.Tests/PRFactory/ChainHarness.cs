using System.Diagnostics;
using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>
/// Real stores, authority and team workspace against a local bare remote. The test plays the
/// backend: <see cref="RunQueued"/> claims each queued connector turn and runs the supplied agent
/// action in the turn's working directory, so every Git effect is controlled and observable.
/// </summary>
sealed class ChainHarness : IDisposable
{
    public static readonly Guid Machine = Guid.Parse("0f7c3a55-1f8e-4a52-9c1c-2f7c2b9b1d11");
    static readonly BoundPrincipal Connector = new("prfactory", "connector", "connector-lead");
    readonly TempStateDir root = new();
    readonly Func<string, JobResult> cancelAndClose;

    public ChainHarness(PRFactoryWorkItem item)
    {
        Remote = root.File("remote.git");
        Git(root.Path, "init", "--bare", "-b", "main", Remote);
        Repo = Directory.CreateDirectory(root.File("repo")).FullName;
        Git(Repo, "init", "-b", "main");
        BaseSha = Commit(Repo, "base.txt", "base");
        Git(Repo, "remote", "add", "origin", Remote);
        Git(Repo, "push", "origin", "main");
        Database = JobDatabase.Create(root.File("jobs.db"), TimeSpan.FromSeconds(2));
        Store = new JobStore(Database, DurabilityCheckpoints.None);
        Teams = new PRFactoryTeamStore(Database);
        Authorities = new PRFactoryAuthorityStore(Database);
        Workspaces = new TeamWorkspace(new PRFactoryWorkspaceStore(Database));
        Server = new ChainServer(item);
        var accept = new AcceptJob(Store, Connector, new SpikeLimits(), true, new AdmissionGate(), ["codex"]);
        Accept = accept;
        FollowUp = new FollowUpJob(Store, Connector, accept);
        Stop = new StopJob(Store, Connector, _ => { },
            stopReconciled: _ => Reconcile, interruptRunning: Store.ReconcileStoppedJob, interruptOnlyRunning: true);
        var stopAgent = new StopAgent(Store, Connector, new BackendCatalog().Register("codex", () => new ScriptedBackend(_ => [])),
            executionStopped: ExecutionStopped);
        cancelAndClose = stopAgent.CancelAndClose;
        Authority = new PRFactoryAuthority(ChainServer.Url, Authorities, Teams, stopAgent.CancelAndClose,
            (_, _) => true, id => !HoldStops && Store.GetJob(id)?.Status is not (JobStatus.Queued or JobStatus.Running));
    }

    /// <summary>A second daemon on its own database and clone, sharing the peer's server and remote.</summary>
    public ChainHarness(ChainHarness peer)
    {
        MachineId = Guid.NewGuid();
        Remote = peer.Remote;
        Repo = root.File("repo");
        Git(root.Path, "clone", Remote, Repo);
        BaseSha = peer.BaseSha;
        Database = JobDatabase.Create(root.File("jobs.db"), TimeSpan.FromSeconds(2));
        Store = new JobStore(Database, DurabilityCheckpoints.None);
        Teams = new PRFactoryTeamStore(Database);
        Authorities = new PRFactoryAuthorityStore(Database);
        Workspaces = new TeamWorkspace(new PRFactoryWorkspaceStore(Database));
        Server = peer.Server;
        var accept = new AcceptJob(Store, Connector, new SpikeLimits(), true, new AdmissionGate(), ["codex"]);
        Accept = accept;
        FollowUp = new FollowUpJob(Store, Connector, accept);
        Stop = new StopJob(Store, Connector, _ => { },
            stopReconciled: _ => Reconcile, interruptRunning: Store.ReconcileStoppedJob, interruptOnlyRunning: true);
        var stopAgent = new StopAgent(Store, Connector, new BackendCatalog().Register("codex", () => new ScriptedBackend(_ => [])),
            executionStopped: ExecutionStopped);
        cancelAndClose = stopAgent.CancelAndClose;
        Authority = new PRFactoryAuthority(ChainServer.Url, Authorities, Teams, stopAgent.CancelAndClose,
            (_, _) => true, id => !HoldStops && Store.GetJob(id)?.Status is not (JobStatus.Queued or JobStatus.Running));
    }

    public string Remote { get; }
    public string Repo { get; }
    public string BaseSha { get; }
    public Guid MachineId { get; } = Machine;
    public string? SecondaryRepo { get; private set; }
    public string? SecondaryRemote { get; private set; }
    public Guid? SecondaryId { get; private set; }
    public JobDatabase Database { get; }
    public JobStore Store { get; }
    public PRFactoryTeamStore Teams { get; }
    public PRFactoryAuthorityStore Authorities { get; }
    public TeamWorkspace Workspaces { get; }
    public ChainServer Server { get; }
    public AcceptJob Accept { get; }
    public FollowUpJob FollowUp { get; }
    public StopJob Stop { get; }
    public PRFactoryAuthority Authority { get; }
    public string? WorkspaceRootOverride { get; set; }
    public string WorkspaceRoot => WorkspaceRootOverride ?? root.File("workspaces");
    /// <summary>What the dispatcher's StopReconciled reports: NoRecord is the proof that no owned pane or marked process is left.</summary>
    public ReconcileStop Reconcile { get; set; } = ReconcileStop.Refused;
    /// <summary>The authority never sees an owned turn unwind, as with an agent that ignores its stop.</summary>
    public bool HoldStops { get; set; }
    bool ExecutionStopped(string id) => Store.GetJob(id)?.Status is { } status
        && (status is not (JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation)
            || status == JobStatus.NeedsReconciliation && Reconcile != ReconcileStop.Refused);
    public string? MappingBaseBranch { get; set; }
    public AccountAdmission? Accounts { get; set; }
    public DurabilityCheckpoints? Checkpoints { get; set; }
    public string[]? ExternalMembers { get; set; }
    public bool AllowRepoLess { get; set; }
    public AgentTeamForge.Business.Features.External.ExternalTeam External => new(
        new AgentTeamForge.DAL.Features.External.ExternalMemberStore(Database), new AgentTeamForge.DAL.Features.Wake.WakeStore(Database));
    public HumanWaitStore HumanWaits => new(Database);
    public HumanWait HumanWait => new(HumanWaits, Store, Teams, Connector);
    public List<string> Logs { get; } = [];

    public void AddSecondary(Guid id)
    {
        SecondaryId = id;
        // Forward slashes: a Windows path must be valid inside the JSON below, and tests replace it there verbatim.
        SecondaryRemote = root.File("secondary.git").Replace('\\', '/');
        Git(root.Path, "init", "--bare", "-b", "main", SecondaryRemote);
        SecondaryRepo = Directory.CreateDirectory(root.File("secondary")).FullName;
        Git(SecondaryRepo, "init", "-b", "main");
        Commit(SecondaryRepo, "base.txt", "secondary base");
        Git(SecondaryRepo, "remote", "add", "origin", SecondaryRemote);
        Git(SecondaryRepo, "push", "origin", "main");
        Server.Item.ContextJson = "{\"repositories\":{\"secondary\":[{\"id\":\"" + id.ToString("D")
            + "\",\"name\":\"secondary\",\"cloneUrl\":\"" + SecondaryRemote + "\",\"defaultBranch\":\"main\"}]}}";
        Server.MultiRepoSupported = true;
    }

    public PRFactoryWorkItems Adapter(bool baseWip = false, Func<SubmitJobRequest, JobResult>? submit = null,
        Func<string, string?>? sandboxDowngrade = null, PRFactoryClient? client = null, TimeProvider? clock = null,
        Func<FollowUpRequest, JobResult>? followUp = null, Func<string, JobResult>? interruptJob = null,
        Func<JobRecord, string?>? interruptBlock = null, Func<string, string?>? leadSessionFor = null, Func<bool>? intakeOff = null) => new(ChainServer.Url,
        Server.Item.RepositoryId is { } repositoryId
            ? SecondaryId is { } secondary ? [new RepositoryMapping(repositoryId, Repo, ExternalMembers, BaseBranch: MappingBaseBranch), new RepositoryMapping(secondary, SecondaryRepo!)]
                : [new RepositoryMapping(repositoryId, Repo, ExternalMembers, BaseBranch: MappingBaseBranch)] : [], Teams, client ?? Server.Client(),
        submit ?? Accept.Execute, Store.GetJob, () => { }, leadSessionFor, log: Logs.Add, externalTeam: External, stopJob: Stop.Execute, followUp: followUp ?? FollowUp.Execute,
        interruptJob: interruptJob ?? (id => Stop.Execute(id, true)), interruptBlock: interruptBlock ?? Dispatcher.InterruptBlock,
        authority: Authority, workspaces: new PRFactoryWorkspace(Workspaces), workspaceRoot: WorkspaceRoot, accounts: Accounts,
        publications: new PRFactoryPublicationStore(Database),
        interaction: new PRFactoryInteraction(HumanWaits, Teams, Store, FollowUp.Execute), humanWaits: HumanWaits, allowRepoLess: AllowRepoLess,
        handovers: baseWip ? new PRFactoryHandoverStore(Database) : null,
        repositorySets: SecondaryId is null ? null : new PRFactoryRepositorySet(new PRFactoryRepositorySetStore(Database),
            new PRFactoryWorkspace(Workspaces), new PRFactoryWorkspaceStore(Database), new PRFactoryHandoverStore(Database)),
        sandboxDowngrade: sandboxDowngrade, cancelAndClose: cancelAndClose, clock: clock, checkpoints: Checkpoints, hasAccepted: Accept.HasAccepted,
        intakeOff: intakeOff, isSessionFenced: Store.IsSessionFenced);

    DispatchJob? dispatcher;
    /// <summary>Only asked which turns may be interrupted; the test still plays the backend.</summary>
    public DispatchJob Dispatcher => dispatcher ??= new DispatchJob(Store,
        new BackendCatalog().Register("codex", () => new ScriptedBackend(_ => [])), new SpikeLimits(), DurabilityCheckpoints.None,
        new AdmissionGate(), Logs.Add);

    public Task TickAsync() => Adapter().TickAsync(Machine, CancellationToken.None);

    /// <summary>One tick, the end of each running mockup download, and one more tick.</summary>
    public async Task TickThroughDownloadAsync(Func<PRFactoryWorkItems>? adapter = null)
    {
        adapter ??= () => Adapter();
        await adapter().TickAsync(Machine, CancellationToken.None);
        await DownloadsAsync();
        await adapter().TickAsync(Machine, CancellationToken.None);
    }

    public async Task DownloadsAsync()
    {
        foreach (var id in new[] { Server.Item.Id, Server.Second?.Id }.OfType<Guid>())
        {
            if (Adapter().MockupDownload(id) is { } download)
            {
                await download.WaitAsync(Bounded.ScenarioDeadline, TestContext.Current.CancellationToken);
            }
        }
    }

    /// <summary>The production phase cleanup over this harness's stores, with a clock that the test controls.</summary>
    public PhaseWorkspaceCleanup Cleanup(TimeProvider clock, Func<string, Guid, PhaseUploads>? uploads = null,
        IJobBackend? backend = null) => new(Store, new PRFactoryWorkspaceStore(Database), Teams, Authorities,
        new PRFactoryHandoverStore(Database), new PRFactoryPublicationStore(Database),
        new WorktreeCleanup(Store, new BackendCatalog().Register("codex", () => backend ?? new ScriptedBackend(_ => []))),
        WorkspaceRoot, uploads ?? ((server, id) => PRFactoryUploads.Read(Teams, server, id)), clock);

    /// <summary>Claims queued connector turns and completes each after the agent action (the "backend").</summary>
    public List<JobRecord> RunQueued(Action<JobRecord> agent, Func<JobRecord, string>? reply = null)
    {
        var ran = new List<JobRecord>();
        while (Store.BeginNextAttempt() is { } claim)
        {
            var job = Store.GetJob(claim.Job.JobId)!;
            var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
            Store.RecordSession(run, "session-" + job.JobId);
            agent(job);
            Store.Complete(run, reply?.Invoke(job) ?? "done: " + job.JobId);
            ran.Add(job);
        }
        return ran;
    }

    /// <summary>Starts one queued turn and leaves it running, as a live backend would.</summary>
    public (JobRecord Job, RunRef Run) StartOne()
    {
        var claim = Store.BeginNextAttempt()!;
        var run = new RunRef(claim.Job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        Store.RecordSession(run, "session-" + claim.Job.JobId);
        return (Store.GetJob(claim.Job.JobId)!, run);
    }

    public string? RemoteHead(string branch)
    {
        var output = Git(root.Path, "ls-remote", Remote, "refs/heads/" + branch);
        return output.Length == 0 ? null : output.Split('\t')[0];
    }

    public static string Commit(string repo, string file, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo, file))!);
        File.WriteAllText(Path.Combine(repo, file), value);
        Git(repo, "add", "--", file);
        Git(repo, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-m", file);
        return Git(repo, "rev-parse", "HEAD");
    }

    public static string Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) { start.ArgumentList.Add(arg); }
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
        return stdout.Trim();
    }

    public void Dispose()
    {
        dispatcher?.Dispose();
        Authority.Dispose();
        Workspaces.Dispose();
        root.Dispose();
    }
}
