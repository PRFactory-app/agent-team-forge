using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentTeamForge.Business.Features.Agents.Backends;

/// <summary>What the Job Object of a run proves. None: no proof. Unreadable: there is one, but it cannot be read.</summary>
internal enum RunProof { None, Ended, Live, Unreadable }

internal sealed record RunCheck(RunProof Proof, IReadOnlyList<string> Processes);

/// <summary>
/// One Windows Job Object per run. It holds the agent and every descendant, also one that lost its parent. It has no limit, so
/// the processes do not end when the daemon stops. The daemon keeps the handle in memory, so a run of an earlier daemon has no proof.
/// A program that Windows starts outside the Job Object is found by the run marker (<see cref="WindowsRunMarker"/>).
/// </summary>
internal static partial class WindowsRunJobs
{
    const nint Ended = 0, Unreadable = -1;
    const uint AllAccess = 0x1F001F;
    static readonly TimeSpan EndWait = TimeSpan.FromSeconds(5);
    static readonly Lock Gate = new();
    static readonly Dictionary<string, nint> Jobs = new(StringComparer.Ordinal);

    // The value of the run marker in the environment of the processes of each run.
    static readonly Dictionary<string, string> Markers = new(StringComparer.Ordinal);

    // Test seams. They follow the caller's execution context, so parallel tests do not see each other.
    internal static readonly AsyncLocal<Func<nint>?> CreateSeam = new();
    internal static readonly AsyncLocal<Func<int, string?>?> NameSeam = new();

    /// <summary>
    /// Starts an agent. On Windows it is put in a new Job Object before it runs any code; when that is not possible it starts
    /// without proof. The proof never makes a start fail.
    /// </summary>
    public static Process? Start(ProcessStartInfo info, string correlation, Func<nint>? createJob = null)
    {
        if (!OperatingSystem.IsWindows()) { return Process.Start(info); }
        var job = (createJob ?? CreateSeam.Value ?? (static () => CreateJobObject(0, null)))();
        if (job == 0) { return Process.Start(info); }
        Process? process = null;
        try
        {
            info.StartSuspended = true;
            process = Process.Start(info);
            if (process is not null)
            {
                if (AssignProcessToJobObject(job, process.SafeHandle.DangerousGetHandle()))
                {
                    lock (Gate) { (Jobs[correlation], Markers[correlation]) = (job, correlation); }
                    job = 0;
                }
                process.SafeHandle.Resume();
                return process;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // No code of the agent has run: end the suspended process and start it as before.
            Forget(correlation);
            if (process is not null)
            {
                try { process.Kill(); }
                catch (Exception kill) when (kill is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                process.Dispose();
            }
        }
        finally
        {
            if (job != 0) { CloseHandle(job); }
        }
        info.StartSuspended = false;
        return Process.Start(info);
    }

    /// <summary>Takes the named Job Object that a tab wrapper made, only when the verified wrapper is in it.</summary>
    public static void Adopt(string correlation, string name, int wrapperPid, string marker)
    {
        const int fileNotFound = 2;
        var job = OpenJobObject(AllAccess, false, name);
        if (job == 0)
        {
            if (Marshal.GetLastPInvokeError() != fileNotFound) { Replace(correlation, Unreadable); }
            return;
        }
        if (Pids(job) is { } pids && !pids.Contains(wrapperPid))
        {
            CloseHandle(job);
            return;
        }
        lock (Gate)
        {
            Replace(correlation, job);
            Markers[correlation] = marker;
        }
    }

    public static bool Has(string correlation)
    {
        lock (Gate) { return Jobs.ContainsKey(correlation); }
    }

    /// <summary>The combined proof of several runs: Unreadable before Live, before None, before Ended. No run is no proof.</summary>
    public static RunCheck Check(IEnumerable<string> correlations)
    {
        List<string> processes = [];
        var (any, none, live, unreadable) = (false, false, false, false);
        lock (Gate)
        {
            List<(string Correlation, nint Job, List<int> Pids)> open = [];
            foreach (var correlation in correlations)
            {
                any = true;
                if (!Jobs.TryGetValue(correlation, out var job)) { none = true; continue; }
                if (job == Ended) { continue; }
                if (job == Unreadable || Pids(job) is not { } pids) { unreadable = true; continue; }
                open.Add((correlation, job, pids));
            }
            foreach (var (correlation, job, pids) in Outside(open))
            {
                if (pids.Count == 0) { Release(correlation, job); continue; }
                live = true;
                processes.AddRange(pids.Select(Describe));
            }
        }
        var proof = unreadable ? RunProof.Unreadable : live ? RunProof.Live : none || !any ? RunProof.None : RunProof.Ended;
        return new(proof, processes);
    }

    /// <summary>Adds to each run the marked processes that its Job Object does not hold.</summary>
    static List<(string Correlation, nint Job, List<int> Pids)> Outside(List<(string Correlation, nint Job, List<int> Pids)> runs)
    {
        foreach (var (correlation, _, pids) in runs)
        {
            if (Markers.TryGetValue(correlation, out var marker)) { pids.AddRange(WindowsRunMarker.Find([marker]).Except(pids).ToList()); }
        }
        return runs;
    }

    /// <summary>Ends every process in the Job Objects of these runs and waits for the lists to become empty.</summary>
    public static RunCheck End(IReadOnlyCollection<string> correlations)
    {
        List<string> markers = [];
        lock (Gate)
        {
            foreach (var correlation in correlations)
            {
                // The marked processes of a run are ended only when its Job Object can be ended.
                if (Jobs.TryGetValue(correlation, out var job) && job is not (Ended or Unreadable) && TerminateJobObject(job, 1)
                    && Markers.TryGetValue(correlation, out var marker))
                {
                    markers.Add(marker);
                }
            }
        }
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * EndWait.TotalSeconds);
        while (true)
        {
            WindowsRunMarker.End(markers);
            var check = Check(correlations);
            if (check.Proof != RunProof.Live || Stopwatch.GetTimestamp() >= deadline) { return check; }
            Thread.Sleep(50);
        }
    }

    /// <summary>Closes the handle of every Job Object whose processes have ended. Ends nothing.</summary>
    public static void CloseEnded()
    {
        lock (Gate)
        {
            // Only a run with an empty Job Object needs the scan of the processes.
            List<(string Correlation, nint Job, List<int> Pids)> empty = [];
            foreach (var (correlation, job) in Jobs.Where(j => j.Value is not (Ended or Unreadable)))
            {
                if (Pids(job) is { Count: 0 } pids) { empty.Add((correlation, job, pids)); }
            }
            foreach (var (correlation, job, pids) in Outside(empty))
            {
                if (pids.Count == 0) { Release(correlation, job); }
            }
        }
    }

    /// <summary>Drops the entry and closes its handle, as the end of the daemon does.</summary>
    internal static void Forget(string correlation)
    {
        lock (Gate)
        {
            Close(correlation);
            Markers.Remove(correlation);
        }
    }

    internal static void Replace(string correlation, nint job)
    {
        lock (Gate)
        {
            Close(correlation);
            Jobs[correlation] = job;
        }
    }

    static void Close(string correlation)
    {
        if (Jobs.Remove(correlation, out var job) && job is not (Ended or Unreadable)) { CloseHandle(job); }
    }

    static void Release(string correlation, nint job)
    {
        Jobs[correlation] = Ended;
        CloseHandle(job);
    }

    static string Describe(int pid)
    {
        try
        {
            if (NameSeam.Value is { } name)
            {
                return name(pid) is { } seam ? $"{seam} (PID {pid})" : $"PID {pid}";
            }
            using var process = Process.GetProcessById(pid);
            return $"{process.ProcessName} (PID {pid})";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return $"PID {pid}"; }
    }

    /// <summary>The process ids in the job, or null when it cannot be read.</summary>
    static unsafe List<int>? Pids(nint job)
    {
        const int basicProcessIdList = 3, moreData = 234;
        for (var capacity = 64; capacity <= 1 << 16; capacity *= 4)
        {
            // Two 32-bit counts, then one pointer-sized id per process.
            var buffer = new byte[8 + capacity * nint.Size];
            fixed (byte* pointer = buffer)
            {
                if (QueryInformationJobObject(job, basicProcessIdList, pointer, (uint)buffer.Length, 0))
                {
                    var count = ((uint*)pointer)[1];
                    var ids = (nint*)(pointer + 8);
                    List<int> pids = [];
                    for (var i = 0; i < count; i++) { pids.Add((int)ids[i]); }
                    return pids;
                }
            }
            if (Marshal.GetLastPInvokeError() != moreData) { return null; }
        }
        return null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateJobObject(nint attributes, string? name);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint OpenJobObject(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, string name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryInformationJobObject(nint job, int infoClass, void* information, uint length, nint returned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(nint handle);
}
