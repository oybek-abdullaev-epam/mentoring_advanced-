# db — SQL scripts

T-SQL for the Azure SQL databases — `job-details` (Business Critical, built-in readable secondary) and `job-orchestrator` (Hyperscale serverless, sharded by `JobId` into two shards: `job-orchestrator` = shard 0 and `job-orchestrator-shard-1` = shard 1) — plus replica and sharding verification scripts. The databases are created empty first; the scripts then build everything.

## Order

Per database run `001_schema.sql` first, then `002_seed.sql`:

1. `job-details/001_schema.sql` → `job-details/002_seed.sql`
2. Shard 0 (`job-orchestrator`): `job-orchestrator/001_schema.sql` → `job-orchestrator/002_seed.sql -v FirstBucket=0 LastBucket=31`
3. Shard 1 (`job-orchestrator-shard-1`): `job-orchestrator/001_schema.sql` → `job-orchestrator/002_seed.sql -v FirstBucket=32 LastBucket=63`

The databases are independent (no cross-database FKs), so these can run in any order relative to each other. Both shards get the same schema; the seed script is the same too, and the `-v` bucket range decides which rows a shard receives. A bucket is `JobId.ToByteArray()[15] % 64`, i.e. the last two hex digits of the id (`CAST(SUBSTRING(CAST(JobId AS BINARY(16)), 16, 1) AS INT) % 64` in T-SQL). Running the seed without `-v` fails on purpose.

## Idempotency

Every script can be re-run without error and without changing data:

- Each `CREATE TABLE` is wrapped in `IF OBJECT_ID(N'dbo.X', N'U') IS NULL`; each index in `IF NOT EXISTS (… sys.indexes …)`.
- Each seed `INSERT` is guarded by `NOT EXISTS (SELECT 1 FROM dbo.X WHERE Id = …)` (`JobId` for 1:1 tables), using fixed GUIDs. The orchestrator seed dates are relative to the day of the first run, so a re-run on a later day inserts nothing.
- `dbo.usp_MaintainPartitions` runs at the end of `job-orchestrator/001_schema.sql`, so re-running it on a later day also extends the partition window.
- Every script starts with `SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET NOCOUNT ON;` (required by the filtered indexes).
- RCSI is on by default in Azure SQL Database; the scripts do not toggle it.

## Expected row counts after seed

| Database | Table | Rows |
|---|---|---|
| `job-details` | `Job` | 3 |
| | `JobSchedule` | 3 |
| | `JobLaunchDetails` | 3 |
| | `JobOutbox` | 3 |
| `job-orchestrator` shard 0 (buckets 0–31) | `JobScheduleSnapshot` | 35 |
| | `JobRun` | 66 |
| | `JobRunOutbox` | 34 |
| `job-orchestrator-shard-1` (buckets 32–63) | `JobScheduleSnapshot` | 32 |
| | `JobRun` | 64 |
| | `JobRunOutbox` | 32 |
| Orchestrator total | | 67 / 130 / 66 (263 rows) |

Each seed script ends with a `SELECT` of these counts. Seed `NextRunAt`/`StartAt` is `2099-01-01`, so integration-test claims never pick seed rows.

The orchestrator seed holds the 3 original jobs (buckets 1–3, so shard 0 only) plus 64 jobs, one per bucket. Their 128 runs are spread evenly over 4 daily `JobRun` partitions (today and the 3 days before) and the 66 outbox rows over 2 `JobRunOutbox` partitions (today and yesterday). Seed ids show the bucket in their last two hex digits. `verify-sharding.sql` proves where every row landed.

## How they are applied

You run them by hand with go-`sqlcmd` (Entra auth, no passwords) against the **primary** of each database, in the order above — see steps 6–7 of the [Portal setup guide](../infra/azure-sql/README.md). From `job-scheduler/`:

```bash
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details      --authentication-method ActiveDirectoryDefault -b -i "db/job-details/001_schema.sql"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details      --authentication-method ActiveDirectoryDefault -b -i "db/job-details/002_seed.sql"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator --authentication-method ActiveDirectoryDefault -b -i "db/job-orchestrator/001_schema.sql"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator --authentication-method ActiveDirectoryDefault -b -v FirstBucket=0 LastBucket=31 -i "db/job-orchestrator/002_seed.sql"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -i "db/job-orchestrator/001_schema.sql"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -v FirstBucket=32 LastBucket=63 -i "db/job-orchestrator/002_seed.sql"
```

`$EUS_FQDN` is the logical server (defined in the guide); without `-K ReadOnly` sqlcmd connects to the primary of each database.

The Container Apps deployment adds one more script, `grant-app-identity.sql`. It gives the apps' managed identity `db_datareader` and `db_datawriter` in each database (step 6 of the [Container Apps guide](../infra/azure-container-apps/README.md)):

```bash
for DB in job-details job-orchestrator job-orchestrator-shard-1; do
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d "$DB" --authentication-method ActiveDirectoryDefault -b -v IdentityName=id-jobscheduler-apps -i "db/grant-app-identity.sql"
done
```

## Which script runs against which target

| Script | Primaries (R/W) | job-details BC readable secondary (`-K ReadOnly`) | job-orchestrator HA replica (`-K ReadOnly`) | Named replica (`job-orchestrator-reporting`) |
|---|---|---|---|---|
| `*/001_schema.sql`, `*/002_seed.sql` | yes — only here | never (writes fail with 3906) | never | never |
| `verify-replication.sql` | yes (`READ_WRITE`) | yes (`READ_ONLY`) | yes (`READ_ONLY`) | yes (`READ_ONLY`) |
| `verify-sharding.sql` (with `-v FirstBucket=… LastBucket=…` of the shard) | yes (both shards) | no (`job-details` is not sharded) | yes (read-only) | yes (shard 0 only) |
| `verify-replica-is-readonly.sql` | no (would report `UNEXPECTED`) | yes (expects error 3906) | yes (expects error 3906) | yes (expects error 3906) |
| `grant-app-identity.sql` (with `-v IdentityName=id-jobscheduler-apps`) | yes — `job-details`, `job-orchestrator`, `job-orchestrator-shard-1`; run as the Entra admin | never (writes fail with 3906) | never | never (inherits the user from `job-orchestrator`) |

Seeded rows reach the replicas asynchronously — via asynchronous redo on the BC readable secondary (job-details) and Hyperscale log apply (job-orchestrator) — so replica row counts may lag the primary briefly.

## Verify sharding

Run it on each shard with that shard's bucket range (from `job-scheduler/`). It prints the shard identity, the count of misplaced rows (expected 0 in all three tables), snapshots per bucket, the rows per daily partition for `JobRun` and `JobRunOutbox`, and a check that `$PARTITION` agrees with where the rows are stored (`PartitionCheck` = `OK`):

```bash
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator         --authentication-method ActiveDirectoryDefault -b -v FirstBucket=0  LastBucket=31 -i "db/verify-sharding.sql"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -v FirstBucket=32 LastBucket=63 -i "db/verify-sharding.sql"
```

## Partition maintenance

`dbo.usp_MaintainPartitions` slides the daily window on one shard: it splits 7 days ahead, truncates `JobRun` partitions older than 90 days and `JobRunOutbox` partitions older than 2 days (never one that still has unprocessed rows), and merges the emptied boundaries. It returns one row per action. Run it by hand on each shard primary, or schedule it daily:

```bash
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator         --authentication-method ActiveDirectoryDefault -b -Q "EXEC dbo.usp_MaintainPartitions;"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -Q "EXEC dbo.usp_MaintainPartitions;"
```
