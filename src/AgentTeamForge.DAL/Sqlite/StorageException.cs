using Microsoft.Data.Sqlite;

namespace AgentTeamForge.DAL.Sqlite;

public enum StorageFailure
{
    /// <summary>Lock/busy contention, or an existing database that could not be opened; nothing was committed and the caller may retry.</summary>
    Busy,

    /// <summary>Database missing, unreadable, or a write failed; nothing is reported as committed.</summary>
    Unavailable,

    /// <summary>The database was written by a newer schema; it was left untouched.</summary>
    SchemaTooNew,

    /// <summary>SQLite reports the file damaged or not a database; the message carries SQLite's own report.</summary>
    Corrupt,
}

public sealed class StorageException(StorageFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public StorageFailure Failure { get; } = failure;

    /// <summary>For logs: a storage failure's kind plus SQLite's detail; any other fault by type name only.</summary>
    public static string Describe(Exception ex) => ex is StorageException storage ? $"{storage.Failure}: {storage.Message}" : ex.GetType().Name;

    /// <summary>SQLITE_CANTOPEN (14) names the database and what is on disk, because SQLite's own text says neither.</summary>
    internal static StorageException From(SqliteException ex, string? path = null) => ex.SqliteErrorCode switch
    {
        5 or 6 => new StorageException(StorageFailure.Busy, "database busy", ex),
        // SQLITE_CORRUPT and SQLITE_NOTADB: keep SQLite's text so the operator sees what is wrong.
        11 or 26 => new StorageException(StorageFailure.Corrupt, ex.Message, ex),
        // With the file still in place the open is worth another try; a missing file or directory is not.
        14 when path is not null => new StorageException(File.Exists(path) ? StorageFailure.Busy : StorageFailure.Unavailable,
            $"database operation failed: {ex.Message} (extended code {ex.SqliteExtendedErrorCode}; database {path}, "
            + (File.Exists(path) ? "file exists" : Directory.Exists(Path.GetDirectoryName(path)) ? "file missing" : "directory missing") + ")", ex),
        _ => new StorageException(StorageFailure.Unavailable, $"database operation failed: {ex.Message}", ex),
    };
}
