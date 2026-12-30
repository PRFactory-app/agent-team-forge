using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Host.Hosting;
using AgentTeamForge.Tests.Hosting;
using AgentTeamForge.Tests.Load;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Scenarios;

[Trait("Category", "Scenario")]
public sealed class StateIntegrityScenarios
{
    [Fact]
    public async Task Corrupt_database_is_refused_before_ready_keeps_its_backup_and_restores()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        await rig.StartDaemonAsync();
        var accepted = await rig.SubmitAsync("before-damage", "kept in the backup");
        Assert.True(accepted.Ok, accepted.Error);
        await rig.WaitForStatusAsync(accepted.Job!.JobId, JobStatus.Completed);
        Assert.Equal(0, (await rig.RunToExitAsync(["stop", "--state-dir", rig.StateDir])).Exit);
        // A backup taken now holds the job; the next start is treated as a new boot.
        var backups = Path.Combine(rig.StateDir, "backups");
        File.Delete(Path.Combine(backups, "boot-id"));
        await rig.StartDaemonAsync();
        Assert.Equal(0, (await rig.RunToExitAsync(["stop", "--state-dir", rig.StateDir])).Exit);
        var good = Directory.GetFiles(backups, "jobs-*.db").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, good.Length);
        var database = Path.Combine(rig.StateDir, "jobs.db");
        StateIntegrityTests.DamagePages(database);
        File.Delete(Path.Combine(backups, "boot-id"));

        var (exit, _, stderr) = await rig.RunToExitAsync(["daemon", "--state-dir", rig.StateDir]);

        Assert.Equal(70, exit);
        Assert.Contains("storage_corrupt", stderr, StringComparison.Ordinal);
        Assert.Contains(good[^1], stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(" ready pid=", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("OperationCanceledException", stderr, StringComparison.Ordinal);
        Assert.Equal(good, Directory.GetFiles(backups, "jobs-*.db").Order(StringComparer.Ordinal).ToArray());

        // The documented restore: replace the database (and any -wal/-shm) with the newest backup.
        File.Delete(database + "-wal");
        File.Delete(database + "-shm");
        File.Copy(good[^1], database, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(database, StateDirectory.PrivateFile);
        }
        await rig.StartDaemonAsync();
        Assert.Equal(JobStatus.Completed, (await rig.GetAsync(accepted.Job.JobId)).Job!.Status);
    }

    [Fact]
    public async Task Failed_migration_keeps_version_41_and_start_names_the_log()
    {
        using var rig = new SpikeRig();
        await rig.InitAsync();
        await rig.StartDaemonAsync();
        var accepted = await rig.SubmitAsync("before-upgrade", "kept");
        await rig.WaitForStatusAsync(accepted.Job!.JobId, JobStatus.Completed);
        Assert.Equal(0, (await rig.RunToExitAsync(["stop", "--state-dir", rig.StateDir])).Exit);
        var database = Path.Combine(rig.StateDir, "jobs.db");
        using (var db = LoadDatabase.Open(database))
        {
            // Version 42 creates jobs_status first, then fails on this name, so the rollback must remove jobs_status.
            LoadDatabase.Execute(db, """
                DROP INDEX IF EXISTS jobs_status; DROP INDEX IF EXISTS jobs_session; DROP INDEX IF EXISTS jobs_fenced;
                DROP TABLE wake_blocked_notices; DELETE FROM schema_migrations WHERE version=43;
                DELETE FROM schema_migrations WHERE version=42;
                CREATE INDEX jobs_session ON jobs(team);
                """);
        }
        var before = LoadDatabase.Content(database);
        try
        {
            var (startExit, _, startError) = await rig.RunToExitAsync(["start", "--state-dir", rig.StateDir]);
            var (daemonExit, _, daemonError) = await rig.RunToExitAsync(["daemon", "--state-dir", rig.StateDir]);

            Assert.Equal(1, startExit);
            Assert.Contains("jobs_session", startError, StringComparison.Ordinal);
            Assert.Contains(Path.Combine(rig.StateDir, "daemon.log"), startError, StringComparison.Ordinal);
            Assert.Equal(70, daemonExit);
            Assert.DoesNotContain(" ready pid=", daemonError, StringComparison.Ordinal);
            using var check = LoadDatabase.Open(database, readOnly: true);
            Assert.Equal(41, LoadDatabase.Scalar(check, "SELECT max(version) FROM schema_migrations"));
            Assert.Equal(0, LoadDatabase.Scalar(check, "SELECT count(*) FROM sqlite_master WHERE name IN ('jobs_status','jobs_fenced')"));
            Assert.Equal(before, LoadDatabase.Content(database));
            using var free = DaemonLock.TryAcquire(Path.Combine(rig.StateDir, "daemon.lock"));
            Assert.NotNull(free);
        }
        finally
        {
            await rig.RunToExitAsync(["stop", "--state-dir", rig.StateDir]);
        }
    }

    [Fact]
    public async Task Stop_works_on_a_loosened_state_directory_and_names_the_fix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var rig = new SpikeRig();
        await rig.InitAsync();
        var daemon = await rig.StartDaemonAsync();
        File.SetUnixFileMode(rig.StateDir, StateDirectory.PrivateDir | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        try
        {
            var (refusedExit, _, refusedError) = await rig.RunToExitAsync(["client", "list", "--state-dir", rig.StateDir]);
            Assert.Equal(78, refusedExit);
            Assert.Contains($"chmod 700 \"{rig.StateDir}\"", refusedError, StringComparison.Ordinal);

            var (exit, stdout, stderr) = await rig.RunToExitAsync(["stop", "--state-dir", rig.StateDir]);

            Assert.Equal(0, exit);
            Assert.Contains("Stopped daemon", stdout, StringComparison.Ordinal);
            Assert.Contains($"chmod 700 \"{rig.StateDir}\"", stderr, StringComparison.Ordinal);
            Assert.True(daemon.WaitForExit(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            File.SetUnixFileMode(rig.StateDir, StateDirectory.PrivateDir);
        }
    }
}
