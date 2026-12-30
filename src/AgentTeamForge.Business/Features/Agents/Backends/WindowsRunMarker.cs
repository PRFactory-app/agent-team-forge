using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentTeamForge.Business.Features.Agents.Backends;

/// <summary>
/// Finds the processes of a run that its Job Object does not hold: Windows starts the programs of a packaged application (the
/// PowerShell 7 from the Store) outside the Job Object of the caller. They still inherit the random run marker in their
/// environment. A process whose environment cannot be read is not counted: it is another user's or an elevated one.
/// </summary>
internal static unsafe partial class WindowsRunMarker
{
    const uint Terminate = 0x1, VmRead = 0x10, QueryLimited = 0x1000;

    /// <summary>The processes that carry one of the markers.</summary>
    public static List<int> Find(IReadOnlyCollection<string> markers)
    {
        List<int> found = [];
        if (markers.Count == 0 || nint.Size != 8) { return found; }
        foreach (var process in Process.GetProcesses())
        {
            var pid = process.Id;
            process.Dispose();
            if (pid == Environment.ProcessId) { continue; }
            var handle = OpenProcess(VmRead | QueryLimited, false, pid);
            if (handle == 0) { continue; }
            if (Carries(handle, markers)) { found.Add(pid); }
            WindowsRunJobs.CloseHandle(handle);
        }
        return found;
    }

    /// <summary>Ends each process that carries a marker. The marker is read on the handle that ends it, never by PID alone.</summary>
    public static void End(IReadOnlyCollection<string> markers)
    {
        foreach (var pid in Find(markers))
        {
            var handle = OpenProcess(Terminate | VmRead | QueryLimited, false, pid);
            if (handle == 0) { continue; }
            if (Carries(handle, markers)) { TerminateProcess(handle, 1); }
            WindowsRunJobs.CloseHandle(handle);
        }
    }

    static bool Carries(nint process, IReadOnlyCollection<string> markers)
    {
        // 64-bit layout: PROCESS_BASIC_INFORMATION.PebBaseAddress, PEB.ProcessParameters, then Environment and its size.
        const int pebAt = 1, parametersAt = 0x20, environmentAt = 0x80, sizeAt = 0x3F0, largest = 1 << 20;
        var basic = stackalloc nint[6];
        if (NtQueryInformationProcess(process, 0, basic, 6 * sizeof(nint), 0) != 0) { return false; }
        if (!Read(process, basic[pebAt] + parametersAt, out var parameters)
            || !Read(process, parameters + environmentAt, out var environment)
            || !Read(process, parameters + sizeAt, out var size)
            || size is <= 0 or > largest)
        {
            return false;
        }
        var block = new char[(int)size / sizeof(char)];
        fixed (char* pointer = block)
        {
            if (!ReadProcessMemory(process, environment, pointer, block.Length * sizeof(char), 0)) { return false; }
        }
        var entries = new string(block).Split('\0');
        return markers.Any(marker => entries.Contains($"{OrphanedBackendProcess.Marker}={marker}", StringComparer.OrdinalIgnoreCase));
    }

    static bool Read(nint process, nint address, out nint value)
    {
        nint read = 0;
        var ok = ReadProcessMemory(process, address, &read, sizeof(nint), 0);
        value = read;
        return ok;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadProcessMemory(nint process, nint address, void* buffer, nint size, nint read);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, uint exitCode);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(nint process, int infoClass, void* information, int length, nint returned);
}
