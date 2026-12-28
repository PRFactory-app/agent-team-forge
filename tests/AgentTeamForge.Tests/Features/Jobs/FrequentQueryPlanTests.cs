using System.Text.RegularExpressions;
using AgentTeamForge.DAL.Features.External;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Features.Wake;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Tests.Load;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

/// <summary>
/// The daemon runs these queries on a timer or a poll. None of them may read all jobs or events. The check reads the
/// plan of the SQL text that the production method uses, on an empty database (the daemon never runs ANALYZE).
/// </summary>
public sealed class FrequentQueryPlanTests
{
    static readonly Dictionary<string, (string Sql, string[] Aliases)> Cases = new()
    {
        ["expiry"] = (JobStore.ExpiredQueuedSql, ["jobs"]),
        ["claim"] = (JobStore.ClaimCandidatesSql([]), ["jobs", "j", "p", "k", "q"]),
        ["claim with settling jobs"] = (JobStore.ClaimCandidatesSql(["$settling0", "$settling1"]), ["jobs", "j", "p", "k", "q"]),
        ["held count"] = (JobStore.RunningPeerCountSql, ["jobs", "j"]),
        ["session fenced"] = (JobStore.SessionFencedSql, ["jobs", "j"]),
        ["session peers"] = (JobStore.SessionPeers, ["jobs", "j"]),
        ["earlier turn"] = (JobStore.EarlierTurnSql, ["k", "q", "jobs"]),
        ["pending wakes"] = (WakeStore.PendingSql, ["j", "e", "p"]),
        ["pending parks"] = (WakeStore.PendingParksSql, ["j"]),
        // Daily, not frequent: the status index must not replace the lead session index here.
        ["message prune"] = (ExternalMemberStore.PruneMessagesSql(dryRun: false), ["j"]),
        ["codex candidates"] = (JobStore.NativeCandidatesSql("native_codex"), ["j", "e"]),
        ["claude candidates"] = (JobStore.NativeCandidatesSql("native_claude"), ["j", "e"]),
    };

    public static TheoryData<string> Names => new(Cases.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Timed_and_polled_queries_do_not_scan_jobs_or_events(string name)
    {
        var (sql, aliases) = Cases[name];
        using var dir = new TempStateDir();
        JobDatabase.Create(dir.File("jobs.db"), TimeSpan.FromSeconds(1));
        using var db = LoadDatabase.Open(dir.File("jobs.db"));
        using var command = db.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var parameter in Regex.Matches(sql, @"\$\w+").Select(m => m.Value).Distinct(StringComparer.Ordinal))
        {
            command.Parameters.AddWithValue(parameter, "x");
        }
        var plan = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) { plan.Add(reader.GetString(3)); }
        }

        var accesses = plan.Where(row => aliases.Any(a => Regex.IsMatch(row, $@"^(SCAN|SEARCH) {a}( |$)"))).ToList();

        var text = string.Join(Environment.NewLine, plan);
        Assert.True(accesses.Count > 0, text);
        foreach (var row in accesses)
        {
            // A scan of the partial index reads only the fenced jobs.
            Assert.False(row.StartsWith("SCAN ", StringComparison.Ordinal) && !row.EndsWith("INDEX jobs_fenced", StringComparison.Ordinal), text);
            Assert.False(row.Contains("AUTOMATIC", StringComparison.Ordinal), text);
            // A search with only a rowid range reads almost all rows.
            Assert.False(Regex.IsMatch(row, @"INTEGER PRIMARY KEY \(rowid[<>]\?\)$"), text);
            if (name == "message prune") { Assert.Contains("jobs_lead_session", row, StringComparison.Ordinal); }
            if (name == "pending wakes" && Regex.IsMatch(row, @"^\w+ (j|e) "))
            {
                Assert.True(row.Contains("job_id=?", StringComparison.Ordinal), text);
            }
        }
    }
}
