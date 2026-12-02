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
  src/JobScheduler.Dal/        # Connections, Common, Contracts, Consistency, JobDetails, JobOrchestrator, Sharding, DependencyInjection
    Consistency/               # ConsistencyResolver, IReadAfterWriteTracker, MemoryReadAfterWriteTracker, ConsistencyLog
    Sharding/                  # ShardMap, ShardResolver, PartitionKeys, ShardedSqlConnectionFactory
  src/JobScheduler.JobManager/             # BL of Job Manager (UC 1.1): IJobService, validation, JobManagerConsistency
  src/JobScheduler.JobManager.Api/         # PL: minimal API, http://localhost:5101
  src/JobScheduler.JobOrchestrator/        # BL of Job Orchestrator (UC 2.1): snapshot, scheduler and run services, OrchestratorConsistency
  src/JobScheduler.JobOrchestrator.Api/    # PL: minimal API, http://localhost:5102
  tests/JobScheduler.Dal.UnitTests/
  tests/JobScheduler.Dal.IntegrationTests/
  tests/JobScheduler.JobManager.Tests/        # BL and API tests with fakes, no Azure needed
  tests/JobScheduler.JobOrchestrator.Tests/   # BL and API tests with fakes, no Azure needed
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
dotnet test -- --filter-class "JobScheduler.JobManager.Tests.*"
dotnet test -- --filter-class "JobScheduler.JobOrchestrator.Tests.*"
```
Integration tests report **skipped** (not failed) when Azure SQL is not configured. The Job Manager and Job Orchestrator tests use fakes and always run.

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

## Consistency levels
Reads take a `ConsistencyLevel`. The Business Logic chooses it, API consumers never send one. Design and reasons: solution document [§1](../04_04_distrubuted_data_consistency_and_consensus/03-home-task-solution.md#1-consistency-requirements-analysis) and [§2 DAL](../04_04_distrubuted_data_consistency_and_consensus/03-home-task-solution.md#2-data-access-layer).

| Level | Role | Replica |
|---|---|---|
| `Strong` | `ReadWrite` | Primary |
| `Eventual` | `ReadOnly` (`Reporting` for run history) | Readable secondary, HA replica or named replica |
| `ReadAfterWrite` | Resolved per read by `ConsistencyResolver` | Primary while the key is in its window, otherwise as `Eventual` |

- **Window:** `JobSchedulerDal:ReadAfterWrite:CooldownPeriod` (env var `JobSchedulerDal__ReadAfterWrite__CooldownPeriod`), default `00:00:05`. A value of zero or less fails with `OptionsValidationException` when the options are first read (there is no validation on start).
- **Tracker:** `IReadAfterWriteTracker`, registered with `TryAddSingleton` so a host can replace it. The built-in `MemoryReadAfterWriteTracker` uses `IMemoryCache` with the keys `user:{userId:N}` and `job:{jobId:N}`. A successful create, update or soft delete tracks both keys. `IsInCooldown` returns `false` on any store error.
- **Where the BL decides:** `JobManagerConsistency` (get and list job = `ReadAfterWrite`) and `OrchestratorConsistency` (snapshot get and run display = `Eventual`, run decision = `Strong`).
- **Orchestrator reads reject `ReadAfterWrite`:** `IJobScheduleSnapshotRepository.GetAsync` and `IJobRunRepository.GetRunAsync` throw `ArgumentOutOfRangeException` (parameter `requested`) before a connection is requested.

Logs (Debug, logger categories `JobScheduler.*`; the APIs enable them in `appsettings.Development.json`):

| EventId | Source | Template | Shows |
|---|---|---|---|
| 1001 | DAL | `Opened {Database} connection: requested={RequestedRole} effective={EffectiveRole} intent={Intent} target=…` | Where the connection went |
| 1003 | DAL (orchestrator) | `{Operation} jobId=… bucket=… shard=… partition=… role=…` | Shard and partition |
| 1006 | DAL | `{Operation} consistency requested=… effective=… reason=… role=… key=…` | Level asked, level applied, reason (`requested`, `recent-write`, `no-recent-write`, `fixed`), role, tracked key |
| 2001 | Job Manager BL | `{Operation} user=… job=… consistency=…` | The level the BL chose |
| 3001 | Orchestrator BL | `{Operation} job=… run=… consistency=…` | The level the BL chose |
| 3002 | Orchestrator BL (Information) | `TimeOut run=… result={TimedOut\|Skipped}` | Outcome of each overdue candidate |

Both APIs add the scope `Endpoint={DisplayName}` to every line of a request, so a DAL line shows which endpoint caused it. 1006 is written by every repository read method, including both outbox reads (reason `fixed`). Writes do not write it.

## Run the APIs
Both APIs are ASP.NET Core minimal APIs. Design: solution document [§3](../04_04_distrubuted_data_consistency_and_consensus/03-home-task-solution.md#3-business-logic-and-presentation-layer).

| Service | Project | URL | Swagger UI | OpenAPI |
|---|---|---|---|---|
| Job Manager | `src/JobScheduler.JobManager.Api` | `http://localhost:5101` | `/swagger` | `/openapi/v1.json` |
| Job Orchestrator | `src/JobScheduler.JobOrchestrator.Api` | `http://localhost:5102` | `/swagger` | `/openapi/v1.json` |

```bash
az login
dotnet run --project src/JobScheduler.JobManager.Api --launch-profile http
dotnet run --project src/JobScheduler.JobOrchestrator.Api --launch-profile http
```
The `http` profile opens the Swagger UI in Development. Each project also has a `.http` file with one request per endpoint.

- **Configuration:** the same `JobSchedulerDal:*` keys as the integration tests ([step 9 of the Portal guide](infra/azure-sql/README.md)). Keep them in user-secrets, never in `appsettings`. Each API has its own secrets id:
  ```bash
  dotnet user-secrets set "JobSchedulerDal:JobDetails:ConnectionString" "<value>" --project src/JobScheduler.JobManager.Api
  dotnet user-secrets set "JobSchedulerDal:JobOrchestratorShards:0:ConnectionString" "<value>" --project src/JobScheduler.JobOrchestrator.Api
  ```
  Environment variables (`JobSchedulerDal__…`) work too. Authentication is your Entra identity (`DefaultAzureCredential`).
- **Job Manager** needs the header `X-User-Id: <guid>` on every call (demo identity, no JWT). A missing or malformed value returns `400`. The `.http` file uses `11111111-1111-1111-1111-111111111111`.
- **Job Orchestrator** has no user header. Optional settings under `JobOrchestrator:Scheduler`: `ClaimBatchSize` (default `100`, 1–1000) and `RunLease` (default `00:05:00`, above zero). Invalid values fail when the options are first read.
- **Errors:** validation and bad requests return `400`, a duplicate job name `409`, an unknown job, snapshot, run or shard `404`. On the Orchestrator, a run that changed between the read and the CAS returns `409`, and a status transition that is not allowed returns `422`; both bodies carry the current status.
- **Endpoint rules:** the Job Manager BL requires an absolute `https` endpoint for the job, although the DAL accepts `http` as well. `scheduledFor` on run endpoints must be UTC (`Z`), because it is the partition key.
- **Run status report:** `POST /api/runs/{runId}/status` reads the run on the primary, checks the transition, runs the CAS, and releases the singleton lock on a terminal status. `POST /api/runs/overdue/timeout` lists overdue runs from the replicas and confirms each one with a CAS on the primary.

## Lessons that touched this
| Lesson | What changed | Solution document |
|---|---|---|
| 4.2 Replication | DAL with read/write splitting; job-details Business Critical readable secondary, job-orchestrator Hyperscale HA + named replica | [../04_02_distributed_data_replication/03-home-task-solution.md](../04_02_distributed_data_replication/03-home-task-solution.md) |
| 4.3 Partitioning and sharding | `job-orchestrator` sharded by `JobId` (2 shards, 64 buckets); `JobRun` and `JobRunOutbox` partitioned by day with a maintenance procedure; shard- and partition-aware DAL that logs bucket, shard and partition | [../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md](../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md) |
| 4.4 Consistency and consensus | `ConsistencyLevel` (`Strong`, `Eventual`, `ReadAfterWrite`) replaces `ReadConsistency`; DAL ReadAfterWrite tracker and consistency log 1006; Job Manager and Job Orchestrator Business Logic with minimal APIs and Swagger | [../04_04_distrubuted_data_consistency_and_consensus/03-home-task-solution.md](../04_04_distrubuted_data_consistency_and_consensus/03-home-task-solution.md) |
