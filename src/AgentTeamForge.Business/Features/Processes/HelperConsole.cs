using System.Diagnostics;

namespace AgentTeamForge.Business.Features.Processes;

/// <summary>Whether helper processes of the current async flow start without a console window (Windows).</summary>
public static class HelperConsole
{
    static readonly AsyncLocal<bool> Hidden = new();

    /// <summary>Test seam: sees each helper start after the window policy was applied.</summary>
    internal static readonly AsyncLocal<Action<ProcessStartInfo>?> Starting = new();

    /// <summary>Call inside an async method: the caller's flow is not changed.</summary>
    public static void HideInCurrentFlow() => Hidden.Value = true;

    /// <summary>Outside a marked flow the start information is left as it is.</summary>
    public static void Apply(ProcessStartInfo startInfo)
    {
        if (Hidden.Value) { startInfo.CreateNoWindow = true; }
        Starting.Value?.Invoke(startInfo);
    }
}
