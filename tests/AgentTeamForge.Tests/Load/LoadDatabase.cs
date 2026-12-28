using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AgentTeamForge.Tests.Load;

/// <summary>
/// Fills an initialized 0.2.19 (schema 41) database to the size of the measured one, and compares table content.
/// Only the load measurements use the generator; no normal test creates this file.
/// </summary>
internal static class LoadDatabase
{
    public const int Jobs = 6_196, Events = 351_204, Documents = 907;
    public const long Bytes = 400L * 1024 * 1024;

    public static SqliteConnection Open(string path, bool readOnly = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            DefaultTimeout = 30,
        }.ToString());
        connection.Open();
        return connection;
    }

    public static long Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public static void Execute(SqliteConnection db, string sql, params (string Name, object? Value)[] values)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) { command.Parameters.AddWithValue(name, value ?? DBNull.Value); }
        command.ExecuteNonQuery();
    }

    public static void Generate(string path)
    {
        using var db = Open(path);
        Assert.Equal(41, Scalar(db, "SELECT max(version) FROM schema_migrations"));
        var random = new Random(64);
        // All dates are less than 20 days old, so the daily prune removes nothing.
        var origin = DateTimeOffset.UtcNow.AddDays(-19);
        string At(double fraction) => origin.AddDays(18 * fraction).ToString("O");

        using var tx = db.BeginTransaction();
        for (var i = 0; i < 40; i++)
        {
            Execute(db, "INSERT INTO wake_targets(target_key,generation,kind,address,secret,home,registered_at) VALUES ($k,1,'pi',$a,'','',$now)",
                ("$k", "pi:" + (900_000 + i)), ("$a", "/nonexistent/pi-wake-" + i), ("$now", At(0)));
            Execute(db, "INSERT INTO lead_sessions(session_id,workspace,binding_key,lead_token,wake_key,updated_at,closed_at) VALUES ($id,'/load/workspace',$b,$t,$w,$now,$closed)",
                ("$id", "lead-" + i), ("$b", "binding-" + i), ("$t", "token-" + i), ("$w", "pi:" + (900_000 + i)), ("$now", At(0.5)),
                ("$closed", i % 2 == 0 ? null : At(0.9)));
        }

        using var job = Prepare(db, """
            INSERT INTO jobs(job_id,principal,team,target_agent,operation,idempotency_key,fingerprint,instruction,options,status,reason_code,result_text,
                accepted_at,updated_at,backend,cwd,parent_job_id,session_id,lead_session_id,requested_parent_job_id)
            VALUES ($id,'local-operator','spike-team',$agent,'submit',$key,$fp,$instruction,'',$status,NULL,$result,$at,$at,$backend,'/load/workspace',$parent,$session,$lead,$parent)
            """, "$id", "$agent", "$key", "$fp", "$instruction", "$status", "$result", "$at", "$backend", "$parent", "$session", "$lead");
        using var intent = Prepare(db, "INSERT INTO dispatch_intents(job_id,state,created_at) VALUES ($id,'attempted',$at)", "$id", "$at");
        using var run = Prepare(db, "INSERT INTO runs(run_id,job_id,generation,correlation,state,started_at,finished_at) VALUES ($run,$id,1,$corr,'completed',$at,$at)",
            "$run", "$id", "$corr", "$at");
        using var wake = Prepare(db, "INSERT INTO wake_jobs(job_id,target_key,read_at) VALUES ($id,$target,$at)", "$id", "$target", "$at");
        using var evt = Prepare(db, "INSERT INTO events(job_id,run_id,kind,created_at) VALUES ($id,$run,$kind,$at)", "$id", "$run", "$kind", "$at");

        var perJob = Events / Jobs;
        var extra = Events - perJob * Jobs;
        for (var i = 0; i < Jobs; i++)
        {
            var id = $"job_load_{i:d6}";
            var at = At((double)i / Jobs);
            var followUp = i % 10 is 7 or 8;
            var lead = i % 40;
            var status = i % 29 == 0 ? "failed" : i % 31 == 0 ? "cancelled" : "completed";
            Run(job, id, "agent-" + i % 200, "key-" + i, "fp-" + i, Text(random, 4_000, 8_000), status, Text(random, 1_000, 4_400), at,
                i % 2 == 0 ? "claude" : "codex", followUp ? $"job_load_{i - 1:d6}" : null,
                "session-" + (followUp ? i - (i % 10 - 6) : i), "lead-" + lead);
            Run(intent, id, at);
            Run(run, "run_load_" + i, id, "corr-" + i, at);
            Run(wake, id, "pi:" + (900_000 + lead), at);
            var count = perJob + (i < extra ? 1 : 0);
            for (var e = 0; e < count; e++)
            {
                Run(evt, id, "run_load_" + i, e == 0 ? "attempt_started" : e == count - 1 ? status : "turn_activity", at);
            }
        }

        using var team = Prepare(db, "INSERT INTO prfactory_teams(server,work_item_id,claimed_json,state,uploaded,created_at,updated_at) VALUES ('https://load.invalid',$id,'{}','completed',1,$at,$at)",
            "$id", "$at");
        using var document = Prepare(db, "INSERT INTO prfactory_artefact_delivery(server,work_item_id,payload) VALUES ('https://load.invalid',$id,$payload)",
            "$id", "$payload");
        for (var i = 0; i < Documents; i++)
        {
            Run(team, "item-" + i, At((double)i / Documents));
            Run(document, "item-" + i, Text(random, 150_000, 170_000));
        }

        // The rest of the measured file: attachment payloads that were already uploaded.
        Execute(db, "INSERT INTO prfactory_attachment_batches(server,work_item_id) VALUES ('https://load.invalid','item-0')");
        for (var i = 0; Scalar(db, "SELECT page_count*page_size FROM pragma_page_count(), pragma_page_size()") < Bytes + 4 * 1024 * 1024; i++)
        {
            var payload = new byte[1024 * 1024];
            random.NextBytes(payload);
            Execute(db, "INSERT INTO prfactory_attachments(server,work_item_id,client_key,content_type,payload,uploaded) VALUES ('https://load.invalid','item-0',$k,'application/octet-stream',$p,1)",
                ("$k", "pad-" + i), ("$p", payload));
        }
        tx.Commit();
        Execute(db, "PRAGMA wal_checkpoint(TRUNCATE)");
    }

    public static void AssertSize(string path)
    {
        using var db = Open(path, readOnly: true);
        Assert.True(Scalar(db, "SELECT count(*) FROM jobs WHERE status IN ('completed','failed','cancelled')") >= 6_000);
        Assert.True(Scalar(db, "SELECT count(*) FROM events") >= 350_000);
        Assert.True(Scalar(db, "SELECT count(*) FROM prfactory_artefact_delivery") >= Documents);
        Assert.True(new FileInfo(path).Length >= Bytes);
    }

    static string Text(Random random, int min, int max)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz     \nåäö";
        return string.Create(random.Next(min, max), random, static (span, r) =>
        {
            for (var i = 0; i < span.Length; i++) { span[i] = alphabet[r.Next(alphabet.Length)]; }
        });
    }

    static SqliteCommand Prepare(SqliteConnection db, string sql, params string[] names)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var name in names) { command.Parameters.Add(new SqliteParameter { ParameterName = name }); }
        return command;
    }

    static void Run(SqliteCommand command, params object?[] values)
    {
        for (var i = 0; i < values.Length; i++) { command.Parameters[i].Value = values[i] ?? DBNull.Value; }
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Row count and hash per table, over column names, value types and rows in rowid order. NULL and empty text differ.
    /// </summary>
    public static SortedDictionary<string, (long Rows, string Hash)> Content(string path, params string[] only)
    {
        using var db = Open(path, readOnly: true);
        var tables = new List<string>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name<>'schema_migrations' ORDER BY name";
            using var reader = command.ExecuteReader();
            while (reader.Read()) { tables.Add(reader.GetString(0)); }
        }

        var result = new SortedDictionary<string, (long, string)>(StringComparer.Ordinal);
        foreach (var table in only.Length == 0 ? tables : [.. only])
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(byte[] bytes)
            {
                hash.AppendData(BitConverter.GetBytes(bytes.Length));
                hash.AppendData(bytes);
            }

            long rows = 0;
            using var command = db.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" ORDER BY rowid";
            using var reader = command.ExecuteReader();
            for (var i = 0; i < reader.FieldCount; i++) { Add(Encoding.UTF8.GetBytes(reader.GetName(i))); }
            while (reader.Read())
            {
                rows++;
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var value = reader.GetValue(i);
                    Add(Encoding.UTF8.GetBytes(value.GetType().Name));
                    Add(value is byte[] blob ? blob : Encoding.UTF8.GetBytes(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""));
                }
            }
            result[table] = (rows, Convert.ToHexString(hash.GetHashAndReset()));
        }
        return result;
    }
}
