# Manual verification: sharding and partitioning

Checks you run by hand, because agents have no SQL Server or Azure access. One part per ticket, add a new part when a ticket needs manual checks:

| Part | Ticket | Script under test | Sections |
|---|---|---|---|
| A | T01 | `job-scheduler/db/job-orchestrator/001_schema.sql` | 0–7 |
| B | T02 | `job-scheduler/db/job-orchestrator/002_seed.sql`, `job-scheduler/db/verify-sharding.sql` | B0–B9 |
| C | T04–T06 | the DAL (`job-scheduler/src/**`) and `job-scheduler/tests/JobScheduler.Dal.IntegrationTests/**`, run against Azure | C0–C6 |

## Part A: T01, partitioned orchestrator schema

Run them by hand against a **scratch database** first, then repeat steps 1–4 on the real shards.

**Conventions**
- `D` = today's UTC date. Get it with `SELECT CAST(SYSUTCDATETIME() AS DATE);`. Expected dates below are written relative to `D`.
- Run the script with a client that supports `GO` (SSMS, Azure Data Studio, VS Code mssql, `sqlcmd`). The Azure Portal query editor does not handle `GO` batches reliably.
- Each step lists the query and the expected result. Tick the box when it matches, and screenshot the output of steps 2, 3 and 6 if you want evidence for the home task.

## 0. Prepare

- [ ] Create an empty database, e.g. `job-orchestrator-scratch`, on the same server (any tier is fine).
- [ ] Connect to it and run `001_schema.sql`.
  - Expected: no errors. The last statement prints a result set with **no rows** (the first maintenance call has nothing to do).

## 1. Idempotency

- [ ] Run `001_schema.sql` a second time.
  - Expected: no errors, an empty result set at the end, and no object is recreated.
- [ ] Run it a third time, and confirm the output is the same.

## 2. Partition layout

### 2.1 Partition counts
```sql
SELECT OBJECT_NAME(object_id) AS TableName, COUNT(*) AS Partitions
FROM sys.partitions
WHERE object_id IN (OBJECT_ID('dbo.JobRun'), OBJECT_ID('dbo.JobRunOutbox')) AND index_id = 1
GROUP BY object_id;
```
- [ ] Expected: `JobRun` = **99**, `JobRunOutbox` = **11**.

### 2.2 Boundaries
```sql
SELECT f.name AS PartitionFunction, f.fanout AS Partitions,
       MIN(CAST(v.value AS DATETIME2(3))) AS FirstBoundary, MAX(CAST(v.value AS DATETIME2(3))) AS LastBoundary,
       COUNT(*) AS Boundaries
FROM sys.partition_functions f
JOIN sys.partition_range_values v ON v.function_id = f.function_id
GROUP BY f.name, f.fanout;
```
- [ ] `pf_JobRun_Day`: first boundary `D-90 00:00:00`, last `D+7 00:00:00`, 98 boundaries, 99 partitions.
- [ ] `pf_JobRunOutbox_Day`: first `D-2`, last `D+7`, 10 boundaries, 11 partitions.
- [ ] Both are `RANGE RIGHT`:
  ```sql
  SELECT name, boundary_value_on_right FROM sys.partition_functions;
  ```
  - Expected: `1` for both functions.

### 2.3 Schemes use PRIMARY only
```sql
SELECT ps.name AS Scheme, fg.name AS FileGroup, COUNT(*) AS Partitions
FROM sys.partition_schemes ps
JOIN sys.destination_data_spaces dds ON dds.partition_scheme_id = ps.data_space_id
JOIN sys.filegroups fg ON fg.data_space_id = dds.data_space_id
GROUP BY ps.name, fg.name;
```
- [ ] Expected: `ps_JobRun_Day` → `PRIMARY` → 99, `ps_JobRunOutbox_Day` → `PRIMARY` → 11.

### 2.4 Indexes are on the schemes (aligned)
```sql
SELECT OBJECT_NAME(i.object_id) AS TableName, i.name AS IndexName, i.type_desc, i.is_primary_key, i.is_unique,
       i.filter_definition, ds.name AS DataSpace, ds.type_desc AS DataSpaceType
FROM sys.indexes i
JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
WHERE i.object_id IN (OBJECT_ID('dbo.JobRun'), OBJECT_ID('dbo.JobRunOutbox'), OBJECT_ID('dbo.JobScheduleSnapshot'))
ORDER BY TableName, IndexName;
```
- [ ] `JobRun`: `PK_JobRun` (clustered, PK), `UQ_JobRun_JobId_ScheduledFor` (unique) and `IX_JobRun_Overdue` (filter `Status IN (N'Pending', N'Running')`) are all on `ps_JobRun_Day`, type `PARTITION_SCHEME`.
- [ ] `JobRunOutbox`: `PK_JobRunOutbox` (clustered, PK) and `IX_JobRunOutbox_Pending` (filter `ProcessedAt IS NULL`) are on `ps_JobRunOutbox_Day`, type `PARTITION_SCHEME`.
- [ ] `JobScheduleSnapshot`: indexes are on a `ROWS_FILEGROUP` (not partitioned).

### 2.5 Key columns
```sql
SELECT i.name AS IndexName, ic.key_ordinal, c.name AS ColumnName, ic.partition_ordinal
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE i.name IN (N'PK_JobRun', N'PK_JobRunOutbox') AND ic.key_ordinal > 0
ORDER BY i.name, ic.key_ordinal;
```
- [ ] `PK_JobRun`: `Id`, `ScheduledFor`. `PK_JobRunOutbox`: `Id`, `CreatedAt`.

### 2.6 Foreign keys
```sql
SELECT name, OBJECT_NAME(parent_object_id) AS ReferencingTable, OBJECT_NAME(referenced_object_id) AS ReferencedTable
FROM sys.foreign_keys;
```
- [ ] Expected: exactly one row, `FK_JobRun_Snapshot`: `JobRun` → `JobScheduleSnapshot`. There is no `FK_JobRunOutbox_JobRun`.

## 3. Distribution of rows across partitions

Insert two runs on different days and check they land in different partitions. Replace `D` with the literal date, or use the `DATEADD` form shown.

```sql
DECLARE @Job UNIQUEIDENTIFIER = '99999999-0000-0000-0000-0000000000FF';
IF NOT EXISTS (SELECT 1 FROM dbo.JobScheduleSnapshot WHERE JobId = @Job)
  INSERT dbo.JobScheduleSnapshot (JobId, UserId, ConcurrencyMode, ScheduleType, RepeatStepSize, RepeatStepUnit, NextRunAt, LaunchDetails, Status, Version)
  VALUES (@Job, NEWID(), N'Concurrent', N'Recurring', 1, N'Day', '2099-01-01', N'{}', N'Active', 1);

DECLARE @D DATETIME2(3) = CAST(CAST(SYSUTCDATETIME() AS DATE) AS DATETIME2(3));
INSERT dbo.JobRun (Id, JobId, ScheduledFor, Status) VALUES
  (NEWID(), @Job, DATEADD(HOUR, 10, @D),                 N'Succeeded'),  -- today
  (NEWID(), @Job, DATEADD(HOUR, 10, DATEADD(DAY, 1, @D)), N'Pending'),    -- tomorrow
  (NEWID(), @Job, DATEADD(HOUR, 10, DATEADD(DAY, -5, @D)), N'Succeeded'); -- 5 days ago

SELECT $PARTITION.pf_JobRun_Day(ScheduledFor) AS PartitionNumber, CAST(ScheduledFor AS DATE) AS Day, Status
FROM dbo.JobRun ORDER BY PartitionNumber;
```
- [ ] Three rows, three different partition numbers. Partition 1 holds everything before `D-90`, so `D-90` is partition 2 and day `D+k` is partition `92 + k`. Expected: 5 days ago = **87**, today = **92**, tomorrow = **93**.

```sql
SELECT partition_number, rows
FROM sys.partitions
WHERE object_id = OBJECT_ID('dbo.JobRun') AND index_id = 1 AND rows > 0
ORDER BY partition_number;
```
- [ ] Expected: three partitions with `rows = 1` each, matching the numbers above.

## 4. Maintenance procedure

### 4.1 Nothing to do
```sql
EXEC dbo.usp_MaintainPartitions;
```
- [ ] Expected: **zero rows**. The three test rows are inside the window and stay.

### 4.2 Rows older than the window are truncated
```sql
INSERT dbo.JobRun (Id, JobId, ScheduledFor, Status)
VALUES (NEWID(), '99999999-0000-0000-0000-0000000000FF', '2001-01-01', N'Succeeded');

EXEC dbo.usp_MaintainPartitions;
SELECT COUNT(*) AS JobRunRows FROM dbo.JobRun;
```
- [ ] Result set: one row `JobRun | Truncate | D-90 00:00:00 | 1`.
- [ ] `JobRunRows` = **3** (the 2001 row is gone, the three test rows are kept).
- [ ] Run `EXEC dbo.usp_MaintainPartitions;` again: zero rows.

### 4.3 The outbox guard
```sql
INSERT dbo.JobRunOutbox (Id, RunId, EventType, Payload, ScheduledEnqueueAt, CreatedAt)
VALUES (NEWID(), NEWID(), N'ExecuteJob', N'{}', '2001-01-01', '2001-01-01');

EXEC dbo.usp_MaintainPartitions;
SELECT COUNT(*) AS OutboxRows FROM dbo.JobRunOutbox;
```
- [ ] Result set: `JobRunOutbox | SkippedPending | D-2 00:00:00 | 1`.
- [ ] `OutboxRows` = **1** (the unprocessed row is kept).
- [ ] Run again: the same `SkippedPending` row (the guard keeps reporting it until the row is processed).

```sql
UPDATE dbo.JobRunOutbox SET ProcessedAt = SYSUTCDATETIME();
EXEC dbo.usp_MaintainPartitions;
SELECT COUNT(*) AS OutboxRows FROM dbo.JobRunOutbox;
```
- [ ] Result set: `JobRunOutbox | Truncate | D-2 00:00:00 | 1`. `OutboxRows` = **0**.
- [ ] Run again: zero rows.

### 4.4 Sliding the window (scratch database only)

This moves the window forward by 3 days, so do not run it on a database you keep.

```sql
DECLARE @Later DATE = DATEADD(DAY, 3, CAST(SYSUTCDATETIME() AS DATE));
EXEC dbo.usp_MaintainPartitions @UtcToday = @Later;
```
- [ ] Expected rows, in order:
  - `JobRun`: 3 × `Split` with boundaries `D+8`, `D+9`, `D+10`, then 3 × `Merge` with boundaries `D-90`, `D-89`, `D-88`.
  - `JobRunOutbox`: 3 × `Split` (`D+8..D+10`), then 3 × `Merge` (`D-2`, `D-1`, `D`).
- [ ] Re-run the partition counts from 2.1: still **99** and **11**.
- [ ] The test runs are still inside the window, so `SELECT COUNT(*) FROM dbo.JobRun;` is still **3**.
- [ ] Run the same call again: zero rows.

## 5. Re-run on a later day (optional)

If you leave the scratch database for a day or more and then run `001_schema.sql` again:
- [ ] The final result set shows `Split` rows (one per elapsed day) and `Merge` rows for expired boundaries.
- [ ] Partition counts are still 99 and 11.

## 6. Cleanup

```sql
DELETE dbo.JobRun WHERE JobId = '99999999-0000-0000-0000-0000000000FF';
DELETE dbo.JobScheduleSnapshot WHERE JobId = '99999999-0000-0000-0000-0000000000FF';
```
- [ ] Or drop the scratch database.

## 7. On the real shards

Steps 1, 2 and 4.1 are safe on `job-orchestrator` and `job-orchestrator-shard-1`. Skip 4.4 there.
- [ ] Both shards show 99 / 11 partitions and identical index layout (2.4).
- [ ] The scheme names and function names are the same on both shards.

## Part B: T02, shard-aware seed and `verify-sharding.sql`

Run Part A first (at least 0–2) so the schema is in place. Use `sqlcmd` from `job-scheduler/` (the seed needs its `-v` substitution and `GO` handling). Replace `$EUS_FQDN` with the logical server. `D` is today's UTC date, as in Part A.

### B0. Prepare
- [ ] Two empty databases with the schema applied: `job-orchestrator` (shard 0) and `job-orchestrator-shard-1` (shard 1). For a dry run, use two scratch databases instead.
- [ ] `001_schema.sql` ran on both on the **same UTC day** as the seed (the partition numbers in B4 assume the boundaries start at `D-90`; if `001` ran earlier, the numbers shift but the rows per day do not).

### B1. Seed counts
```bash
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator         --authentication-method ActiveDirectoryDefault -b -v FirstBucket=0  LastBucket=31 -i db/job-orchestrator/002_seed.sql
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -v FirstBucket=32 LastBucket=63 -i db/job-orchestrator/002_seed.sql
```
- [ ] Both run without errors. The last result set of each is the count table.

| Shard | `JobScheduleSnapshot` | `JobRun` | `JobRunOutbox` |
|---|---|---|---|
| 0 (`job-orchestrator`) | 35 | 66 | 34 |
| 1 (`job-orchestrator-shard-1`) | 32 | 64 | 32 |
| Total | 67 | 130 | 66 |

- [ ] The counts match the table on both shards. If shard 0 shows 33 outbox rows, the old outbox id prefix `40000000-` is still in the script (it collides with the legacy outbox id of job 1).

### B2. Idempotency
- [ ] Run the same two commands again. No errors, and the counts are unchanged.
- [ ] Optional, on a later day: run them once more. Still no errors, nothing inserted (the ids already exist, even though the relative dates moved).

### B3. Fail-fast
- [ ] Without `-v` (`sqlcmd … -b -i db/job-orchestrator/002_seed.sql`): sqlcmd stops with `'FirstBucket' scripting variable not defined` and inserts nothing.
- [ ] With a bad range, e.g. `-v FirstBucket=40 LastBucket=10` or `LastBucket=64`: the script stops with error 50000 (`FirstBucket and LastBucket must satisfy …`) and inserts nothing.

### B4. `verify-sharding.sql` on each primary
```bash
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator         --authentication-method ActiveDirectoryDefault -b -v FirstBucket=0  LastBucket=31 -i db/verify-sharding.sql
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -v FirstBucket=32 LastBucket=63 -i db/verify-sharding.sql
```
- [ ] **Identity:** `DatabaseName`, `ServerName` and `Updateability = READ_WRITE` are right, and `FirstBucket`/`LastBucket` echo what you passed.
- [ ] **Misplaced rows:** `MisplacedRows = 0` for all three tables. `TotalRows` = 35 / 66 / 34 on shard 0 and 32 / 64 / 32 on shard 1.
- [ ] **Snapshots per bucket:** shard 0 lists buckets 0–31, one snapshot each, except buckets 1, 2 and 3, which have 2 (a new job plus the original job). Shard 1 lists buckets 32–63, one each.
- [ ] **Partition distribution, `JobRun`** (partition `92` is today, as in A3; each partition spans one day, upper boundary = lower + 1 day):

  | Partition | Day | Rows, shard 0 | Rows, shard 1 |
  |---|---|---|---|
  | 89 | D-3 | 16 | 16 |
  | 90 | D-2 | 16 | 16 |
  | 91 | D-1 | 18 | 16 |
  | 92 | D | 16 | 16 |

  (Shard 0 has 2 extra rows on D-1: the original runs.)
- [ ] **Partition distribution, `JobRunOutbox`** (first boundary is `D-2`, so partition 3 is D-1 and partition 4 is D):

  | Partition | Day | Rows, shard 0 | Rows, shard 1 |
  |---|---|---|---|
  | 3 | D-1 | 18 | 16 |
  | 4 | D | 16 | 16 |

- [ ] **Totals:** `JobRun` total 66 / 64 over 4 partitions with rows, `JobRunOutbox` total 34 / 32 over 2. Boundary counts are 98 (`JobRun`) and 10 (`JobRunOutbox`) before any maintenance has slid the window.
- [ ] **Sanity check:** every line has `Match = 1`, and the last result set shows `PartitionCheck = OK`.

### B5. The shard really decides where a job lives
Run on each shard:
```sql
SELECT JobId FROM dbo.JobScheduleSnapshot
WHERE JobId IN ('10000000-0000-0000-0000-000000000001', '20000000-0000-0000-0000-00000000001F',
                '20000000-0000-0000-0000-000000000020', '20000000-0000-0000-0000-00000000003F');
```
- [ ] Shard 0 returns `…0001` (bucket 1) and `…001F` (bucket 31). Shard 1 returns `…0020` (bucket 32) and `…003F` (bucket 63). Neither returns the other's ids.

### B6. Negative check: the verify script catches a wrong range
- [ ] Run `verify-sharding.sql` on shard 0 with `-v FirstBucket=32 LastBucket=63`. Expected `MisplacedRows` = 35 / 66 / 34 (everything is outside that range). Run it with the correct range afterwards.

### B7. Replicas
- [ ] Run `verify-sharding.sql` with `-K ReadOnly` on the HA replica of each shard, and without it on the named replica `job-orchestrator-reporting` (shard 0 range). `Updateability = READ_ONLY`, no write errors, same numbers as the primary (they may lag briefly after the seed).

### B8. Seed and maintenance work together
- [ ] On a primary, `EXEC dbo.usp_MaintainPartitions;` right after the seed returns **zero rows**, and the row counts from B1 do not change (the seed rows are inside both windows).

### B9. Seed content spot checks
Run on each shard:
```sql
SELECT COUNT(*) AS ValidPayloads FROM dbo.JobRunOutbox WHERE ISJSON(Payload) = 1;
SELECT COUNT(*) AS Mismatched
FROM dbo.JobRunOutbox o JOIN dbo.JobRun r ON r.Id = o.RunId
WHERE o.CreatedAt <> r.ScheduledFor OR o.ProcessedAt <> r.ScheduledFor OR o.ScheduledEnqueueAt <> r.ScheduledFor
   OR JSON_VALUE(o.Payload, '$.jobId') <> LOWER(CAST(r.JobId AS VARCHAR(36)));
SELECT TOP 3 JobId, ScheduledFor, Status, Deadline FROM dbo.JobRun ORDER BY ScheduledFor DESC;
```
- [ ] `ValidPayloads` equals the outbox count (34 / 32), `Mismatched` = 0.
- [ ] The original 3 jobs' runs (`30000000-…0001`, `…0002`, shard 0 only) are on D-1 at 02:00:00 and 00:15:00, not on 2026-01-01.

### Evidence to keep for the home task
- [ ] Screenshot of `verify-sharding.sql` output on each shard (B4): identity, misplaced rows, partition distribution, `PartitionCheck`.
- [ ] Screenshot of the count tables from B1.

## Part C: T04–T06, the DAL and its integration tests against Azure

T04 and T05 (shard map, sharded connections, shard- and partition-aware repositories) are covered offline by the unit tests. What only you can do is run the DAL against the real shards: that is T06. Do parts A and B first, on both shards, so the schema and the seed are in place. Run everything from `job-scheduler/`.

### C0. Credentials
- [ ] `az login` is done with the identity that has access to the server (the tests use your Entra identity, no passwords).
- [ ] The old user-secrets of the integration project were **cleared** on 2026-11-24 (the pre-shard connection strings were stale). Check that nothing is left or half-set:
  ```bash
  dotnet user-secrets list --project tests/JobScheduler.Dal.IntegrationTests
  env | grep -i JobSchedulerDal
  ```
  - Expected before you configure: `No secrets configured for this application.` and no `JobSchedulerDal__*` variables.

### C1. Configure the two shards
Set the keys from [infra guide step 9](../../job-scheduler/infra/azure-sql/README.md#9-configure-the-dal) (user-secrets or environment variables, not both for the same key).
- [ ] The list shows these 10 keys and nothing else:
  - `JobSchedulerDal:JobDetails:ConnectionString`
  - `JobSchedulerDal:JobOrchestratorShards:0:` `ShardId` (0), `ConnectionString` (`Database=job-orchestrator`), `ReportingDatabase` (`job-orchestrator-reporting`), `FirstBucket` (0), `LastBucket` (31)
  - `JobSchedulerDal:JobOrchestratorShards:1:` `ShardId` (1), `ConnectionString` (`Database=job-orchestrator-shard-1`), `FirstBucket` (32), `LastBucket` (63)
- [ ] There is **no** legacy `JobSchedulerDal:JobOrchestrator:*` key. Setting it together with `JobOrchestratorShards` is a configuration error that fails the whole test run at start-up with an `InvalidOperationException` naming both keys.

### C2. Offline sanity, before you configure anything
Only valid while the secrets are empty (C0).
```bash
dotnet build
dotnet test
```
- [ ] Build: 0 warnings, 0 errors.
- [ ] Summary: **359 total, 310 passed, 49 skipped, 0 failed**, in about a second, and the skip reason is `Azure SQL not configured`. Anything that takes minutes means some key is set and the tests are trying to reach Azure.

### C3. The full suite against both shards
After C1:
```bash
dotnet test
```
- [ ] **0 failed and 0 skipped.** (With the shards configured, the named-replica and `ShardingTests` cases run too.) Replica-lag tests poll for up to 30 s each, so the run takes a few minutes.
- [ ] If `PartitioningTests.PartitionWindow_CoversTodayAndTheNextSevenDays` fails, its message names the function and shard. That window only reaches `D+7` if `dbo.usp_MaintainPartitions` ran **today** on that shard: run `EXEC dbo.usp_MaintainPartitions;` on it and repeat. This is expected the day after the seed, not a bug.
- [ ] If a test fails, keep its output (`dotnet test -- --output Detailed`) and report it, see the last section.

### C4. Capture the DAL Debug log (guide step 9b)
```bash
dotnet test -- --filter-class "JobScheduler.Dal.IntegrationTests.ShardingTests" --output Detailed 2>&1 | tee "../04_03_distributed_data_partitioning_and_sharding/evidence/dal-shard-routing-log.txt"
```
In the saved file:
- [ ] The test summary shows 5 tests passed, none skipped.
- [ ] **Placement** (`UpsertAsync`): lines for buckets 0, 31, 32 and 63 read `UpsertAsync jobId=… bucket=0 shard=0 partition=none role=ReadWrite`, then `bucket=31 shard=0`, `bucket=32 shard=1`, `bucket=63 shard=1`. The last two hex digits of each `jobId` match the bucket (`00`, `1f`, `20`, `3f`, or the same plus 40, 80 or c0, since only the low 6 bits count).
- [ ] **Claims** (`ClaimDueJobsAsync`): one line per claimed run, with `partition=JobRun@yyyy-MM-dd,JobRunOutbox@yyyy-MM-dd` (in 2001–2002 for these synthetic windows), `shard=0` for the bucket-1 job and `shard=1` for the bucket-33 job.
- [ ] **Overdue fan-out** (`GetOverdueRunsAsync rows=N`): exactly one line per shard, `shard=0` and `shard=1`, both with `partition=JobRun@* role=ReadOnly`.
- [ ] **History** (`GetRunHistoryAsync`): `bucket=33 shard=1 partition=JobRun@* role=Reporting`.
- [ ] **Connections:** `Opened JobOrchestrator/shard-0 connection: …` and `Opened JobOrchestrator/shard-1 connection: …`. The history test opens a Reporting connection on shard 1, which shows `requested=Reporting effective=ReadOnly` (shard 1 has no named replica).
- [ ] To also see a run in **today's** partitions, run `PartitioningTests` and keep its output:
  ```bash
  dotnet test -- --filter-class "JobScheduler.Dal.IntegrationTests.PartitioningTests" --output Detailed
  ```
  - Expected: one `ClaimDueJobsAsync … partition=JobRun@D,JobRunOutbox@D` line with `D` = today's UTC date.

### C5. The tests left nothing behind
Each test deletes the rows it created. On **each** shard primary:
```sql
SELECT (SELECT COUNT(*) FROM dbo.JobScheduleSnapshot) AS Snapshots,
       (SELECT COUNT(*) FROM dbo.JobRun) AS Runs,
       (SELECT COUNT(*) FROM dbo.JobRunOutbox) AS Outbox,
       (SELECT COUNT(*) FROM dbo.JobScheduleSnapshot
         WHERE CAST(JobId AS CHAR(36)) NOT LIKE '10000000-%' AND CAST(JobId AS CHAR(36)) NOT LIKE '20000000-%') AS NonSeedSnapshots;
```
- [ ] Counts equal the B1 table (shard 0: 35 / 66 / 34, shard 1: 32 / 64 / 32), and `NonSeedSnapshots` = 0. A higher number means a failed test left rows behind: delete them by `JobId` (runs, then outbox through `JobRun`, then the snapshot) before you re-run B4.
- [ ] `EXEC dbo.usp_MaintainPartitions;` still returns zero rows.

### C6. Single-database mode still works (optional)
Temporarily replace the shard keys by the legacy ones (`JobSchedulerDal:JobOrchestrator:ConnectionString` and `:ReportingDatabase` pointing at `job-orchestrator`), then `dotnet test`.
- [ ] Everything passes except `ShardingTests`, which are skipped with `Needs two orchestrator shards: …`. Restore the shard keys afterwards.

### Evidence to keep for the home task (part C)
- [ ] `evidence/dal-shard-routing-log.txt` from C4.
- [ ] Screenshot or text of the final `dotnet test` summary from C3.
- [ ] Optional: the `--output Detailed` output of `RoutingTests` (per-shard probes, `Updateability`, and the shard-0 named replica reached by `Reporting`).

## Report back

If any expected value does not match, send me the query and its output. The most likely sources are the exact partition numbers (A3, B4) and the row order in A4.4.

For part C, send the failing test's name with its `--output Detailed` output. The most likely sources are the SQL in `PartitioningTests` (`$PARTITION` and `sys.partition_range_values`), the exact text of the log lines the tests match, and replica lag beyond the 30 s polling limit.
