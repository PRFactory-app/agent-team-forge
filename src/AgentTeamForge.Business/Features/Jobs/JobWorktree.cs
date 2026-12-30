using AgentTeamForge.DAL.Files;
using System.Buffers;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Agents.Terminals;
using System.Text;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Business.Features.Processes;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>Git worktrees are created by the daemon from a pinned submit-time HEAD.</summary>
public static partial class JobWorktree
{
    static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(10);

    // Checkout of a large repository (and LFS/post-checkout hooks) can take minutes.
    static readonly TimeSpan AddTimeout = TimeSpan.FromMinutes(10);
    const int MaxGitOutputBytes = 1024 * 1024;

    // Git's own output is already in the pipe when it exits; a hook descendant may keep it open.
    static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(1);
    static readonly TimeSpan DrainPoll = TimeSpan.FromMilliseconds(50);

    /// <summary>Test seam: holds each output reader back before its first read, as a loaded machine can.</summary>
    internal static readonly AsyncLocal<TimeSpan> ReaderDelay = new();

    /// <summary>Test seam: the git program to start, as a machine where git is missing has it.</summary>
    internal static readonly AsyncLocal<string?> GitProgram = new();

    /// <summary>Test seam: the deadline of a validation query of an existing checkout, shorter than a loaded machine needs.</summary>
    internal static readonly AsyncLocal<TimeSpan?> CheckTimeout = new();

    /// <summary>Test seam: collects each output reader's completion, to prove a cut reader is released.</summary>
    internal static readonly AsyncLocal<List<Task>?> ReaderCompletions = new();

    public static string? Head(string cwd)
    {
        var root = Git(cwd, QueryTimeout, "rev-parse", "--show-toplevel");
        return root is null ? null : Git(cwd, QueryTimeout, "rev-parse", "--verify", "HEAD");
    }

    /// <summary>The absolute common git dir: the repository that all of its linked worktrees share.</summary>
    public static string? CommonDir(string cwd) => Git(cwd, QueryTimeout, "rev-parse", "--path-format=absolute", "--git-common-dir");

    public static string? Branch(string cwd) => Git(cwd, QueryTimeout, "symbolic-ref", "--quiet", "--short", "HEAD");

    public static async Task<string[]?> TrackedPathsAsync(string cwd, CancellationToken ct, string? rev = null)
    {
        var output = rev is null
            ? await GitCaptureAsync(cwd, QueryTimeout, false, false, ct, "ls-files", "-z", "--full-name", "--", ":/")
            : await GitCaptureAsync(cwd, QueryTimeout, false, false, ct, "ls-tree", "-r", "-z", "--name-only", "--full-tree", rev);
        // Never certify a truncated tree. The query helper bounds captured output.
        return output is null || Encoding.UTF8.GetByteCount(output) >= MaxGitOutputBytes
            ? null : output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public static bool IsCommitSha(string value) => (value.Length is 40 or 64) && value.All(Uri.IsHexDigit);

    /// <summary>Prepare from the persisted SHA, never resolve a moving branch on recovery.</summary>
    public static bool Prepare(string repository, string path, string branch, string startingSha, CancellationToken cancellationToken = default) =>
        PrepareCheckout(repository, path, branch, startingSha, cancellationToken: cancellationToken) is null;

    /// <summary>
    /// Like the bool form, and says why the checkout is not ready; null means ready. A check of an existing checkout that did not finish
    /// throws <see cref="WorkspaceCheckIncompleteException"/>. While <paramref name="turnRuns"/> says that an agent works in the checkout,
    /// only the branch of the step is checked, not what is checked out.
    /// </summary>
    public static CheckoutRefusal? PrepareCheckout(string repository, string path, string branch, string startingSha,
        Func<bool>? turnRuns = null, CancellationToken cancellationToken = default)
    {
        if (!IsCommitSha(startingSha)) { return new(Directory.Exists(path), $"the starting commit '{startingSha}' is not a full commit SHA"); }
        if (Directory.Exists(path))
        {
            bool InUse() => SandboxedWorktrees.IsLive(path) || turnRuns?.Invoke() == true;
            var relaxed = InUse();
            var problem = ExistingProblem(repository, path, branch, startingSha, relaxed);
            // A turn can start during the strict check: ask again before the refusal counts.
            if (problem is not null && !relaxed && InUse()) { problem = ExistingProblem(repository, path, branch, startingSha, true); }
            return problem is null ? null : new(true, problem);
        }
        PrivateFiles.CreateDirectory(Path.GetDirectoryName(path)!);
        string[] args = ["rev-parse", "--path-format=absolute", "--git-common-dir"];
        var common = Query(repository, args);
        if (Output(common) is not { } commonDir) { return QueryFailed(args, common); }
        // Another job's slow checkout must not hold a cancelled attempt: the wait honours its token.
        IDisposable held;
        try
        {
            held = WorktreeLock.Acquire(commonDir, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            Console.Error.WriteLine($"[atf-daemon] git worktree add {path} not attempted: {ex.Message}");
            return new(false, $"git worktree add was not run, because another checkout locked the repository: {ex.Message}");
        }
        using (held)
        {
            // An interrupted worktree add can have already created the branch.
            args = ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"];
            var lookup = Query(repository, args);
            cancellationToken.ThrowIfCancellationRequested();
            if (Output(lookup) is not { } existing)
            {
                // Exit 1: the branch does not exist.
                if (lookup.Result is not { ExitCode: 1 }) { return QueryFailed(args, lookup); }
                args = ["worktree", "add", "-b", branch, path, startingSha];
                var created = Add(repository, args);
                return Output(created) is null ? new(false, GitReason.Describe(args, created)) : null;
            }
            if (existing != startingSha)
            {
                return new(true, $"its directory is missing, and its branch '{branch}' is not at the starting commit {startingSha}");
            }
            // Git keeps the registration of a worktree whose directory was deleted, and then refuses to add it again.
            args = ["worktree", "list", "--porcelain"];
            var list = Query(repository, args);
            if (Output(list) is not { } worktrees) { return QueryFailed(args, list); }
            var registered = worktrees.Split('\n').Any(line => line.TrimEnd('\r') == $"branch refs/heads/{branch}");
            args = ["worktree", "add", path, branch];
            var added = Add(repository, args);
            if (Output(added) is not null) { return null; }
            var reason = GitReason.Describe(args, added);
            return registered ? new(true, $"its directory is missing, but git still has it registered ({reason})") : new(false, reason);
        }
    }

    /// <summary>The first check that an existing checkout does not pass; a failed git command is its own reason, never a "no".</summary>
    static string? ExistingProblem(string repository, string path, string branch, string startingSha, bool relaxed)
    {
        // Daemon git is refused in a live sandboxed checkout; the mapped repository shares its branches.
        var sandboxed = SandboxedWorktrees.IsLive(path);
        string[] args = ["rev-parse", "--show-prefix"];
        GitOutcome outcome;
        if (!sandboxed)
        {
            outcome = CheckOutcome(path, args);
            if (Output(outcome) is not { } prefix) { return GitReason.Describe(args, outcome); }
            if (prefix.Length != 0) { return "it is not the root of a git worktree"; }
        }

        if (relaxed)
        {
            args = ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"];
            outcome = CheckOutcome(repository, args);
            if (Output(outcome) is null)
            {
                return outcome.Result is { ExitCode: 1 } ? $"the branch '{branch}' does not exist" : GitReason.Describe(args, outcome);
            }
            args = ["merge-base", "--is-ancestor", startingSha, $"refs/heads/{branch}"];
            outcome = CheckOutcome(repository, args);
            if (Output(outcome) is null)
            {
                return outcome.Result is { ExitCode: 1 } ? $"its branch '{branch}' does not contain the starting commit {startingSha}" : GitReason.Describe(args, outcome);
            }
            if (sandboxed) { return null; }
        }
        else
        {
            args = ["symbolic-ref", "--quiet", "--short", "HEAD"];
            outcome = CheckOutcome(path, args);
            if (Output(outcome) is not { } actual)
            {
                if (outcome.Result is not { ExitCode: 1 }) { return GitReason.Describe(args, outcome); }
                var (at, tip) = Commits(path, branch);
                return $"it is not on a branch ({(at is null ? "HEAD has no commit" : "detached HEAD at " + at)}); the expected branch is '{branch}'" + TipText(branch, at, tip);
            }
            if (actual != branch)
            {
                var (at, tip) = Commits(path, branch);
                return $"its branch is '{actual}', not '{branch}'; {(at is null ? "HEAD has no commit" : "HEAD is " + at)}" + TipText(branch, at, tip);
            }

            args = ["merge-base", "--is-ancestor", startingSha, "HEAD"];
            outcome = CheckOutcome(path, args);
            if (Output(outcome) is null)
            {
                return outcome.Result is { ExitCode: 1 } ? $"its HEAD does not contain the starting commit {startingSha}" : GitReason.Describe(args, outcome);
            }
        }

        args = ["rev-parse", "--path-format=absolute", "--git-common-dir"];
        outcome = CheckOutcome(path, args);
        if (Output(outcome) is not { } own) { return GitReason.Describe(args, outcome); }
        outcome = CheckOutcome(repository, args);
        if (Output(outcome) is not { } expected) { return GitReason.Describe(args, outcome); }
        return own == expected ? null : "it belongs to a different repository";
    }

    /// <summary>The commit of HEAD and of the tip of the expected branch; null where there is none.</summary>
    static (string? Head, string? Tip) Commits(string path, string branch) =>
        (Output(CheckOutcome(path, ["rev-parse", "--verify", "--quiet", "HEAD"])),
         Output(CheckOutcome(path, ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"])));

    static string TipText(string branch, string? head, string? tip) =>
        tip is null ? $"; the branch '{branch}' does not exist" : tip == head ? "" : $"; the tip of '{branch}' is {tip}";

    /// <summary>The strict check of an existing checkout between two turns: null when it is on its branch and usable.</summary>
    public static string? CheckoutProblem(string repository, string path, string branch, string startingSha) =>
        !Directory.Exists(path) ? null : PrepareCheckout(repository, path, branch, startingSha)?.Detail;

    /// <summary>Trimmed stdout on exit code 0, otherwise null.</summary>
    static string? Output(GitOutcome outcome) => outcome.Result is { ExitCode: 0 } result ? result.Output.Trim() : null;

    static GitOutcome Query(string cwd, string[] args) => RunCoreAsync(cwd, QueryTimeout, CancellationToken.None, args).GetAwaiter().GetResult();

    /// <summary>A failed query before a new checkout. A job result refers to the daemon log, so the reason goes there too.</summary>
    static CheckoutRefusal QueryFailed(string[] args, GitOutcome outcome)
    {
        var reason = GitReason.Describe(args, outcome);
        Console.Error.WriteLine("[atf-daemon] " + reason);
        return new(false, reason);
    }

    /// <summary>
    /// One validation query of an existing checkout: stdout on exit 0, otherwise null, which fails the checkout. Only a query that hit its
    /// deadline (git still running, or its output not read in time) proves nothing: it throws <see cref="WorkspaceCheckIncompleteException"/>
    /// and the caller tries again later. A nonzero exit, a tampered sandboxed worktree or a git that cannot start stays terminal.
    /// </summary>
    static string? Check(string cwd, params string[] args) => Check(cwd, CheckTimeout.Value ?? QueryTimeout, args);

    internal static string? Check(string cwd, TimeSpan timeout, params string[] args) => Output(CheckOutcome(cwd, timeout, args));

    static GitOutcome CheckOutcome(string cwd, string[] args) => CheckOutcome(cwd, CheckTimeout.Value ?? QueryTimeout, args);

    static GitOutcome CheckOutcome(string cwd, TimeSpan timeout, string[] args)
    {
        var outcome = RunCoreAsync(cwd, timeout, CancellationToken.None, args).GetAwaiter().GetResult();
        if (outcome.Stop == GitStop.TimedOut)
        {
            throw new WorkspaceCheckIncompleteException($"git {args[0]} in {cwd} did not finish within {timeout.TotalSeconds:0} s");
        }
        if (outcome.Result is null) { Console.Error.WriteLine($"[atf-daemon] git {args[0]} in {cwd} could not run; the checkout is not recovered"); }
        return outcome;
    }

    /// <summary>A refused checkout fails the job; the daemon log gets the same text as the ticket, never git's raw stderr.</summary>
    static GitOutcome Add(string repository, string[] args)
    {
        var outcome = RunCoreAsync(repository, AddTimeout, CancellationToken.None, args).GetAwaiter().GetResult();
        if (Output(outcome) is null) { Console.Error.WriteLine("[atf-daemon] " + GitReason.Describe(args, outcome)); }
        return outcome;
    }

    /// <summary>A job worktree that exists but cannot serve the job, or that git could not create.</summary>
    public const string Unavailable = "worktree_unavailable";

    /// <summary>A follow-up's worktree directory is gone; only the root job creates it.</summary>
    public const string Missing = "worktree_missing";

    /// <summary>
    /// Null when the job's worktree is ready; otherwise the reason code and which check failed. A git query of an existing worktree that
    /// did not finish throws <see cref="WorkspaceCheckIncompleteException"/>: the worktree is not proven unusable, so the caller tries again.
    /// </summary>
    public static WorktreeRefusal? Prepare(JobRecord job, CancellationToken cancellationToken = default)
    {
        if (job.WorktreePath is not { } path)
        {
            return null;
        }

        var sandboxed = JobSafety.Read(job.Options).EffectiveSandboxed;
        if (Directory.Exists(path))
        {
            if (sandboxed) { SandboxedWorktrees.RegisterJob(job); }
            // A follow-up and a restarted daemon must preserve the existing checkout.
            // The agent may have switched branches there, also to one cut from another base (git checkout -b x origin/main, a rebase).
            // Only require a worktree root of the job's repository: one whose object store still holds the submit-time base.
            if (job.WorktreeBase is not { } baseSha || !IsCommitSha(baseSha))
            {
                return new(Unavailable, "the job has no submit-time base commit");
            }
            if (Check(path, "rev-parse", "--show-prefix") != string.Empty)
            {
                return new(Unavailable, $"{path} is not the root of a git worktree");
            }
            // The daemon made a linked worktree there: a separate clone has its own git dir as common dir, even when it holds the base.
            var commonDir = Check(path, "rev-parse", "--path-format=absolute", "--git-common-dir");
            if (commonDir is null || Check(path, "rev-parse", "--path-format=absolute", "--git-dir") == commonDir)
            {
                return new(Unavailable, $"{path} is not a linked worktree of the job's repository: it has its own repository");
            }
            // The repository recorded at submit; a row accepted before it was recorded uses the submitted cwd while that still exists.
            var expected = job.WorktreeCommonDir
                ?? (job.Cwd is { } cwd && Directory.Exists(cwd) ? Check(cwd, "rev-parse", "--path-format=absolute", "--git-common-dir") : null);
            if (expected is not null && expected != commonDir)
            {
                return new(Unavailable, $"{path} is a worktree of {commonDir}, not of the job's repository {expected}");
            }
            return Check(path, "cat-file", "-e", baseSha + "^{commit}") is null
                ? new(Unavailable, $"{path} is not a worktree of the job's repository: it does not hold the base commit {baseSha}")
                : null;
        }

        if (job.ParentJobId is not null)
        {
            return new(Missing, $"the worktree {path} was removed; a follow-up does not create it again");
        }
        if (job.Cwd is null || job.WorktreeBranch is null || job.WorktreeBase is null)
        {
            return new(Unavailable, "the job has no repository, branch or base to create its worktree from");
        }

        try
        {
            var parent = Path.GetDirectoryName(path)!;
            PrivateFiles.CreateDirectory(parent);

            var created = Prepare(job.Cwd, path, job.WorktreeBranch, job.WorktreeBase, cancellationToken);
            if (created && sandboxed) { SandboxedWorktrees.RegisterCreated(path, job.Cwd); }
            return created ? null : new(Unavailable, $"git could not create the worktree {path} from {job.Cwd}; see the daemon log");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(Unavailable, $"the worktree {path} could not be created: {ex.Message}");
        }
    }

    /// <summary>
    /// The submitted cwd's counterpart inside the worktree, so a repo subdirectory stays the working directory.
    /// Found without running git (cheap enough for job views), the way git discovers the repository:
    /// the nearest physical ancestor of the cwd that holds .git.
    /// </summary>
    public static string? WorkingDirectory(JobRecord job)
    {
        if (job.WorktreePath is null || job.Cwd is null)
        {
            return job.WorktreePath ?? job.Cwd;
        }

        var prefix = RepositoryPrefix(job.Cwd);
        var mapped = string.IsNullOrEmpty(prefix) ? job.WorktreePath : Path.Combine(job.WorktreePath, prefix);
        return Directory.Exists(mapped) ? mapped : job.WorktreePath;
    }

    static string? RepositoryPrefix(string cwd)
    {
        if (PhysicalPath.Resolve(Path.GetFullPath(cwd)) is not { } physical) { return null; }
        for (var directory = physical; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            var marker = Path.Combine(directory, ".git");
            if (Directory.Exists(marker) || File.Exists(marker))
            {
                var prefix = Path.GetRelativePath(directory, physical);
                return prefix == "." ? string.Empty : prefix;
            }
        }
        return null;
    }

    /// <summary>Trimmed stdout (possibly empty) on exit code 0; otherwise null. Git's stderr is captured, never inherited.</summary>
    static string? Git(string cwd, TimeSpan timeout, params string[] args) =>
        GitAsync(cwd, timeout, CancellationToken.None, args).GetAwaiter().GetResult();

    internal static Task<string?> GitAsync(string cwd, TimeSpan timeout, CancellationToken cancellationToken, params string[] args) =>
        GitCaptureAsync(cwd, timeout, true, false, cancellationToken, args);

    /// <summary>Untrimmed stdout on exit code 0 (for -z output); null on failure.</summary>
    internal static Task<string?> GitRawAsync(string cwd, TimeSpan timeout, CancellationToken cancellationToken, params string[] args) =>
        GitCaptureAsync(cwd, timeout, false, false, cancellationToken, args);

    internal const int OutputCap = MaxGitOutputBytes;

    /// <summary>Trimmed output; with includeFailure a nonzero exit still returns its output (e.g. merge-tree conflicts).</summary>
    internal static Task<string?> GitOutputAsync(string cwd, TimeSpan timeout, bool includeFailure, CancellationToken cancellationToken, params string[] args) =>
        GitCaptureAsync(cwd, timeout, true, includeFailure, cancellationToken, args);

    static async Task<string?> GitCaptureAsync(string cwd, TimeSpan timeout, bool trim, bool includeFailure, CancellationToken cancellationToken, params string[] args) =>
        await RunAsync(cwd, timeout, cancellationToken, args) is { } result && (result.ExitCode == 0 || includeFailure)
            ? trim ? result.Output.Trim() : result.Output
            : null;

    internal sealed record GitResult(int ExitCode, string Output, string Error);

    /// <summary>
    /// Why there is no result. <c>TimedOut</c> only when the deadline passed (git still running, or its output not read in time);
    /// <c>NotStarted</c>: no process exists; <c>Refused</c>: a tampered sandboxed worktree; <c>Interrupted</c>: an I/O error after the start.
    /// </summary>
    internal enum GitStop { None, TimedOut, NotStarted, Refused, Interrupted }

    internal sealed record GitOutcome(GitResult? Result, GitStop Stop, string? Detail = null, TimeSpan Limit = default);

    /// <summary>Git's stderr, trimmed and bounded for a log line or result detail; null when it printed nothing.</summary>
    internal static string? ErrorText(GitResult result)
    {
        var text = result.Error.Trim();
        return text.Length == 0 ? null : text.Length <= 2000 ? text : text[..2000] + "...";
    }

    /// <summary>Exit code with bounded stdout and stderr; null when git could not run or hit the deadline.</summary>
    internal static async Task<GitResult?> RunAsync(string cwd, TimeSpan timeout, CancellationToken cancellationToken, params string[] args) =>
        (await RunCoreAsync(cwd, timeout, cancellationToken, args)).Result;

    /// <summary>Like <see cref="RunAsync"/>, and says why there is no result.</summary>
    internal static Task<GitOutcome> RunCoreAsync(string cwd, TimeSpan timeout, CancellationToken cancellationToken, params string[] args) =>
        RunCoreAsync(cwd, timeout, null, MaxGitOutputBytes, cancellationToken, args);

    static readonly AsyncLocal<CancellationToken> FlowStop = new();

    /// <summary>
    /// Stops each git command of the current flow when the token is cancelled, also a command whose caller passes no
    /// token. A drain uses it for a push or a merge that does not end.
    /// </summary>
    public static IDisposable StopGitWith(CancellationToken token)
    {
        var previous = FlowStop.Value;
        FlowStop.Value = token;
        return new RestoreStop(previous);
    }

    sealed class RestoreStop(CancellationToken previous) : IDisposable
    {
        public void Dispose() => FlowStop.Value = previous;
    }

    /// <summary>With extra environment variables, such as a temporary index, and a different output cap.</summary>
    internal static async Task<GitOutcome> RunCoreAsync(string cwd, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment,
        int outputCap, CancellationToken cancellationToken, params string[] args)
    {
        var started = false;
        using var flow = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, FlowStop.Value);
        cancellationToken = flow.Token;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            var info = new ProcessStartInfo(GitProgram.Value ?? "git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            info.Environment["GIT_TERMINAL_PROMPT"] = "0";
            // A status must not write the index only to save time: a dry run changes nothing.
            info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            // A worktree a sandboxed agent can write into is validated, pinned and hardened before git runs there (ADR 0013).
            SandboxedWorktrees.ApplyGuard(info, cwd, args.Length > 0 ? args[0] : null);
            foreach (var (name, value) in environment ?? new Dictionary<string, string>()) { info.Environment[name] = value; }
            UnattendedGit.RerereOff(info.Environment);
            info.ArgumentList.Add("-C");
            info.ArgumentList.Add(cwd);
            foreach (var arg in (string[])[.. GitLongPaths.Arguments, .. args])
            {
                info.ArgumentList.Add(arg);
            }

            using var process = NonInteractiveProcess.Start(info);
            if (process is null)
            {
                return new(null, GitStop.NotStarted, "no process was created");
            }
            started = true;

            // Each stream is read by its own thread, so a busy thread pool cannot delay reading git's output.
            // Output beyond the cap is discarded while draining continues, except the last lines of stderr.
            var output = new OutputReader(process.StandardOutput.BaseStream, cap: outputCap);
            var error = new OutputReader(process.StandardError.BaseStream, keepLastLines: true);
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                try
                {
                    OwnedProcessTermination.Kill(process);
                }
                catch (InvalidOperationException)
                {
                    // Git exited meanwhile.
                }

                await Task.WhenAll(output.ReleaseAsync(), error.ReleaseAsync());
                cancellationToken.ThrowIfCancellationRequested();
                return new(null, GitStop.TimedOut, Limit: timeout);
            }

            // A hook descendant may keep stdout or stderr open after git exits; git's own output is already in the
            // pipe by then. A stream is cut only once its reader has waited the whole grace with nothing to read,
            // never because the reader had not run yet.
            var exited = Stopwatch.GetTimestamp();
            var both = Task.WhenAll(output.Completion, error.Completion);
            while (!(output.Settled(exited) && error.Settled(exited)) && !deadline.IsCancellationRequested)
            {
                await Task.WhenAny(both, Task.Delay(DrainPoll, deadline.Token));
            }
            // At the deadline a reader that has not caught up may leave git's output unread: no result, not a partial one.
            var complete = output.Complete(exited) && error.Complete(exited);
            await Task.WhenAll(output.ReleaseAsync(), error.ReleaseAsync());
            cancellationToken.ThrowIfCancellationRequested();
            // Incomplete output is only possible once the deadline passed.
            return complete ? new(new(process.ExitCode, output.Text, error.Text), GitStop.None) : new(null, GitStop.TimedOut, Limit: timeout);
        }
        catch (TamperedWorktreeException ex)
        {
            Console.Error.WriteLine($"[atf-daemon] git {string.Join(' ', args)} not run: {ex.Message}");
            return new(null, GitStop.Refused, ex.Message);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new(null, started ? GitStop.Interrupted : GitStop.NotStarted, ex.Message);
        }
    }

    /// <summary>Reads one redirected stream to its end on a dedicated thread, keeping up to the output cap.</summary>
    sealed class OutputReader
    {
        const long NotWaiting = -1;
        static readonly TimeSpan ReleaseLimit = TimeSpan.FromSeconds(5);
        const int PollMilliseconds = 100;
        readonly Stream _stream;
        readonly ArrayBufferWriter<byte> _kept = new();
        readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        long _waitingSince = NotWaiting;
        volatile bool _released;
        SafeWaitHandle? _thread;

        readonly LastLines? _last;
        readonly int _cap;

        /// <summary>With keepLastLines, the final lines beyond the cap are kept too: git prints its error last.</summary>
        public OutputReader(Stream stream, bool keepLastLines = false, int cap = MaxGitOutputBytes)
        {
            _cap = cap;
            _stream = stream;
            _last = keepLastLines ? new() : null;
            var delay = ReaderDelay.Value;
            new Thread(() => Read(delay)) { IsBackground = true, Name = "atf-git-output" }.Start();
            ReaderCompletions.Value?.Add(Completion);
        }

        public Task Completion => _completion.Task;

        public string Text
        {
            get
            {
                lock (_kept)
                {
                    return _last is { Started: true } ? _last.After(_kept.WrittenSpan) : Encoding.UTF8.GetString(_kept.WrittenSpan);
                }
            }
        }

        SafeHandle? Handle => _stream switch { PipeStream pipe => pipe.SafePipeHandle, FileStream file => file.SafeFileHandle, _ => null };

        /// <summary>At end of stream, or waiting for data with nothing to read for the grace since git exited.</summary>
        public bool Settled(long exited) =>
            Completion.IsCompleted
            || Interlocked.Read(ref _waitingSince) is var since && since != NotWaiting && Stopwatch.GetElapsedTime(Math.Max(since, exited)) >= DrainGrace;

        /// <summary>Settled, or waiting for data since after git exited, so everything git wrote has been read.</summary>
        public bool Complete(long exited) =>
            Settled(exited) || Interlocked.Read(ref _waitingSince) is var since && since != NotWaiting && since >= exited;

        /// <summary>
        /// Ends a reader that a lingering descendant keeps waiting, so it gives back its thread and pipe handle.
        /// On Unix the reader waits in bounded polls and sees the release itself. On Windows its pending ReadFile
        /// holds the handle through disposal, so the I/O is cancelled. Bounded: a reader that will not stop is left.
        /// </summary>
        public async Task ReleaseAsync()
        {
            _released = true;
            var watch = Stopwatch.StartNew();
            while (!Completion.IsCompleted && watch.Elapsed < ReleaseLimit)
            {
                if (OperatingSystem.IsWindows()) { CancelWindowsRead(); }
                try { await Completion.WaitAsync(DrainPoll); }
                catch (TimeoutException) { /* Not stopped yet: cancel again. */ }
            }
            _stream.Dispose();
        }

        void CancelWindowsRead()
        {
            try
            {
                if (Handle is { } handle) { Native.CancelIoEx(handle, 0); }
                if (Volatile.Read(ref _thread) is { } thread) { Native.CancelSynchronousIo(thread); }
            }
            catch (ObjectDisposedException)
            {
                // The reader finished and gave its handles back meanwhile.
            }
        }

        void Read(TimeSpan delay)
        {
            var handle = OperatingSystem.IsWindows() ? null : Handle;
            var added = false;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    // CancelSynchronousIo needs this thread's own handle.
                    var thread = new SafeWaitHandle(Native.OpenThread(Native.ThreadTerminate, false, Native.GetCurrentThreadId()), true);
                    if (!thread.IsInvalid) { Volatile.Write(ref _thread, thread); } else { thread.Dispose(); }
                }
                // The fd stays ours (not closed and reused) while this thread polls it.
                handle?.DangerousAddRef(ref added);
                var fd = added ? (int)handle!.DangerousGetHandle() : -1;
                if (delay > TimeSpan.Zero) { Thread.Sleep(delay); }
                var buffer = new byte[16 * 1024];
                while (!_released)
                {
                    Interlocked.Exchange(ref _waitingSince, Stopwatch.GetTimestamp());
                    // A read(2) blocked on a pipe that a descendant holds cannot be interrupted, so Unix waits for data
                    // in bounded polls that notice a release; the read after them returns at once.
                    while (fd >= 0 && !_released && !Readable(fd)) { }
                    if (_released) { break; }
                    var n = _stream.Read(buffer);
                    Interlocked.Exchange(ref _waitingSince, NotWaiting);
                    if (n == 0) { break; }
                    lock (_kept)
                    {
                        var fits = Math.Min(n, _cap - _kept.WrittenCount);
                        _kept.Write(buffer.AsSpan(0, fits));
                        if (fits < n) { _last?.Add(buffer.AsSpan(fits, n - fits), _kept.WrittenSpan); }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                // Released (cancelled) after a cut; what was read is kept.
            }
            finally
            {
                Interlocked.Exchange(ref _waitingSince, NotWaiting);
                if (added) { handle!.DangerousRelease(); }
                _thread?.Dispose();
                _completion.TrySetResult();
            }
        }

        /// <summary>Data, end of stream or an error to let the read report; false on timeout or an interrupted poll.</summary>
        static bool Readable(int fd)
        {
            var poll = new Native.PollFd { Fd = fd, Events = Native.PollIn };
            return Native.Poll(ref poll, 1, PollMilliseconds) switch
            {
                0 => false,
                < 0 => Marshal.GetLastPInvokeError() != Native.EINTR,
                _ => true,
            };
        }
    }

    /// <summary>
    /// What stays of a stream beyond the output cap: the last error line and the last line with text. The text is cut before credentials
    /// are removed, so every cut is at whitespace and a fragment that could be a part of a credential is dropped.
    /// </summary>
    sealed class LastLines
    {
        const int MaxLineBytes = 64 * 1024;
        readonly ArrayBufferWriter<byte> _line = new();
        // The rest of the line that crosses the cap is not kept.
        bool _skipping;
        bool _tooLong;
        string? _error;
        string? _text;

        public bool Started { get; private set; }

        public void Add(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> kept)
        {
            if (!Started)
            {
                Started = true;
                _skipping = kept is not [.., (byte)'\n' or (byte)'\r'];
            }
            while (bytes.Length > 0)
            {
                var end = bytes.IndexOfAny((byte)'\n', (byte)'\r');
                var part = end < 0 ? bytes : bytes[..end];
                if (!_skipping)
                {
                    var room = MaxLineBytes - _line.WrittenCount;
                    _tooLong |= part.Length > room;
                    _line.Write(part[..Math.Min(part.Length, room)]);
                }
                if (end < 0) { return; }
                EndLine();
                bytes = bytes[(end + 1)..];
            }
        }

        public string After(ReadOnlySpan<byte> kept)
        {
            EndLine();
            var text = new StringBuilder(Encoding.UTF8.GetString(kept[..WholeWords(kept)])).Append("\n[… output removed …]\n");
            // The last line with text is never before the last error line.
            if (_error is not null && !ReferenceEquals(_error, _text)) { text.Append(_error).Append('\n'); }
            return text.Append(_text).ToString();
        }

        void EndLine()
        {
            var bytes = _line.WrittenSpan;
            var line = Encoding.UTF8.GetString(_tooLong ? bytes[..WholeWords(bytes)] : bytes);
            _line.ResetWrittenCount();
            (_skipping, _tooLong) = (false, false);
            if (string.IsNullOrWhiteSpace(line)) { return; }
            _text = line;
            if (GitReason.IsErrorLine(line)) { _error = line; }
        }

        /// <summary>The length up to the last whitespace; 0 when there is none.</summary>
        static int WholeWords(ReadOnlySpan<byte> bytes) => bytes.LastIndexOfAny(" \t\r\n"u8) + 1;
    }

    static partial class Native
    {
        public const int ThreadTerminate = 0x0001;
        public const short PollIn = 0x0001;
        public const int EINTR = 4;

        [StructLayout(LayoutKind.Sequential)]
        public struct PollFd
        {
            public int Fd;
            public short Events;
            public short Revents;
        }

        [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
        public static partial int Poll(ref PollFd fds, nuint count, int timeout);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool CancelIoEx(SafeHandle file, nint overlapped);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool CancelSynchronousIo(SafeHandle thread);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        public static partial nint OpenThread(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint threadId);

        [LibraryImport("kernel32.dll")]
        public static partial uint GetCurrentThreadId();
    }
}

/// <summary>Why a checkout is not ready. <c>Existing</c>: an earlier workspace existed, and the detail is the check it did not pass.</summary>
public sealed record CheckoutRefusal(bool Existing, string Detail);

/// <summary>Why a job's worktree cannot serve it: a reason code for the job and the failed check for the operator.</summary>
public sealed record WorktreeRefusal(string Reason, string Detail)
{
    /// <summary>The text is complete by itself: a failed turn gets no recovery advice after it.</summary>
    public bool Plain { get; init; }
}

/// <summary>A git validation of an existing checkout did not finish: the checkout is not proven invalid, so the work is retried later.</summary>
public sealed class WorkspaceCheckIncompleteException(string message) : TimeoutException(message);
