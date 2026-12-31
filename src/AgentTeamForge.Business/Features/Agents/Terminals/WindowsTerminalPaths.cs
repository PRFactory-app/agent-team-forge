namespace AgentTeamForge.Business.Features.Agents.Terminals;

/// <summary>Windows Terminal is MSIX-packaged; its tabs see a virtualized AppData\Local.</summary>
public static class WindowsTerminalPaths
{
    public static bool CannotRead(string path)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (localAppData.Length == 0)
        {
            return false;
        }
        var root = Path.TrimEndingDirectorySeparator(localAppData);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
