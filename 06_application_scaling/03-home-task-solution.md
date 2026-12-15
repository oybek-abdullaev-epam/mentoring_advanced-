# Application Scaling: Batch and Stream Processing

**Platform:** Azure. **Scope:** UC 1.1 Create a New Job, UC 2.1 Execute a Job At a Scheduled Time.

This document describes the batch and stream processing strategy for both use cases: the processing model, the events and batch triggers, the consumer services, and the messaging infrastructure.

## 1. Context

### 1.1 The system

The Online Job Scheduler lets users define jobs that call an external HTTP endpoint once or on a recurring schedule. Two services are in scope, plus the workers that execute runs:

| Component | Responsibility | Data it owns |
|---|---|---|
| **Job Manager** | Accepts, validates and stores job definitions | `job-details` (Azure SQL): `Job`, `JobSchedule`, `JobLaunchDetails`, `JobOutbox` |
| **Job Orchestrator** | Keeps its own copy (snapshot) of every job, decides when a run is due, tracks run status, holds the singleton lock | `job-orchestrator` (Azure SQL Hyperscale, 2 shards by `JobId`): `JobScheduleSnapshot`, `JobRun`, `JobRunOutbox` |
| **Runner** | Executes one run: calls the job's external endpoint and reports the result | `job-outputs` (Cosmos DB): output and logs per run |
| Notification Manager | Tells users about failed runs (UC 3.2) | Out of scope here; only its input is defined |

Each service reads and writes only its own data. Runners never read the Orchestrator's database.

### 1.2 Mechanisms already in place

These are given, and this design builds on them:

- **Transactional outbox.** A job write and its `JobOutbox` row commit in one transaction. A run claim and its `JobRunOutbox` row commit in one transaction. Something must deliver those rows; that is decided here.
- **Versioned snapshot.** Every job has a `Version`, incremented on each change. The Orchestrator applies a snapshot only if its version is newer than the stored one, so duplicates and reordering are harmless.
- **Claim.** A due job is claimed in one transaction:
  - the job's next run time (`NextRunAt`) is advanced, or a one-time job becomes inactive;
  - for a singleton job, the lock is taken (`CurrentRunId`, `LockedUntil`), or the run is recorded as `LockFailed`;
  - a `JobRun` row and an outbox row are inserted.

  Rows are read with `UPDLOCK, READPAST`. `UQ(JobId, ScheduledFor)` stops the same run from being claimed twice, in batches of up to 100.
- **Run state machine.** Each transition is a compare-and-set (CAS) on the current status. Terminal states are never overwritten:
  - `Pending → Running`, `Cancelled` or `TimedOut`
  - `Running → Succeeded`, `Failed`, `TimedOut` or `Cancelled`
  - `LockFailed` is terminal from the start.
- **Singleton lock.** The lock is a lease that expires at the run's deadline. Only the owning run can release it.
- **Run lease.** A run must finish within 5 minutes of its start (its `Deadline`). A stuck-run scan nominates overdue runs from read replicas. Each candidate is confirmed with a CAS to `TimedOut` on the primary.
- **Sharding.** `job-orchestrator` is split into 2 shards by `JobId`. Each shard has one leader for claiming, elected with an Azure Blob Storage lease. Any operation that carries `JobId` is routed to the right shard.
- **Missed runs.** After an outage a recurring job runs once for the missed slot, then jumps to the next future slot.

### 1.3 Load

| Figure | Value |
|---|---|
| Users / active jobs | 100,000 / 1,000,000 |
| Job writes (create, edit, delete) | 40,000 a day: 0.5/s average, 5/s peak, 50/s design |
| Runs | 10,000,000 a day: 116/s average |
| Top-of-the-hour burst | About 208,000 runs due within 40 s of `:00`, ≈5,000 runs/s |
| Claim throughput | Estimated ≈250 runs/s per shard leader with the current row-by-row claim |
| Message body size | 0.5–3 KB typical |

### 1.4 The problem

Two flows need a processing model and a transport:
1. **UC 1.1:** a new job in `job-details` must reach the Orchestrator's snapshot so it can be scheduled.
2. **UC 2.1:** a due job must become a run, be executed by a Runner at the scheduled time, and have its status recorded. A failure must be handed on for notification.

## 2. Decision drivers

1. **On time:** a run starts within seconds of its scheduled time, including during the top-of-the-hour burst.
2. **No lost and no doubled work:** a created job is always scheduled, and an external endpoint is not called twice for one run. Endpoints may not be idempotent.
3. **Independent availability:** creating a job must not depend on the Orchestrator. Scheduled runs must not depend on Job Manager.
4. **Horizontal scale:** execution scales with the number of due runs, and one slow endpoint must not delay other runs.
5. **Managed Azure services,** with Entra ID authentication and no self-hosted brokers.
6. **Operability:** failures are visible (dead letters, metrics, traces) and recoverable without data repair.

## 3. Considered options

**Processing model**
- A. Pure batch: periodic jobs select and execute work.
- B. Pure stream: every step is driven by events.
- C. **Hybrid:** time-triggered micro-batches select work, and per-item messages execute and report it.

**Transport for the UC 1.1 hand-off**
- A. A direct REST call from an outbox relay to the Orchestrator.
- B. **A publish-subscribe topic** fed by the outbox relay.

**When to claim a run**
- A. When it is due (`NextRunAt <= now`), published for immediate delivery.
- B. **With a look-ahead window** (`NextRunAt <= now + window`), published as a scheduled message.
- C. All future occurrences scheduled in the broker up front.

**Broker**
- **Azure Service Bus**, Azure Event Hubs / Apache Kafka, RabbitMQ, Azure Storage Queues, Azure Event Grid.

## 4. Decision

### 4.1 Summary

| Use case | Processing model | Trigger | Messages | Consumers |
|---|---|---|---|---|
| UC 1.1 | **Real-time, event-driven** | HTTP request, then the transactional outbox | `JobCreated` event on topic `job-events` | Orchestrator snapshot consumer |
| UC 2.1 | **Hybrid:** a time-triggered micro-batch selects the work; a per-run message stream executes and reports it | Per-shard claim timer every 5 s with a 60 s look-ahead; stuck-run timer every 10 s | `ExecuteJob` command (scheduled) on queue `job-execution`; `RunStarted` / `RunCompleted` on queue `job-status`; `JobRunFailed` event on topic `job-run-events` | Runner, Orchestrator status consumer, Notification Manager (subscription only) |

- **Broker:** Azure Service Bus. Standard tier outside production, Premium in production. Commands go to queues, events go to topics.
- **Delivery:** at least once, end to end. Every producer writes through an outbox, and every consumer is idempotent. The external HTTP call of a run is made **at most once per run**.

### 4.2 Processing model

| Criterion | UC 1.1 | UC 2.1 |
|---|---|---|
| What starts the work | A user action | **Time** (the schedule) |
| Volume | 0.5/s average, 50/s design | 116 runs/s average, 5,000 runs/s burst |
| Expected latency | The job is scheduled within seconds | The run starts at its time, within seconds |
| Unit of work | One job | One run. Runs are independent; an external call takes seconds to minutes. |
| Input | Unbounded, one event at a time | The due set is bounded per time window; execution is unbounded |
| History or replay needed | No. The snapshot is the state. | No. `JobRun` is the state. |

**UC 1.1 → real-time, event-driven.**
- The volume is tiny, so batching gains no throughput. It only adds latency: a job created a minute before its start could miss its first run.
- A create is a fact the Orchestrator reacts to. Job Manager needs no answer, so the hand-off is asynchronous and eventually consistent by design.
- The outbox relay polls `JobOutbox` every second and reads up to 100 rows. That is how the event is published reliably, not batch processing. A job reaches the snapshot in about 1–2 s.

**UC 2.1 → hybrid.**
- **Selecting work is batch.** Nothing emits an event when a job becomes due. The trigger is the clock, and "which jobs are due" is a range query on `NextRunAt`. A timer per shard runs it as micro-batches (up to 100 runs per transaction, repeated until the window is empty). Batches spread the commit cost, which is the limit at the burst.
- **Executing and reporting is a stream.** Each run becomes one `ExecuteJob` message. Runners consume them as competing consumers, so parallelism follows the queue length. Each run reports back with status events, which are applied one by one with a CAS. Batching execution would make every run in a batch wait for the slowest endpoint, and failures still have to be isolated per run.
- **Housekeeping is batch:** the stuck-run scan, and the daily partition maintenance and outbox purge, which this design leaves unchanged.

**Not adopted:**

| Option | Why not |
|---|---|
| Pure stream for UC 2.1 ("job due" events) | Something still has to produce the event at the right time. That is either the claim timer (this decision) or scheduling every future occurrence in the broker. Scheduling ahead cannot follow edits and deletes of recurring jobs and grows without limit. |
| Pure batch for UC 2.1 (Runners poll for due runs) | Runners would need access to the Orchestrator's database, polling would load the shard primaries, and per-run retry and dead-lettering would have to be built by hand. |
| Lambda or Kappa architecture | They answer analytics questions over a stream. These use cases have none. |
| Event sourcing | Snapshot and run rows are the state, guarded by CAS and unique keys. Events integrate services and are not the source of truth. Rebuilding state from an event log adds an event store and replay logic with no gain. Events are still immutable and versioned (§4.5). |

### 4.3 Batch triggers and frequency

| Trigger | Where | Cadence | Batch | Action | Read consistency |
|---|---|---|---|---|---|
| **Claim timer**, one per shard | Orchestrator, shard leader (Blob lease `scheduler-leader-shard-{n}`) | Every **5 s**, repeated until a batch comes back short | 100 runs per transaction | Claim the runs due within the look-ahead window | Primary only |
| **Run outbox relay**, one per shard | Orchestrator, same shard leader | Without pause while rows are pending, otherwise every 1 s | Up to 100 rows, sent to Service Bus as one batch | Publish `ExecuteJob` and `JobRunFailed`; store the sequence number; mark processed | Primary only |
| **Job outbox relay** | Job Manager, one active instance (Blob lease `job-outbox-relay`) | Same as the run relay | Up to 100 rows | Publish `JobCreated`; mark processed | Primary only |
| **Stuck-run timer** | Orchestrator, one active instance (Blob lease `stuck-run-monitor`) | Every **10 s** | Up to 1,000 candidates | Nominate overdue runs on replicas; confirm each `TimedOut` with a CAS on the primary | Replicas nominate, primary confirms |
| Partition maintenance and purge | Per shard | Daily | Whole partitions | Drop expired days; never drop unsent outbox rows | n/a |

Running a timer only on the lease holder saves work; it is not what makes the system correct. Two claimers or relays that overlap during a handover are already safe (`UPDLOCK, READPAST`, `UQ(JobId, ScheduledFor)`, duplicate detection).

### 4.4 Look-ahead claim

**Decision:** each claim tick takes the runs due within the next **60 s** and publishes them as Service Bus scheduled messages with `ScheduledEnqueueTimeUtc = ScheduledFor`. Service Bus releases each message at its run time.

Why:
- **The claim leaves the critical path.** A late claim (burst, slow batch, leader failover) no longer means a late run, as long as it is less than 60 s late.
- **It covers a leader failover.** A Blob lease is taken over in about 30 s, which is less than the window.
- **It spreads the top-of-the-hour claim load.** The required claim rate is the burst size divided by (look-ahead + spread):

  | Look-ahead | Claim rate, both shards | Per shard |
  |---|---|---|
  | 0 s (claim when due) | 208,000 ÷ 40 s ≈ 5,200 runs/s | 2,600 |
  | **60 s** | 208,000 ÷ 100 s ≈ 2,100 runs/s | 1,050 |
  | 300 s | 208,000 ÷ 340 s ≈ 610 runs/s | 305 |

  At ≈250 runs/s per leader, the look-ahead alone is not enough at full load: the claim also has to become set-based. The look-ahead makes that target 2.5× smaller. The window is configurable and is tuned after a load test.

Rules that keep it safe:

| Rule | Why |
|---|---|
| `Deadline = ScheduledFor + run lease` (5 min), not claim time + lease | A run claimed 60 s early would otherwise lose 60 s of its lease and could be timed out before it starts |
| A **singleton** job is claimed early only when its lock is free. If the lock is held, the job waits until it is due and is then claimed normally (lock or `LockFailed`). | The previous run may still finish before the next one is due. An early claim would record a `LockFailed` that need not happen. |
| An edit applies from the **first occurrence not yet claimed**. An occurrence already claimed (at most 60 s ahead) runs as claimed. | Its `ExecuteJob` already carries the old launch details. Cancelling scheduled messages on edit or delete belongs to the edit and delete use cases. |
| A missed slot runs once, then the schedule jumps forward. A past `ScheduledFor` gives immediate delivery. | Unchanged missed-run policy |

### 4.5 Messages

#### Common rules

- **Encoding:** JSON body in camelCase.
- **Metadata in Service Bus message properties,** so routing, filters and tracing never need to parse the body:

  | Property | Kind | Value |
  |---|---|---|
  | `MessageId` | Built-in | The idempotency key, per message below. Used by duplicate detection. |
  | `Subject` | Built-in | Message type, e.g. `JobCreated`. Used by subscription filters. |
  | `ContentType` | Built-in | `application/json` |
  | `CorrelationId` | Built-in | Id of the request or claim that started the flow |
  | `source` | Application | `job-manager`, `job-orchestrator/shard-{n}` or `runner` |
  | `occurredAt` | Application | UTC time of the fact |
  | `schemaVersion` | Application | `1` |
  | `jobId` | Application | Always present, for filters and logs |
  | `Diagnostic-Id` | Application, set by the Azure SDK | W3C `traceparent`: one distributed trace across services |

  No envelope standard (such as CloudEvents) is used. Every producer and consumer is internal and uses the Azure SDK, so a standard would only rename these properties. It becomes worth adopting if events have to leave the system, for example through Event Grid.

- **Immutable:** a message describes a fact or a command at one point in time and is never changed. A newer state is a new message, with a higher `version` or a later status.
- **Schema evolution:** fields are only added. Consumers ignore unknown fields. A breaking change gets a new `schemaVersion`, and both versions are consumed during the rollout.
- **Claim-check:** a body above **64 KB** goes to the Blob container `message-payloads`. The message then carries `payloadRef` (URI, SHA-256, size) instead. Typical bodies are far below this. Blob lifecycle rules delete payloads after 14 days.
- **Secrets:** `launchDetails.headers` may hold API tokens. Service Bus and Blob Storage encrypt them at rest and use TLS in transit. Replacing them with Key Vault references is a follow-up.

#### `JobCreated` (event)

| | |
|---|---|
| Purpose | Tell the Orchestrator a job exists and carry the full snapshot (event-carried state transfer), so it never has to call Job Manager |
| Producer | Job outbox relay |
| Entity | Topic `job-events`, subscription `orchestrator` |
| `MessageId` | Outbox row id |
| Ordering | Not needed: the snapshot applies only a newer `version` |
| Reserved | `JobUpdated`, `JobDeleted`: same body and topic, for the edit and delete use cases |

```json
{
  "jobId": "6f1c…",
  "userId": "1111…",
  "version": 1,
  "status": "Active",
  "concurrencyMode": "Singleton",
  "scheduleType": "Recurring",
  "startAt": "2026-12-11T09:00:00Z",
  "repeatStepSize": 15,
  "repeatStepUnit": "Minute",
  "launchDetails": { "endpoint": "https://api.example.com/sync", "httpMethod": "POST", "headers": "{…}", "payload": "{…}" }
}
```

#### `ExecuteJob` (command)

| | |
|---|---|
| Purpose | Ask one Runner to execute one run at its scheduled time |
| Producer | Run outbox relay of the owning shard |
| Entity | Queue `job-execution` (point-to-point) |
| `MessageId` | `runId` |
| Delivery time | `ScheduledEnqueueTimeUtc = scheduledFor`. The returned sequence number is stored on the run, so the message can be cancelled. |
| Expiry | The Runner refuses to start after `deadline`; this check is authoritative. The message TTL is housekeeping (§4.7). |

```json
{
  "runId": "a7e2…",
  "jobId": "6f1c…",
  "scheduledFor": "2026-12-11T09:15:00Z",
  "deadline": "2026-12-11T09:20:00Z",
  "launchDetails": { "endpoint": "https://api.example.com/sync", "httpMethod": "POST", "headers": "{…}", "payload": "{…}" }
}
```
`jobId` and `scheduledFor` are echoed in every later message, so it reaches the right shard and date partition.

#### `RunStarted` and `RunCompleted` (status events)

| | `RunStarted` | `RunCompleted` |
|---|---|---|
| Purpose | The Runner took the run: `Pending → Running` | Final outcome: `Succeeded` or `Failed`; releases the singleton lock |
| Producer | Runner | Runner |
| Entity | Queue `job-status` | Queue `job-status` |
| `MessageId` | `{runId}:started` | `{runId}:completed` |

```json
{
  "runId": "a7e2…",
  "jobId": "6f1c…",
  "scheduledFor": "2026-12-11T09:15:00Z",
  "status": "Failed",
  "startedAt": "2026-12-11T09:15:00.412Z",
  "finishedAt": "2026-12-11T09:15:03.020Z",
  "httpStatusCode": 503,
  "errorSummary": "Service Unavailable (truncated to 1 KB)"
}
```
`RunStarted` has the same shape with `status = Running`, and without `finishedAt`, `httpStatusCode` or `errorSummary`.

**Ordering without sessions.** Without sessions, Service Bus can deliver `RunCompleted` before `RunStarted`, and the state machine does not allow `Pending → Succeeded`. So `RunCompleted` **is self-sufficient**, because it carries `startedAt`:
- If the run is still `Pending`, the consumer applies `Pending → Running` and then `Running → terminal`, both as CAS.
- A `RunStarted` that arrives after a terminal status changes nothing.

The Runner's timestamps are stored, not the consumer's clock. History then shows when the run executed, and start delay (`startedAt − scheduledFor`) can be measured.

#### `JobRunFailed` (event)

| | |
|---|---|
| Purpose | A run ended badly. This is the input for user notifications. |
| Producer | Run outbox relay. Its outbox row is written in the same transaction as `LockFailed` (claim), `Failed` (status consumer) or `TimedOut` (stuck-run timer). |
| Entity | Topic `job-run-events`, subscription `notification-manager` |
| `MessageId` | `{runId}:failed` |

```json
{
  "runId": "a7e2…",
  "jobId": "6f1c…",
  "userId": "1111…",
  "scheduledFor": "2026-12-11T09:15:00Z",
  "status": "TimedOut",
  "errorSummary": "No status before deadline",
  "occurredAt": "2026-12-11T09:20:07Z"
}
```
`userId` is copied from the snapshot in the same transaction, so the consumer needs no lookup in another service.

#### Volumes

| Message | Per day | Average | Burst | Typical size |
|---|---|---|---|---|
| `JobCreated` (+ reserved edit and delete events) | 40,000 | 0.5/s | 5/s | 3 KB |
| `ExecuteJob` | 10M | 116/s | Sent during the look-ahead; **5,000/s released** at `:00` | 3 KB |
| `RunStarted` + `RunCompleted` | 20M | 230/s | ≈5,000/s started; completions spread by run time | 0.5 KB |
| `JobRunFailed` | ≈200,000 (assumed 2% of runs) | 2/s | Follows outages of target endpoints | 0.5 KB |
| **Total** | **≈30M** | **≈350/s** | **≈10,000–15,000/s** | ≈40 GB/day |

### 4.6 Flows

```mermaid
flowchart LR
  subgraph JM["Job Manager (Container Apps)"]
    API1["Create job API"]
    JREL["Job outbox relay"]
  end
  JD[("job-details<br/>Job + JobOutbox")]
  subgraph SB["Azure Service Bus namespace"]
    TJE{{"topic job-events"}}
    SJE["sub orchestrator"]
    QEX[["queue job-execution<br/>(scheduled messages)"]]
    QST[["queue job-status"]]
    TRE{{"topic job-run-events"}}
    SNM["sub notification-manager"]
  end
  subgraph JO["Job Orchestrator (Container Apps)"]
    SNAP["Snapshot consumer"]
    LEAD["Shard leader n:<br/>claim timer + run outbox relay"]
    STAT["Status consumer"]
    MON["Stuck-run timer"]
  end
  SH[("job-orchestrator shards<br/>Snapshot, JobRun, JobRunOutbox")]
  RUN["Runner<br/>(Azure Functions)"]
  EXT["External HTTP endpoint"]
  NM["Notification Manager<br/>(out of scope)"]
  BLOB[("Blob Storage<br/>leases, message payloads")]

  API1 -->|"one transaction"| JD
  JREL -->|"read pending"| JD
  JREL -->|"JobCreated"| TJE
  TJE --> SJE --> SNAP
  SNAP -->|"version-guarded upsert"| SH
  LEAD -->|"claim, outbox"| SH
  LEAD -->|"ExecuteJob, scheduled"| QEX
  LEAD -->|"JobRunFailed"| TRE
  QEX --> RUN
  RUN --> EXT
  RUN -->|"RunStarted, RunCompleted"| QST
  QST --> STAT
  STAT -->|"CAS, lock release, failure outbox"| SH
  MON -->|"nominate on replicas, CAS on primary"| SH
  TRE --> SNM --> NM
  LEAD -.->|"lease"| BLOB
  JREL -.->|"lease"| BLOB
  RUN -.->|"claim-check"| BLOB
```

**UC 1.1: Create a New Job**

```mermaid
sequenceDiagram
  participant U as User
  participant JM as Job Manager API
  participant JD as job-details primary
  participant R as Job outbox relay
  participant T as topic job-events
  participant C as Snapshot consumer
  participant S as Owning shard primary
  U->>JM: create job
  JM->>JD: Job, JobSchedule, JobLaunchDetails, JobOutbox (one transaction)
  JM-->>U: 201 Created
  loop every 1 s
    R->>JD: pending outbox rows
  end
  R->>T: JobCreated (MessageId = outbox id)
  R->>JD: mark processed
  T->>C: deliver (subscription orchestrator)
  C->>S: upsert snapshot if version is newer
  C->>T: complete
```

- The user's response does not depend on the broker or the Orchestrator. Both may be down, and the create still succeeds.
- If the relay crashes between sending and marking, it re-sends the row with the same `MessageId`. Duplicate detection drops it, and the version guard ignores anything that gets through.

**UC 2.1: Execute a Job At a Scheduled Time**

```mermaid
sequenceDiagram
  participant L as Shard leader (timer, relay)
  participant S as Shard primary
  participant Q as queue job-execution
  participant RN as Runner
  participant X as External endpoint
  participant QS as queue job-status
  participant C as Status consumer
  participant T as topic job-run-events
  L->>S: claim runs due within 60 s (advance NextRunAt, lock, JobRun, outbox)
  L->>S: pending run outbox rows
  L->>Q: ExecuteJob, ScheduledEnqueueTime = ScheduledFor (MessageId = RunId)
  Q-->>L: sequence number
  L->>S: store sequence number, mark processed
  Note over Q: held until ScheduledFor
  Q->>RN: deliver ExecuteJob
  RN->>RN: Deadline passed? then complete and stop
  RN->>QS: RunStarted
  RN->>Q: complete (before the external call)
  RN->>X: HTTP call (Idempotency-Key = RunId)
  X-->>RN: response
  RN->>QS: RunCompleted (Succeeded or Failed, with StartedAt)
  QS->>C: RunStarted, RunCompleted
  C->>S: CAS Pending→Running→terminal, release lock
  C->>S: on Failed: failure outbox row (same transaction)
  L->>T: JobRunFailed (via the run outbox relay)
```

- Scheduled runs keep firing while the Orchestrator is down, because the messages are already in Service Bus. Status messages wait in `job-status` until it comes back.
- `LockFailed` (claim) and `TimedOut` (stuck-run timer) write the same failure outbox row, so every failure reaches `job-run-events` the same way.

### 4.7 Messaging infrastructure

#### Broker selection

| Need | Azure Service Bus | Event Hubs / Kafka | RabbitMQ | Storage Queues | Event Grid |
|---|---|---|---|---|---|
| Deliver at a set time, and cancel it | **Yes**: scheduled messages, cancel by sequence number | No | Plugin, no cancel | Visibility delay, no cancel | No |
| Settle each message, so one slow call blocks nothing else | **Yes**: peek-lock, complete, abandon | No: offset per partition; a slow message blocks its partition | Yes | Yes | Push with retries |
| Dead-letter queue | **Built in** | Must be built | DLX, configured | Poison queue, by hand | Dead-letter to Blob |
| Duplicate detection by `MessageId` | **Built in** | Idempotent producer only | No | No | No |
| Publish-subscribe | **Topics and subscriptions with filters** | Consumer groups | Exchanges | No | Yes |
| Replay of history | No (not needed) | **Yes** | No | No | No |
| Managed on Azure with Entra ID and private endpoints | **Yes** | Yes (Event Hubs) | No, self-hosted | Yes | Yes |

**Decision: Azure Service Bus for all four flows.**
- It is the only option that covers scheduled delivery, per-message settlement, dead-lettering and duplicate detection without custom code.
- One broker means one operating model, one set of metrics and one access model.
- An event streaming platform solves problems these use cases do not have (ordered replay, high-volume telemetry). It would also let one slow external call hold up every run behind it in the same partition. It remains the candidate for streaming run outputs to analytics later.

#### Topology

| Entity | Kind | Why | Producer | Consumers |
|---|---|---|---|---|
| `job-events` | Topic | An event that more consumers will want (cache invalidation, audit) | Job outbox relay | Subscription `orchestrator` |
| `job-execution` | Queue | A command with exactly one handler; Runners compete for it | Run outbox relays | Runner |
| `job-status` | Queue | Reports to one owner | Runner | Orchestrator status consumer |
| `job-run-events` | Topic | An event: notifications now, analytics later | Run outbox relays | Subscription `notification-manager` |

- **Commands go to queues, events go to topics.**
- **One set of entities for all shards.** Every message carries `jobId`, and the receiving side routes by it. Queues per shard were rejected: they double the entities and consumers, and they help only if one shard's message traffic had to be isolated from another's. Uniform hashing of `JobId` makes that unnecessary.

#### Configuration

Namespace `sb-jobscheduler-<suffix>-eus`, East US, in the same region as the databases. Shared-key (SAS) authentication is disabled. Services use Entra ID managed identities with the *Azure Service Bus Data Sender* and *Data Receiver* roles, scoped to each entity.

| Setting | `job-events` / sub `orchestrator` | `job-execution` | `job-status` | `job-run-events` / sub `notification-manager` |
|---|---|---|---|---|
| Lock duration | 1 min | **30 s**: the message is completed before the external call (§4.8) | 30 s | 1 min |
| Max delivery count, then dead-letter queue | 10 | **5** | 10 | 10 |
| Default TTL | 14 days | Run lease + look-ahead (6 min); the Runner's `deadline` check is authoritative | 1 day | 7 days |
| Dead-letter on expiry | Yes | **Yes**: an expired run shows a Runner backlog | Yes | Yes |
| Duplicate detection | On, 10 min | **On, 1 h**: a duplicate here means a second external call | On, 10 min | On, 10 min |
| Sessions | Off | Off | Off (§4.5) | Off |
| Subscription filter | All messages (`JobCreated` now; edit and delete events later) | n/a | n/a | All messages |

- The 14-day TTL on `job-events` outlasts any tolerated Orchestrator outage and the 7-day retention of `JobOutbox` rows.
- Duplicate detection can only be set when an entity is created, so it is part of the initial setup.

#### Partitions, consumer groups and scaling

| Concept | In this design |
|---|---|
| Partitions | None outside production. In production, Premium is scaled with **messaging units** first, and a **partitioned namespace** is the next step if one namespace is not enough. No flow needs ordering, so partitioning costs nothing functionally. |
| Consumer groups | **Subscriptions.** Each is an independent copy of a topic's stream: `orchestrator` on `job-events`, `notification-manager` on `job-run-events`. A new group, such as a cache-invalidation service, is a new subscription. |
| Competing consumers within a group | All receivers of one queue or subscription share its messages: Orchestrator replicas on `orchestrator` and `job-status`, Runner instances on `job-execution` |

| | Non-production | Production |
|---|---|---|
| Tier | **Standard**: topics, scheduled messages, duplicate detection and dead-letter queues at low cost | **Premium**: dedicated capacity, predictable latency, private endpoints, zone redundancy, geo-disaster recovery |
| Capacity | Shared and throttled | 4 messaging units at the start, with CPU-based autoscaling to 8; confirmed by a load test |
| Consumer scaling | One instance per service | Runners scale on `job-execution` length, with always-ready instances for the release at `:00`. Orchestrator consumers scale on `job-status` length. Leaders stay one per shard because of the lease. |

### 4.8 Consumers, delivery guarantees and error handling

#### Consumers and publishers

| Component | Host | Input | Action | Scales by | Idempotency |
|---|---|---|---|---|---|
| Job outbox relay (publisher) | Job Manager | `JobOutbox` | Publish to `job-events` | One active (lease) | `MessageId` = outbox id |
| **Snapshot consumer** | Orchestrator | Sub `orchestrator` | Upsert the snapshot on the owning shard | Competing consumers | Version guard |
| Claim timer + run outbox relay (publisher) | Orchestrator, per shard | Clock; `JobRunOutbox` | Claim; publish to `job-execution` (scheduled) and `job-run-events` | One per shard (lease) | `UQ(JobId, ScheduledFor)`; `MessageId` |
| **Runner** | Azure Functions; any container host with the same contract | `job-execution` | Call the external endpoint; publish to `job-status`; write output to `job-outputs` | Queue length | At most one external call per run |
| **Status consumer** | Orchestrator | `job-status` | Status CAS, lock release, failure outbox row | Competing consumers | CAS; owner-checked lock release |
| Stuck-run timer | Orchestrator | Clock | Time out overdue runs, release locks, failure outbox row | One active (lease) | CAS on the primary |
| Notification Manager | Azure Functions | Sub `notification-manager` | Notify the user | Subscription length | Out of scope |

#### Guarantees per hop

| Hop | Guarantee | How |
|---|---|---|
| Database write → message | At least once | Outbox row in the same transaction. The relay retries until the message is sent. Unsent outbox rows are never purged. |
| Broker → consumer | At least once | Peek-lock: complete after success, abandon on a transient error |
| Message → state change | Effectively once | Version guard, unique key and CAS turn duplicates into no-ops |
| `ExecuteJob` → external call | **At most once per run** | (1) Duplicate detection on `MessageId = runId` removes re-sent copies. (2) The Runner publishes `RunStarted`, then **completes the message, then calls the endpoint**. A redelivery before the completion means no call was made yet. After the completion there is no redelivery. If completing fails (lock lost), the Runner stops without calling. (3) `Idempotency-Key: runId` lets endpoints that support it drop a repeat. |

Why `ExecuteJob` is completed before the call:
- An endpoint may not be idempotent. Calling it twice is worse than not calling it: a missing call is detected (time-out, then notification), and the next occurrence runs normally.
- The lock never has to outlive the HTTP call, so it stays short and needs no renewal.
- Cost: a Runner that crashes after completing leaves the run `Running` until its deadline. The run then becomes `TimedOut`, and the user is notified.

#### Outcome → settlement

| Consumer | Outcome | Settlement |
|---|---|---|
| Snapshot | Applied, or ignored as not newer | Complete |
| Snapshot | Invalid body (schema or validation) | **Dead-letter at once** with the reason; retrying cannot help |
| Status | Applied, or already in that state | Complete |
| Status | The run changed between the read and the CAS | Abandon; the redelivery re-reads and decides again |
| Status | Transition not allowed, e.g. `RunCompleted` after `TimedOut` | Complete and log "late status ignored"; the first terminal status wins |
| Status | Unknown run | Dead-letter. A run always exists before its message is sent, so this is a defect. |
| Runner | `deadline` passed before the start | Complete, no call; the stuck-run timer owns `TimedOut` |
| Runner | Endpoint failed or returned an error | Publish `RunCompleted(Failed)`. A failed call is a result, not a delivery failure. |
| Any | Transient database error | Retried in-process with exponential backoff; then abandon |
| Any | Broker or Blob Storage error | Abandon; redelivery up to the max delivery count, then the dead-letter queue |

- **Retry:** Service Bus redelivers immediately, up to the max delivery count. In-process database retries with exponential backoff (5 s to 1 min, 5 attempts) sit underneath. Failed runs are not re-run automatically; the next occurrence runs as scheduled.
- **Dead-letter queues:** any message count above zero raises an alert. After the cause is fixed, the message is resubmitted, which is safe because every consumer is idempotent. A dead letter on `job-events` means a job that was never scheduled, so that alert is high priority.

#### Failure scenarios

| Failure | Effect | Recovery |
|---|---|---|
| Service Bus unavailable | Outboxes grow; nothing is lost. Claims continue, so runs are recorded but start late. | Relays drain the backlog. Runs already past their deadline expire and time out with a notification. |
| Orchestrator down | New jobs wait in `orchestrator`. **Scheduled runs still fire.** Statuses wait in `job-status`. | Consumers catch up. Missed slots run once. |
| Runners down or overloaded | `job-execution` grows; messages expire to the dead-letter queue | Runs time out and notify; autoscaling is the first defence |
| Job Manager down | No new jobs | Scheduling is not affected |
| Shard leader crash | That shard's claims and relay pause until the lease moves (≈30 s) | Covered by the 60 s look-ahead; other shards are not affected |
| `RunCompleted` cannot be sent | The run looks stuck | The Runner retries until the deadline, otherwise `TimedOut`: a false failure, accepted as rare |
| Poison message | Repeated failures | Dead-letter queue after the max delivery count; alert, fix, resubmit |

### 4.9 Observability

- **Tracing:** producers write the trace context to `Diagnostic-Id` (`traceparent`), and consumers continue it with OpenTelemetry into Application Insights. One trace runs from the create request to the snapshot upsert, and from the claim to the Runner's HTTP call and the status update.
- **Logs:** every messaging log line carries `jobId`, `runId`, message type, `MessageId`, delivery count and the settlement outcome.

| Metric | Source | Alert |
|---|---|---|
| Active, scheduled and dead-lettered messages per entity | Azure Monitor | Dead-lettered > 0; `job-execution` active count growing for 5 min |
| Age of the oldest unsent outbox row | Relay | > 1 min |
| Claim head start (`ScheduledFor − claim time`) | Claim timer | Below 10 s at the top of the hour: the look-ahead no longer hides claim lag |
| Start delay (`startedAt − scheduledFor`) | `RunStarted` | p95 > 5 s |
| `TimedOut` runs per minute | Stuck-run timer | Above the baseline |
| Throttled requests, messaging-unit CPU | Azure Monitor | Sustained CPU > 70% (production) |

## 5. Consequences

| Decision | Positive | Negative, accepted |
|---|---|---|
| Topic for the UC 1.1 hand-off | Job Manager does not know where the Orchestrator is or whether it is up. A new subscriber is a configuration change. Retries and dead-lettering come built in. | A broker in the job-creation path; up to 1–2 s more propagation |
| 60 s look-ahead | Claim lag and leader failover no longer delay runs; the claim rate needed at the burst is 2.5× lower | An edit within 60 s of a run applies from the next occurrence. Singleton jobs need an extra claim rule. `Deadline` is based on `ScheduledFor`. |
| Complete `ExecuteJob` before the call | At most one external call per run; short message locks | A Runner crash after completion becomes a time-out, not a retry |
| Self-sufficient `RunCompleted`, no sessions | Full parallelism; no session locks | A single message may cause two CAS steps |
| One set of entities for all shards | Fewer entities and consumers | No per-shard isolation of message traffic |
| Failures published as an event | Every failure type (`LockFailed`, `Failed`, `TimedOut`) reaches notifications the same way | The claim, the status update and the time-out each write an extra outbox row |
| Standard tier outside production | Low cost | No dedicated capacity, private endpoints or zone redundancy; not representative for performance |
| No event sourcing, no streaming platform | State stays simple in SQL; one broker | No replay; analytics needs its own pipeline later |

## 6. Rejected alternatives

| Alternative | Why not |
|---|---|
| REST hand-off for UC 1.1 | The relay must know the Orchestrator's endpoint, its retry and backoff logic is custom, and every new consumer of job changes needs a new call |
| Claim when due, without a look-ahead | Every second of claim lag is a second of start delay, and the burst needs 5,200 runs/s of claim throughput |
| A long look-ahead (hours), or every future run scheduled in the broker | Each edit or delete would have to cancel many scheduled messages, and stale definitions would run for longer |
| A synchronous "start" call from the Runner to the Orchestrator | It gives the same at-most-once start, but Runners would depend on the Orchestrator being up |
| Sessions on `job-status` | Two messages per session; session receivers limit parallelism and add lock management for nothing (§4.5) |
| Event Hubs or Kafka | No scheduled delivery, no per-message settlement or dead-lettering; a slow message blocks its partition (§4.7) |
| Queues per shard | §4.7 |
| Batched status updates | Fewer commits, but every run's status waits and partial failures get more complex; kept as a later optimisation |

## 7. Out of scope

- Edit and delete of jobs (including the cancellation of scheduled messages), test runs, and sending notifications. The messages they need are reserved or defined above.
- Analytics over run outputs.
- Automatic re-runs of failed runs.

## 8. Demo deployment

The demo runs the three services on Azure Container Apps (Consumption plan) with one user-assigned managed identity, against the sharded Azure SQL databases and a Standard-tier Service Bus namespace. It simplifies the design in the places below. **Message contracts, entity settings, the claim rules, the status logic and the settlement order are unchanged.** What the demo cannot show: a leader failover, dead-letter handling, and the Notification Manager (its subscription only collects `JobRunFailed` messages, which are inspected by peeking).

| Design | Demo deployment | Why this is acceptable for a demo |
|---|---|---|
| Blob lease leader election for each shard's claim timer and run relay, the job outbox relay and the stuck-run timer (§4.3) | No Blob Storage. Job Manager and Job Orchestrator each run exactly **one replica**. That Orchestrator replica runs the claim timer and run outbox relay of **every** shard. | The lease only saves work; correctness comes from `UPDLOCK, READPAST`, `UQ(JobId, ScheduledFor)` and duplicate detection (§4.3), which are all in place. With one replica nothing overlaps. There is no failover to demonstrate. |
| Claim-check for bodies above 64 KB (§4.5) | Bodies are sent inline. A body above the Standard tier's message size limit fails to send and stays in the outbox, and the failure is logged. | The demo jobs carry a few hundred bytes. |
| Explicit dead-lettering, dead-letter alerts and resubmission (§4.8) | Consumers only **complete or abandon**. The broker still moves a message to the dead-letter queue after the max delivery count and on expiry, because that is entity configuration. Nobody reads the dead-letter queues. | The demo shows the broker's behaviour. A body that cannot be read, or a run that does not exist, is retried up to the max delivery count instead of being dead-lettered at once. The effect is the same, only later. |
| Runner on Azure Functions (§4.8) | A **.NET Worker Service** on Container Apps, scaled by a KEDA Service Bus rule on `job-execution` (1 to 3 replicas). | The contract is the same: the same messages, and the same settlement order (complete before the call). The host is replaceable by design. |
| Run output in Cosmos DB (§1.1) | The Runner **logs** the outcome of each run. | The output store is not part of the two use cases. |
| Tracing with OpenTelemetry into Application Insights (§4.9) | Console logs go to the Log Analytics workspace of the Container Apps environment. Message log lines carry the entity, the subject and the message id, and run lines the run id. The Service Bus SDK keeps its default trace propagation. | The evidence of the demo is a log query per job or run. |
| Premium tier, private endpoints, zone redundancy (§4.7) | **Standard** tier, public endpoints, Entra-only access (shared access keys are disabled). The SQL server accepts connections from Azure services because Consumption-plan outbound addresses are not fixed. The two APIs accept calls from the developer's IP only. | Standard has everything the design needs (topics, scheduled messages, duplicate detection, dead-letter queues). Network isolation and capacity are production concerns that do not change the behaviour shown. |
| Runners scale with always-ready instances and the Orchestrator consumers scale on `job-status` length (§4.7) | The Runner scales on `job-execution` length between 1 and 3 replicas. The Orchestrator consumers do not scale. | The demo load is a few runs a minute. |
