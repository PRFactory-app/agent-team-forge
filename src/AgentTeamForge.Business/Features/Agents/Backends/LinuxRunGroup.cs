using System.Collections.Concurrent;
using System.Globalization;

namespace AgentTeamForge.Business.Features.Agents.Backends;

/// <summary>Holds the pane shell while an agent starts below it, so the agent and its descendants stay in the run's group.</summary>
internal interface IRunGroup
{
    void Join();
    void Leave();
    bool HasOtherMember();
}

/// <summary>
/// One cgroup v2 per run, named <c>atf-run-&lt;id&gt;</c>. The kernel keeps every descendant in it, also after <c>setsid</c>,
/// a cleared environment or the end of the parent. It sets no controllers and no limits.
/// </summary>
internal sealed class LinuxRunGroup : IRunGroup
{
    const string SystemRoot = "/sys/fs/cgroup";
    static readonly ConcurrentDictionary<string, string> Paths = new(StringComparer.Ordinal);

    /// <summary>Test seam: a cgroup root in which the current cgroup does not exist.</summary>
    internal static readonly AsyncLocal<string?> RootOverride = new();

    readonly string _group, _origin;
    readonly int _pid;

    LinuxRunGroup(string group, string origin, int pid) => (_group, _origin, _pid) = (group, origin, pid);

    /// <summary>The file a process writes its PID to when it joins.</summary>
    public string Members => Path.Combine(_group, "cgroup.procs");

    /// <summary>Makes the group below the cgroup of <paramref name="pid"/>; refuses the launch when that is not possible.</summary>
    public static LinuxRunGroup Create(string id, int pid, string? root = null)
    {
        root ??= RootOverride.Value ?? SystemRoot;
        var cgroup = root;
        try
        {
            var line = File.ReadLines($"/proc/{pid}/cgroup").FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal))
                ?? throw new IOException("the machine has no cgroup v2");
            var origin = Path.Combine(root, line[3..].TrimStart('/'));
            cgroup = origin;
            // The kernel needs write access here to move a process out of this group.
            OpenForWrite(Path.Combine(origin, "cgroup.procs"));
            var group = Path.Combine(origin, "atf-run-" + id);
            Directory.CreateDirectory(group);
            OpenForWrite(Path.Combine(group, "cgroup.procs"));
            Paths[id] = group;
            return new LinuxRunGroup(group, origin, pid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var remedy = pid == Environment.ProcessId ? "Start the daemon with 'atf start' in a systemd user session."
                : "Start Herdr with 'systemd-run --user --scope herdr'.";
            throw new BackendNotStartedException($"the agent was not started: ATF cannot make a process group in {cgroup}: {ex.Message} {remedy}", ex);
        }
    }

    static void OpenForWrite(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
    }

    public void Join()
    {
        try { File.WriteAllText(Members, _pid.ToString(CultureInfo.InvariantCulture)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BackendNotStartedException($"the agent was not started: ATF cannot make a process group in {_group}: {ex.Message}", ex);
        }
    }

    public void Leave()
    {
        try { File.WriteAllText(Path.Combine(_origin, "cgroup.procs"), _pid.ToString(CultureInfo.InvariantCulture)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // The shell has ended.
    }

    public bool HasOtherMember() => Pids(_group).Any(pid => pid != _pid);

    /// <summary>The group of a run; after a daemon restart it is looked up by name.</summary>
    static string? Find(string id)
    {
        if (Paths.TryGetValue(id, out var known)) { return Directory.Exists(known) ? known : null; }
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            return Directory.EnumerateDirectories(SystemRoot, "atf-run-" + id, options).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static List<int> Pids(string group)
    {
        List<int> pids = [];
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (var directory in Directory.EnumerateDirectories(group, "*", options).Prepend(group))
            {
                pids.AddRange(File.ReadAllLines(Path.Combine(directory, "cgroup.procs"))
                    .Select(line => int.Parse(line, CultureInfo.InvariantCulture)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // The group was removed.
        return pids;
    }

    public static List<int> MembersOf(string id) => Find(id) is { } group ? Pids(group) : [];

    /// <summary>Ends every member at once, also a child that starts at the same time.</summary>
    public static void Kill(string id)
    {
        if (Find(id) is not { } group) { return; }
        try { File.WriteAllText(Path.Combine(group, "cgroup.kill"), "1"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Removes the group when it is empty; a member that is still exiting leaves it for the next call.</summary>
    public static void Remove(string id)
    {
        if (Find(id) is not { } group || Pids(group).Count > 0) { return; }
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (var child in Directory.GetDirectories(group, "*", options).OrderByDescending(p => p.Length)) { Directory.Delete(child); }
            Directory.Delete(group);
            Paths.TryRemove(id, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
