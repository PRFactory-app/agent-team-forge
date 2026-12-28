# The daemon used one CPU core all the time (PRFACTORY-64)

## Result

The load came from database queries that run on a timer or a poll. Each call
read all jobs, and with them their large texts, because no index served the
query. Schema version 42 adds three indexes. Three queries also got a new join
order or a new form.

This cause is **proven for a generated database**. For the production daemon it
is **probable, not proven**, because nobody measured the production state.

| Condition, average of 60 s | CPU before | CPU after | Read before | Read after | Limit (CPU) |
| --- | --- | --- | --- | --- | --- |
| A: no running job | 11.44 % | 0.62 % | 198 MB/s | 0.5 MB/s | < 2 % |
| B: 8 quiet running jobs with relays | 19.82 % | 4.23 % | 208 MB/s | 4.6 MB/s | < 10 % |
| C: a Claude follow-up waits for its session | 42.12 % | 4.71 % | 2,162 MB/s | 6.1 MB/s | none |

CPU is the share of one core. "Read" is `rchar` of `/proc/<pid>/io`: bytes that
the process asked for, from the page cache or from the disk.

"Before" is the released `atf` 0.2.19, which has schema 41. "After" is a Native
AOT build of this change.

The final build (with the message prune correction) was measured again while the
load average of the machine was about 25 on 16 threads: A 1.02 %, B 6.61 % and
C 7.26 %. Those values are also in the limits.

## Cause

Two facts make a scan of `jobs` expensive:

- `status`, `session_id`, `session_fenced` and other short columns are stored
  after large text columns. SQLite reads the overflow pages of a row to get to
  them.
- The daemon opens a new connection for each operation. Each call starts with an
  empty page cache.

The shares below are shares of all bytes that SQLite read in the window.

| Query | Calls/s | A | B | C | Correction |
| --- | --- | --- | --- | --- | --- |
| Unread results for the wake targets (`WakeStore.Pending`) | 0.93 | 43.95 % | 41.77 % | 4.30 % | join order (C1), indexes |
| Expired queued jobs (`ExpireQueued`) | 0.98 | 28.48 % | 27.07 % | 2.69 % | `jobs_status` (C2) |
| Parked jobs to report (`PendingParks`) | 0.93 | 27.05 % | 25.71 % | 2.65 % | `jobs_status` (C2) |
| Claim candidates | 0.93 to 1.00 | 0.21 % | | 3.04 % | new form (C3) |
| Earlier turn of the session | 13.99 (C only) | | | 41.15 % | `jobs_status` (C4) |
| Session fence (`SessionPeers`) | 13.99 (C only) | | | 45.26 % | join order (C5), `jobs_session` |

An empty cell means that the query was not among the largest rows. The
unassigned read bytes were 0.00 %, 0.01 % and 0.37 % of `rchar` for A, B and C.
In B, the queries of the relay polls ran 15 to 31 times each second, but each had
at most 3.1 % of the reads.

## Changes

- Migration 42: `jobs_status ON jobs(status)`, `jobs_session ON jobs(session_id)`
  and the partial index `jobs_fenced ON jobs(job_id) WHERE session_fenced=1`.
- `WakeStore.Pending`: `CROSS JOIN` starts the query at the unread jobs of the
  active targets.
- Claim candidates: the jobs that can hold a session come from the indexes.
- `SessionPeers`: `CROSS JOIN` stops the temporary index over all jobs.
- Daily message prune: `+j.status` keeps the new status index out, because that
  index made this plan worse.

`FrequentQueryPlanTests` reads the query plan of each corrected query. It fails
on a full scan, on a temporary automatic index and on a rowid range search.

To look for other plans that the new indexes change, the statements that the
test suite executed on `jobs` were recorded, and their plans were compared
between schema 41 and 42. The record stopped after 590 s, so it does not cover
the full suite. The message prune above was the only correction from it. The
recovery query for fenced finished jobs now uses `jobs_status` and not a full
scan; it runs only at daemon start.

## Other measurements

| Check | Before | After | Limit |
| --- | --- | --- | --- |
| Submit to start, median of 20 | 34 ms | 34 ms | +100 ms |
| Capacity release to start, median of 20 | 52 ms | 60 ms | +100 ms |
| Message commit to wake, median of 20 | 2,512 ms | 2,435 ms | +100 ms |

In condition B, a job that was submitted after the window started and completed,
and the lead got its wake.

### Web console and PRFactory connector

Condition B with the job list of the console each 5 s and the connector against
a local HTTPS server. Each value is the median of three windows of 60 s. The
runs of the two builds alternated, at a load average of 21 to 33.

| Round | CPU before | CPU after | Read before | Read after |
| --- | --- | --- | --- | --- |
| 1 | 24.84 % | 13.59 % | 217 MB/s | 20 MB/s |
| 2 | 25.76 % | 12.12 % | 222 MB/s | 20 MB/s |

An earlier pair of runs was 9 minutes apart and gave 13.39 % before and 14.39 %
after. Single windows of that pair were between 8 % and 18 %. CPU values on this
machine change much with its load, so compare only runs that alternate.

### Upgrade of a 404.8 MB database

| Step | Time |
| --- | --- |
| Integrity check | 137 ms |
| Backup | 522 ms |
| Migration 42 | 57 ms |
| Complete `atf start` | 870 ms |

All rows of all tables were present and unchanged after the upgrade. The start
time is much less than the 10 s limit of `atf setup`, so the limit stays.
0.2.19 refuses the upgraded database with `storage_SchemaTooNew` and does not
change it.

If the migration fails, the database keeps version 41 and its data, the daemon
does not start, and `atf start` shows the error and the path of the daemon log.

## Method

- Machine: AMD Ryzen AI Max+ 388 (16 threads), 62 GB RAM, Linux
  7.3.10-6-omarchy. The machine was not idle: the daemon of the owner and other
  agent work also ran on it.
- Data: a generated database of 404.8 MB with 6,196 jobs, 351,204 events, 907
  PRFactory documents and 40 wake targets. No state of a real daemon was read.
- Each run used a new state directory, a warm-up of 10 s and a window of 60 s.
- The shares come from a diagnostic build of the code before the correction. It
  counted page cache misses for each statement with `sqlite3_profile` and
  `sqlite3_db_status`. That code is not part of this change. The profiler costs
  CPU, so the CPU values above do not come from it.
- How to run the measurement: [CONTRIBUTING.md](../../CONTRIBUTING.md#load-measurement-linux-explicit).

Each load measurement failed when its precondition was removed: no waiting
follow-up, a stopped PRFactory server, a removed `attempt_started` event, no
active wake registration, two job slots instead of one, and a build that leaves
the database at version 41. The tests for conditions A and B failed on their CPU
limit with 0.2.19.

The approved `plan.md` was not available to the implementer. The work followed
the approved test plan, which describes the corrections C1 to C5.

## Release note

This version adds three indexes to the database (schema 42). 0.2.19 cannot open
the upgraded database. To return to 0.2.19, you need a database backup from
before the upgrade. Before you upgrade, stop the daemon and copy `jobs.db`, and
`jobs.db-wal` and `jobs.db-shm` if they exist. See
[Install and startup](../install.md#upgrade-from-0219-or-older-schema-42).
