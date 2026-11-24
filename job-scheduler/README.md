# job-scheduler

## Purpose
Shared code for the **Online Job Scheduler** used in the mentoring program. It is reused across lessons: each lesson extends the same solution instead of starting a new one. Lesson folders hold only documents and evidence.

## Structure
```
job-scheduler/
  README.md
  .gitignore
  global.json                  # SDK pin + Microsoft.Testing.Platform runner
  Directory.Build.props
  Directory.Packages.props     # central package versions
  JobScheduler.slnx
  db/
    job-details/               # 001_schema.sql, 002_seed.sql
    job-orchestrator/          # 001_schema.sql, 002_seed.sql (seed needs -v FirstBucket=… LastBucket=… per shard)
    verify-replication.sql
    verify-replica-is-readonly.sql
    verify-sharding.sql        # -v FirstBucket=… LastBucket=…: misplaced rows, buckets, partition distribution
  infra/azure-sql/             # README.md — step-by-step Azure Portal setup guide (manual, no IaC)
  src/JobScheduler.Dal/        # Connections, Common, Contracts, JobDetails, JobOrchestrator, Sharding, DependencyInjection
    Sharding/                  # ShardMap, ShardResolver, PartitionKeys, ShardedSqlConnectionFactory
  tests/JobScheduler.Dal.UnitTests/
  tests/JobScheduler.Dal.IntegrationTests/
```

## Prerequisites
- .NET 10 SDK (see `global.json`)
- Azure CLI: `az` (login + read-only checks; resources are created by hand in the Portal)
- go-sqlcmd: `brew install sqlcmd`

## Build & test
Run from this folder:
```bash
dotnet build
dotnet test
# filter (xUnit v3 on Microsoft Testing Platform)
dotnet test -- --filter-class "JobScheduler.Dal.UnitTests.*"
```
Integration tests report **skipped** (not failed) when Azure SQL is not configured.

## Transient-error retry
Every repository method runs through `ISqlConnectionFactory.ExecuteAsync`, which retries transient SQL errors (failover, reconfiguration, replica query termination, deadlock) on a new connection with a [Polly](https://github.com/App-vNext/Polly) exponential backoff. Tune it under `JobSchedulerDal:Retry`:

| Key | Env var | Default |
|---|---|---|
| `JobSchedulerDal:Retry:MaxAttempts` | `JobSchedulerDal__Retry__MaxAttempts` | `5` (`1` disables retry) |
| `JobSchedulerDal:Retry:FirstDelay` | `JobSchedulerDal__Retry__FirstDelay` | `00:00:05` |
| `JobSchedulerDal:Retry:MaxDelay` | `JobSchedulerDal__Retry__MaxDelay` | `00:01:00` |

Each retry logs a Warning with EventId 1002. Writes whose commit outcome is unknown after a dropped connection are reconciled per method (see [§9.3 Retries](../04_02_distributed_data_replication/03-home-task-solution.md#93-retries)).

## Sharding and partitioning
`job-orchestrator` is sharded by `JobId`; inside each shard `JobRun` and `JobRunOutbox` are partitioned by UTC day. `job-details` is not sharded.

- **Bucket rule:** `bucket = JobId.ToByteArray()[15] % 64`, the last two hex digits of the GUID. T-SQL reads the same byte: `CAST(SUBSTRING(CAST(JobId AS BINARY(16)), 16, 1) AS INT) % 64`. Default map: shard 0 (`job-orchestrator`) = buckets 0–31, shard 1 (`job-orchestrator-shard-1`) = buckets 32–63.
- **Configuration:** one entry per shard under `JobSchedulerDal:JobOrchestratorShards:{n}` with `ShardId`, `ConnectionString`, `ReportingDatabase` (optional), `FirstBucket`, `LastBucket`. Environment variables use the usual form, e.g. `JobSchedulerDal__JobOrchestratorShards__1__ConnectionString`. Every bucket 0–63 must be covered exactly once.
- **Legacy fallback:** with no shards configured and `JobSchedulerDal:JobOrchestrator:ConnectionString` set, the DAL runs one shard (id 0, buckets 0–63). Setting both styles is a configuration error that names both keys.
- **Debug logs:** the `JobScheduler.Dal.*` loggers write, at Debug level, EventId 1001 (opened connection, with the shard) and EventId 1003 (every orchestrator operation: `bucket`, `shard`, `partition`, `role`). Warnings: 1004 (a shard failed in the overdue scan), 1005 (a claimed job belongs to another shard). The integration tests print them with `--output Detailed`.
- **Partition maintenance:** `dbo.usp_MaintainPartitions` on each shard (see [`db/README.md`](db/README.md)).

Design: solution document [§4 sharding](../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md#4-sharding-design-job-orchestrator), [§5 partitioning](../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md#5-partitioning-design-inside-each-shard), [§7 configuration](../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md#7-configuration-applied-part-2) and [§8 DAL](../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md#8-data-access-layer-part-3). Setup: [Portal guide](infra/azure-sql/README.md).

## Lessons that touched this
| Lesson | What changed | Solution document |
|---|---|---|
| 4.2 Replication | DAL with read/write splitting; job-details Business Critical readable secondary, job-orchestrator Hyperscale HA + named replica | [../04_02_distributed_data_replication/03-home-task-solution.md](../04_02_distributed_data_replication/03-home-task-solution.md) |
| 4.3 Partitioning and sharding | `job-orchestrator` sharded by `JobId` (2 shards, 64 buckets); `JobRun` and `JobRunOutbox` partitioned by day with a maintenance procedure; shard- and partition-aware DAL that logs bucket, shard and partition | [../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md](../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md) |
