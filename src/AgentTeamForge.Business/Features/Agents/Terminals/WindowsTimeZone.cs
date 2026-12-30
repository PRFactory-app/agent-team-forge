using System.Runtime.InteropServices;

namespace AgentTeamForge.Business.Features.Agents.Terminals;

/// <summary>
/// Looks up an IANA zone name. In invariant globalization mode .NET on Windows cannot translate such a name,
/// so Windows' own ICU does it.
/// </summary>
static partial class WindowsTimeZone
{
    public static TimeZoneInfo Find(string id) =>
        TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? Translate(id) : id);

    /// <summary>The Windows name of the zone, or the name as given when Windows has no translation.</summary>
    static string Translate(string id)
    {
        var windowsId = new char[128];
        try
        {
            var length = GetWindowsTimeZoneId(id, id.Length, windowsId, windowsId.Length, out var status);
            // A status above zero is an ICU error; below zero is only a warning.
            return status <= 0 && length > 0 && length <= windowsId.Length ? new string(windowsId, 0, length) : id;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return id; // Windows before 10 1903 has no icu.dll.
        }
    }

    [LibraryImport("icu.dll", EntryPoint = "ucal_getWindowsTimeZoneID", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetWindowsTimeZoneId(string id, int length, [Out] char[] windowsId, int capacity, out int status);
}
