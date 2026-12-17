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
    grant-app-identity.sql     # -v IdentityName=…: contained user + db_datareader/db_datawriter for the apps' managed identity (idempotent)
  infra/azure-sql/             # README.md — step-by-step Azure Portal setup guide (manual, no IaC)
  infra/azure-container-apps/  # README.md — Portal guide: Service Bus, managed identity, ACR, Container Apps (manual, no IaC)
  infra/azure-monitoring/      # README.md — Portal guide: Application Insights, Runner metrics, alerts, dashboard (manual, no IaC)
  src/JobScheduler.Dal/        # Connections, Common, Contracts, Consistency, JobDetails, JobOrchestrator, Sharding, DependencyInjection
    Consistency/               # ConsistencyResolver, IReadAfterWriteTracker, MemoryReadAfterWriteTracker, ConsistencyLog
    Sharding/                  # ShardMap, ShardResolver, PartitionKeys, ShardedSqlConnectionFactory
  src/JobScheduler.JobManager/             # BL of Job Manager (UC 1.1): IJobService, validation, JobManagerConsistency
  src/JobScheduler.JobManager.Api/         # PL: minimal API, http://localhost:5101; job outbox relay worker (Workers/); Dockerfile
  src/JobScheduler.JobOrchestrator/        # BL of Job Orchestrator (UC 2.1): snapshot, scheduler and run services, OrchestratorConsistency
  src/JobScheduler.JobOrchestrator.Api/    # PL: minimal API, http://localhost:5102; consumers, claim loop, run outbox relay, stuck-run loop (Workers/); Dockerfile
    Contracts/                 # run history response types, RunHistoryMapper, ProtobufResult
    Protos/                    # run_history.proto (history page in Protobuf, compiled by Grpc.Tools, messages only)
  src/JobScheduler.Messaging/              # Service Bus: options, entity names, message factory, publisher, consumer base, RunStatusMessage
  src/JobScheduler.Runner/                 # Worker Service (no HTTP, no DAL): executes ExecuteJob messages and reports status; RunnerMetrics; Dockerfile
  benchmarks/JobScheduler.Benchmarks/      # console tool: JSON vs Protobuf history (quick, benchmark, http, load); built by dotnet build, no tests
  tests/JobScheduler.Dal.UnitTests/
  tests/JobScheduler.Dal.IntegrationTests/
  tests/JobScheduler.JobManager.Tests/        # BL and API tests with fakes, no Azure needed
  tests/JobScheduler.JobOrchestrator.Tests/   # BL and API tests with fakes, no Azure needed
  tests/JobScheduler.Messaging.Tests/         # no Azure needed
  tests/JobScheduler.Runner.Tests/            # no Azure needed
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
dotnet test -- --filter-class "JobScheduler.Messaging.Tests.*"
dotnet test -- --filter-class "JobScheduler.Runner.Tests.*"
```
Integration tests report **skipped** (not failed) when Azure SQL is not configured. All other tests use fakes and always run; none of them touches Azure or Service Bus.

### Benchmarks
`benchmarks/JobScheduler.Benchmarks` compares the JSON and Protobuf forms of the run history on the API's own mapper, proto types and JSON options. It needs no Azure access: the `http` and `load` modes host the real Job Orchestrator API on Kestrel loopback with fake services. Always run it with `-c Release`; the output header warns when the build is not Release.
```bash
dotnet run -c Release --project benchmarks/JobScheduler.Benchmarks -- quick       # payload bytes and mean (de)serialize time at 100/500/1000 records
dotnet run -c Release --project benchmarks/JobScheduler.Benchmarks -- benchmark   # BenchmarkDotNet with allocations, a few minutes
dotnet run -c Release --project benchmarks/JobScheduler.Benchmarks -- http        # status, content type and body bytes from the real API
dotnet run -c Release --project benchmarks/JobScheduler.Benchmarks -- load        # 1,000 concurrent downloaders, JSON then Protobuf
```
Options: `--out <dir>` also writes `<dir>/<mode>.md`; for `load`, `--users` (default 1000), `--requests-per-user` (default 5) and `--take` (default 1000), e.g. `-- load --users 50 --requests-per-user 2` for a quick smoke run. On macOS the default `kern.ipc.somaxconn` of 128 can reset connections at 1,000 users; raise it (`sudo sysctl -w kern.ipc.somaxconn=2048`) before a full `load` run. The measured results are in [`07-serialization-comparison/docs/`](../07_scaling_Io/07-serialization-comparison/docs/comparison-report.md).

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

Logs (logger categories `JobScheduler.*`; the three hosts log them at Debug when `ASPNETCORE_ENVIRONMENT` / `DOTNET_ENVIRONMENT` is `Development`, through `appsettings.Development.json`). The console shows the EventId in brackets, e.g. `…ClaimLoop[4201]`. Information and Warning lines are always on:

| EventId | Source | Level | Template | Shows |
|---|---|---|---|---|
| 1001 | DAL | Debug | `Opened {Database} connection: requested={RequestedRole} effective={EffectiveRole} intent={Intent} target=…` | Where the connection went |
| 1003 | DAL (orchestrator) | Debug | `{Operation} jobId=… bucket=… shard=… partition=… role=…` | Shard and partition |
| 1006 | DAL | Debug | `{Operation} consistency requested=… effective=… reason=… role=… key=…` | Level asked, level applied, reason (`requested`, `recent-write`, `no-recent-write`, `fixed`), role, tracked key |
| 2001 | Job Manager BL | Debug | `{Operation} user=… job=… consistency=…` | The level the BL chose |
| 3001 | Orchestrator BL | Debug | `{Operation} job=… run=… consistency=…` | The level the BL chose |
| 3002 | Orchestrator BL | Information | `TimeOut run=… result={TimedOut\|Skipped}` | Outcome of each overdue candidate |
| 4001 | Messaging publisher | Debug | `Published {Entity} {Subject} id={MessageId} job={JobId}` | An immediate message was sent |
| 4002 | Messaging publisher | Information | `Scheduled {Entity} {Subject} id={MessageId} job={JobId} at={ScheduledEnqueueAt:o} seq={SequenceNumber}` | An `ExecuteJob` was scheduled (`id` is the run id) |
| 4003 | Messaging publisher | Warning | `Publish failed {Entity} {Subject} id={MessageId}` (with exception) | A send failed; the outbox row stays |
| 4004 | Consumer base | Debug | `Received {Entity} {Subject} id={MessageId} delivery={DeliveryCount}` | A message arrived |
| 4005 | Consumer base | Information | `Settled {Entity} {Subject} id={MessageId} disposition={Disposition} reason={Reason}` | Complete, Abandon or AlreadySettled |
| 4006 | Consumer base | Warning | `Handler failed {Entity} {Subject} id={MessageId} delivery={DeliveryCount}` (with exception) | The handler threw; the message is abandoned |
| 4101 | Job outbox relay | Information | `Relayed job outbox sent={Sent} failed={Failed}` | Only when the batch is not empty |
| 4102 | Job outbox relay | Warning | `Loop {Loop} iteration failed` (with exception) | An iteration failed; the loop continues |
| 4201 | Claim loop | Information | `Claimed shard={ShardId} pending={Pending} lockFailed={LockFailed} lookAhead={LookAhead}` | Only when something was claimed |
| 4202 | Run outbox relay | Information | `Relayed run outbox shard={ShardId} execute={Execute} failed={Failed}` | `execute` = `ExecuteJob` scheduled; `failed` = `JobRunFailed` notifications sent |
| 4203 | Orchestrator loops | Warning | `Loop {Loop} iteration failed shard={ShardId}` (with exception) | `shard=-1` for the stuck-run loop |
| 4204 | Status consumer | Information | `Status event run={RunId} status={Status} outcome={Outcome}` | `Applied`, `AlreadyApplied`, `Late`, `Retry` or `NotFound` |
| 4205 | Snapshot consumer | Warning | `Unexpected subject {Subject} id={MessageId}, abandoning` | A message the consumer does not handle |
| 5001 | Runner | Information | `Run started run={RunId} job={JobId} scheduledFor={ScheduledFor:o} delay={StartDelayMs}ms` | The start delay of a run |
| 5002 | Runner | Warning | `Run skipped, deadline passed run={RunId} deadline={Deadline:o}` | The message arrived too late; no call |
| 5003 | Runner | Information | `Run completed run={RunId} status={Status} http={HttpStatusCode} duration={DurationMs}ms` | The outcome of the HTTP call |
| 5004 | Runner | Error | `RunCompleted not delivered before deadline run={RunId}` | The result could not be reported in time |
| 5005 | Runner | Warning | `ExecuteJob not completed, endpoint not called run={RunId}` | The message lock was lost; the endpoint is not called |

Both APIs add the scope `Endpoint={DisplayName}` to every line of a request, so a DAL line shows which endpoint caused it. The background loops add the scope `Worker={Name}`. Every 40xx message line carries the entity, the subject and the `MessageId`; the publisher lines and the status consumer's scope add the job id. 1006 is written by every repository read method, including both outbox reads (reason `fixed`). Writes do not write it.

## Messaging and workers
Design: solution document [§4](../06_application_scaling/03-home-task-solution.md#4-decision). Azure Service Bus carries four flows, and every producer reads a **transactional outbox**, so no message is lost when the broker is down:

| Entity | Producer | Consumer | Carries |
|---|---|---|---|
| Topic `job-events`, subscription `orchestrator` | Job Manager (job outbox relay) | Orchestrator (snapshot consumer) | `JobCreated` with the full job snapshot |
| Queue `job-execution` | Orchestrator (run outbox relay) | Runner | `ExecuteJob`, **scheduled** for the run's time |
| Queue `job-status` | Runner | Orchestrator (status consumer) | `RunStarted`, `RunCompleted` |
| Topic `job-run-events`, subscription `notification-manager` | Orchestrator (run outbox relay) | none yet (Notification Manager is out of scope) | `JobRunFailed` after `LockFailed`, `Failed` or `TimedOut` |

**`Messaging:Enabled=false` (the default) keeps the APIs exactly as before:** no Service Bus client and no workers are registered. The Runner needs messaging and fails at startup without `Messaging:Enabled=true`.

| Host | Worker | What it does | Runs |
|---|---|---|---|
| Job Manager API | `JobOutboxRelay` | Sends pending `JobOutbox` rows to `job-events`, in order, then marks them processed | Every `OutboxRelay:Interval`; again at once while the batch is full |
| Job Orchestrator API | `SnapshotEventsHandler` | Upserts the snapshot (version-guarded) from `job-events` / `orchestrator` | Per message |
| | `RunStatusHandler` | Applies `RunStarted` / `RunCompleted` from `job-status` through `IRunService.ApplyStatusEventAsync` | Per message |
| | `ClaimLoop` | Claims due runs, including those due within `LookAhead` (`ISchedulerService.ClaimAsync`) | One task per shard, every `ClaimInterval`; again at once while the batch is full |
| | `RunOutboxRelay` | Schedules `ExecuteJob` messages on `job-execution` and sends `JobRunFailed` to `job-run-events` | One task per shard, every `Relay:Interval` |
| | `StuckRunLoop` | Times out overdue runs (`IRunService.TimeOutOverdueAsync`) | Every `StuckRuns:Interval` |
| Runner | `ExecuteJobHandler` | Calls the job's endpoint and reports the result; has no database access | Per message, up to `Runner:MaxConcurrentCalls` at a time |

An exception in one iteration of a loop is logged (4102 or 4203) and the loop goes on after its interval; a loop never crashes the host. In the demo deployment the Job Manager and the Orchestrator run as one replica each, so that one Orchestrator replica runs the loops of every shard.

**Behaviour in short**
- **Look-ahead claim:** a run is claimed up to `LookAhead` before its time, so its `ExecuteJob` can be scheduled on the broker for the exact second. `Deadline = max(ScheduledFor, now) + RunLease`. A Singleton job is claimed early only when its lock is free or expired; otherwise it is claimed when due and becomes `LockFailed`. `LookAhead` of `00:00:00` restores the old "claim when due" behaviour.
- **Failure notifications:** `LockFailed` (at claim), `Failed` and `TimedOut` (at the status change) write a `NotifyFailure` run outbox row in the same transaction; the relay publishes it as `JobRunFailed` (`MessageId` = `{runId}:failed`).
- **Status events:** every event first moves the run to `Running` at the event's `startedAt`, then applies its own status. The occurrence time goes to the DAL as `utcNow`, so `StartedAt` and `FinishedAt` are the Runner's times. `Applied`, `AlreadyApplied` and `Late` complete the message; `Retry` (a CAS conflict) and `NotFound` abandon it.
- **Settlement:** a consumer completes on success and abandons on any exception; the broker redelivers up to the entity's max delivery count and then dead-letters. The Runner completes `ExecuteJob` **before** it calls the endpoint, so a run is called at most once.
- **Message ids and subjects:**

  | Subject | `MessageId` | `CorrelationId` |
  |---|---|---|
  | `JobCreated` (`JobUpdated` and `JobDeleted` take the same path) | outbox row id | job id |
  | `ExecuteJob` | `runId` | `runId` |
  | `RunStarted` / `RunCompleted` | `{runId}:started` / `{runId}:completed` | `runId` |
  | `JobRunFailed` | `{runId}:failed` | `runId` |

  Every message also has the application properties `source` (`job-manager`, `job-orchestrator/shard-{n}`, `runner`), `occurredAt`, `schemaVersion` (`1`) and `jobId`. The relays send the outbox `Payload` as the body unchanged.

**Configuration** (environment variables use `__` for `:`, e.g. `Messaging__Enabled`). Invalid values fail when the options are first read; the Runner checks its own at startup.

| Key | Env var | Default | Rule |
|---|---|---|---|
| `Messaging:Enabled` | `Messaging__Enabled` | `false` | |
| `Messaging:FullyQualifiedNamespace` | `Messaging__FullyQualifiedNamespace` | none | required when enabled, e.g. `sb-…-eus.servicebus.windows.net` |
| `Messaging:Entities:JobEvents` / `JobEventsSubscription` / `JobExecution` / `JobStatus` / `JobRunEvents` | `Messaging__Entities__…` | `job-events` / `orchestrator` / `job-execution` / `job-status` / `job-run-events` | not empty |
| `Messaging:MaxConcurrentCalls` | `Messaging__MaxConcurrentCalls` | `8` | 1–64 (consumers of the APIs) |
| `JobManager:OutboxRelay:Interval` / `BatchSize` | `JobManager__OutboxRelay__Interval` / `…__BatchSize` | `00:00:01` / `100` | above zero / 1–1000 |
| `JobOrchestrator:Scheduler:LookAhead` | `JobOrchestrator__Scheduler__LookAhead` | `00:01:00` | zero to 10 minutes |
| `JobOrchestrator:Scheduler:ClaimInterval` | `JobOrchestrator__Scheduler__ClaimInterval` | `00:00:05` | above zero |
| `JobOrchestrator:Scheduler:ClaimBatchSize` / `RunLease` | `JobOrchestrator__Scheduler__…` | `100` / `00:05:00` | 1–1000 / above zero |
| `JobOrchestrator:Relay:Interval` / `BatchSize` | `JobOrchestrator__Relay__Interval` / `…__BatchSize` | `00:00:01` / `100` | above zero / 1–1000 |
| `JobOrchestrator:StuckRuns:Interval` / `Limit` | `JobOrchestrator__StuckRuns__Interval` / `…__Limit` | `00:00:10` / `1000` | above zero / 1–1000 |
| `Runner:MaxConcurrentCalls` | `Runner__MaxConcurrentCalls` | `16` | 1–64 |
| `Runner:LongRunningThreshold` | `Runner__LongRunningThreshold` | `00:00:30` | above zero; a run longer than this counts in `runner.tasks.long_running` |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | same | none | Runner only; empty = metrics are not exported ([Metrics](#metrics)) |
| (identity) | `AZURE_CLIENT_ID` | none | client id of a user-assigned managed identity; without it `DefaultAzureCredential` uses your `az login` locally |

The identity needs *Azure Service Bus Data Sender* and *Data Receiver* on the namespace (locally, *Data Owner* is simplest). Setup: [Container Apps guide](infra/azure-container-apps/README.md). A demonstration of both use cases with log queries: [demo runbook](../06_application_scaling/04-demo.md).

## Metrics
The Runner records four instruments on the meter **`JobScheduler.Runner`** (`RunnerMetrics`). They have **no tags**, so the number of time series stays fixed. They are recorded once per run, next to log 5003, before `RunCompleted` is published. A skipped run (5002), a run cut short by host shutdown and an abandoned message record nothing.

| Instrument | Kind | Unit | Recorded |
|---|---|---|---|
| `runner.tasks.processed` | Counter | `{task}` | every run whose endpoint call finished, succeeded or failed |
| `runner.tasks.failed` | Counter | `{task}` | the run finished `Failed` (non-2xx, exception, or time-out at the deadline) |
| `runner.tasks.long_running` | Counter | `{task}` | the run took longer than `Runner:LongRunningThreshold` |
| `runner.task.duration` | Histogram | `ms` | start to end of the endpoint call (same value as `duration` in 5003) |

When `APPLICATIONINSIGHTS_CONNECTION_STRING` is set, OpenTelemetry exports **only these metrics** (no traces, no logs) to Application Insights with the Azure Monitor exporter. It authenticates with the same `DefaultAzureCredential` as Service Bus, so the identity needs *Monitoring Metrics Publisher* on the Application Insights resource, which keeps local authentication disabled. Export runs on a background timer and never blocks a run. Without the variable (local runs, tests) nothing is exported. Setup, alerts and dashboard: [monitoring guide](infra/azure-monitoring/README.md).

## Run the services
The two APIs are ASP.NET Core minimal APIs; the Runner is a Worker Service. Design: solution documents [§3 (APIs)](../04_04_distrubuted_data_consistency_and_consensus/03-home-task-solution.md#3-business-logic-and-presentation-layer) and [§4 (processing)](../06_application_scaling/03-home-task-solution.md#4-decision).

| Service | Project | URL | Swagger UI | OpenAPI | Secrets id |
|---|---|---|---|---|---|
| Job Manager | `src/JobScheduler.JobManager.Api` | `http://localhost:5101` | `/swagger` | `/openapi/v1.json` | `job-scheduler-job-manager-api` |
| Job Orchestrator | `src/JobScheduler.JobOrchestrator.Api` | `http://localhost:5102` | `/swagger` | `/openapi/v1.json` | `job-scheduler-job-orchestrator-api` |
| Runner | `src/JobScheduler.Runner` | none (no HTTP) | | | `job-scheduler-runner` |

```bash
az login
dotnet run --project src/JobScheduler.JobManager.Api --launch-profile http
dotnet run --project src/JobScheduler.JobOrchestrator.Api --launch-profile http
dotnet run --project src/JobScheduler.Runner --launch-profile Runner      # needs Messaging:Enabled=true
```
The `http` profile opens the Swagger UI in Development. Each API also has a `.http` file with one request per endpoint. With `Messaging:Enabled` unset, the two APIs run as before and the Runner stops at startup with a message that names the missing key.

- **Configuration:** the same `JobSchedulerDal:*` keys as the integration tests ([step 9 of the Portal guide](infra/azure-sql/README.md)). Keep them in user-secrets, never in `appsettings`. Each host has its own secrets id (table above):
  ```bash
  dotnet user-secrets set "JobSchedulerDal:JobDetails:ConnectionString" "<value>" --project src/JobScheduler.JobManager.Api
  dotnet user-secrets set "JobSchedulerDal:JobOrchestratorShards:0:ConnectionString" "<value>" --project src/JobScheduler.JobOrchestrator.Api
  ```
  Environment variables (`JobSchedulerDal__…`) work too. Authentication is your Entra identity (`DefaultAzureCredential`). The Runner needs no `JobSchedulerDal:*` keys: it does not register the DAL.
- **Messaging:** to run the workers locally, give each of the three hosts the namespace of the [Container Apps guide](infra/azure-container-apps/README.md) (you need *Azure Service Bus Data Owner* on it):
  ```bash
  for P in src/JobScheduler.JobManager.Api src/JobScheduler.JobOrchestrator.Api src/JobScheduler.Runner; do
    dotnet user-secrets set "Messaging:Enabled" "true" --project "$P"
    dotnet user-secrets set "Messaging:FullyQualifiedNamespace" "sb-jobscheduler-<suffix>-eus.servicebus.windows.net" --project "$P"
  done
  ```
  Do not run a local copy of a service while the same service runs in Container Apps against the same namespace unless you want both to take messages.
- **Deployment:** each host project has a `Dockerfile` whose build context is this folder (`az acr build -r <registry> -t runner:v1 -f src/JobScheduler.Runner/Dockerfile .`). The [Container Apps guide](infra/azure-container-apps/README.md) builds the images and creates the three apps by hand; the [demo runbook](../06_application_scaling/04-demo.md) shows both use cases on them.
- **Job Manager** needs the header `X-User-Id: <guid>` on every call (demo identity, no JWT). A missing or malformed value returns `400`. The `.http` file uses `11111111-1111-1111-1111-111111111111`.
- **Job Orchestrator** has no user header. Optional settings under `JobOrchestrator:Scheduler`: `ClaimBatchSize` (default `100`, 1–1000), `RunLease` (default `00:05:00`, above zero), `LookAhead` (default `00:01:00`, zero to 10 minutes) and `ClaimInterval` (default `00:00:05`, above zero); the other keys are in [Messaging and workers](#messaging-and-workers). Invalid values fail when the options are first read.
- **Errors:** validation and bad requests return `400`, a duplicate job name `409`, an unknown job, snapshot, run or shard `404`. On the Orchestrator, a run that changed between the read and the CAS returns `409`, and a status transition that is not allowed returns `422`; both bodies carry the current status.
- **Endpoint rules:** the Job Manager BL requires an absolute `https` endpoint for the job, although the DAL accepts `http` as well. `scheduledFor` on run endpoints must be UTC (`Z`), because it is the partition key.
- **Run history:** `GET /api/jobs/{jobId}/runs?take=20&before=2030-01-01T00:00:00Z` reads the reporting replica (`Eventual`), newest first.
  - `take` is 1–1000 (default 20), otherwise `400`.
  - `before` is a keyset cursor: a UTC timestamp ending with `Z`, otherwise `400`. The page returns `nextBefore` (the `ScheduledFor` of its last run) only when it is full; pass it as `before` to read the next page.
  - The response is JSON by default (`jobId`, `items`, `nextBefore`). `Accept: application/x-protobuf` returns the same page as Protobuf ([`run_history.proto`](src/JobScheduler.JobOrchestrator.Api/Protos/run_history.proto): GUIDs as 16 bytes in big-endian order, times as Unix milliseconds). Every response has `Vary: Accept`. Design and measurements: [solution document](../07_scaling_Io/03-home-task-solution.md).
- **Run status report:** `POST /api/runs/{runId}/status` reads the run on the primary, checks the transition, runs the CAS with the server clock as the occurrence time, and releases the singleton lock on a terminal status. A `Failed` or `TimedOut` status also writes the `NotifyFailure` outbox row of the same transaction. The status consumer uses the same path with the Runner's times (`ApplyStatusEventAsync`). `POST /api/runs/overdue/timeout` lists overdue runs from the replicas and confirms each one with a CAS on the primary. `POST /api/shards/{shardId}/claims` runs one claim (including the look-ahead) on a shard by hand; the claim loop does the same every `ClaimInterval`.

## Lessons that touched this
| Lesson | What changed | Solution document |
|---|---|---|
| 4.2 Replication | DAL with read/write splitting; job-details Business Critical readable secondary, job-orchestrator Hyperscale HA + named replica | [../04_02_distributed_data_replication/03-home-task-solution.md](../04_02_distributed_data_replication/03-home-task-solution.md) |
| 4.3 Partitioning and sharding | `job-orchestrator` sharded by `JobId` (2 shards, 64 buckets); `JobRun` and `JobRunOutbox` partitioned by day with a maintenance procedure; shard- and partition-aware DAL that logs bucket, shard and partition | [../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md](../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md) |
| 4.4 Consistency and consensus | `ConsistencyLevel` (`Strong`, `Eventual`, `ReadAfterWrite`) replaces `ReadConsistency`; DAL ReadAfterWrite tracker and consistency log 1006; Job Manager and Job Orchestrator Business Logic with minimal APIs and Swagger | [../04_04_distrubuted_data_consistency_and_consensus/03-home-task-solution.md](../04_04_distrubuted_data_consistency_and_consensus/03-home-task-solution.md) |
| 6 Application scaling | Event-driven UC 1.1 and hybrid UC 2.1 on Azure Service Bus: `JobScheduler.Messaging`, background workers in both APIs (outbox relays, consumers, claim loop with a 60 s look-ahead, stuck-run loop), the `JobScheduler.Runner` worker service, failure outbox rows (`LockFailed`, `Failed`, `TimedOut`), Dockerfiles and a Container Apps guide | [../06_application_scaling/03-home-task-solution.md](../06_application_scaling/03-home-task-solution.md) |
| 7 IO layer scaling | Run history for 1,000 concurrent downloaders: keyset paging (`before`, `nextBefore`, `take` 1–1000), a lean shared response shape, Protobuf on the same route through `Accept: application/x-protobuf` (`Vary: Accept`), `run_history.proto`, and the `JobScheduler.Benchmarks` measurement tool | [../07_scaling_Io/03-home-task-solution.md](../07_scaling_Io/03-home-task-solution.md) |
| 8 Logging and monitoring | Runner custom metrics (`runner.tasks.processed`, `.failed`, `.long_running`, `runner.task.duration`) exported to Application Insights; `Runner:LongRunningThreshold`; a Portal guide for alerts and a dashboard | none (evidence only): [monitoring guide](infra/azure-monitoring/README.md), [screenshots](../08_logging_and_monitoring/evidence/) |
