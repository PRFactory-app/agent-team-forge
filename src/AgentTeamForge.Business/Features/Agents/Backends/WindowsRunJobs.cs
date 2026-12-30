using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentTeamForge.Business.Features.Agents.Backends;

/// <summary>
/// One Windows Job Object per run. It holds the agent and every descendant, also one that lost its parent. It has no limit, so
/// the processes do not end when the daemon stops.
/// </summary>
internal static partial class WindowsRunJobs
{
    static readonly ConcurrentDictionary<string, nint> Jobs = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, bool> Ended = new(StringComparer.Ordinal);

    /// <summary>Puts a suspended process in a new job before it can start a child.</summary>
    public static void Assign(string id, Process process)
    {
        var job = CreateJobObject(0, null);
        if (job == 0) { throw new Win32Exception(); }
        if (!AssignProcessToJobObject(job, process.SafeHandle.DangerousGetHandle()))
        {
            var error = new Win32Exception();
            CloseHandle(job);
            throw error;
        }
        Jobs[id] = job;
        Ended.TryRemove(id, out _);
    }

    public static void Terminate(string id)
    {
        if (Jobs.TryGetValue(id, out var job)) { TerminateJobObject(job, 1); }
    }

    public static List<int> MembersOf(string id)
    {
        if (!Jobs.TryGetValue(id, out var job)) { return []; }
        var pids = Pids(job) ?? throw new InvalidOperationException("the Job Object of the agent cannot be read");
        if (pids.Count == 0 && Jobs.TryRemove(id, out var emptied))
        {
            Ended[id] = true;
            CloseHandle(emptied);
        }
        return pids;
    }

    /// <summary>Whether every process of the run is proven gone. A run of an earlier daemon has no proof.</summary>
    public static bool IsEnded(string id) => MembersOf(id).Count == 0 && Ended.ContainsKey(id);

    /// <summary>Opens a named job that another process made; 0 when there is none.</summary>
    public static nint Open(string name) => OpenJobObject(0x1F001F, false, name);

    public static void Terminate(nint job) => TerminateJobObject(job, 1);

    public static void Close(nint job) => CloseHandle(job);

    /// <summary>The process ids in the job, or null when it cannot be read.</summary>
    public static unsafe List<int>? Pids(nint job)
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
    private static partial nint CreateJobObject(nint attributes, string? name);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenJobObject(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, string name);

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
    private static partial bool CloseHandle(nint handle);
}
