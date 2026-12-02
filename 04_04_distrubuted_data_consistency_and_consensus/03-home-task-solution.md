# Distributed Data: Consistency and Consensus

**Platform:** Azure. **Scope:** UC 1.1 Create a New Job, UC 2.1 Execute a Job At a Scheduled Time.

This document builds on two earlier designs. It does not change their topology or load assumptions (100,000 users, 1,000,000 active jobs, 10,000,000 runs a day).
- Module 04_02 ([03-home-task-solution.md](../04_02_distributed_data_replication/03-home-task-solution.md)):
  - `job-details` runs on Business Critical (BC) with one readable secondary.
  - `job-orchestrator` runs on Hyperscale with an HA replica and a named reporting replica.
  - Reads are split by role (`ReadWrite`, `ReadOnly`, `Reporting`) and by consistency level (`Strong`, `Eventual`). This step adds a third level, `ReadAfterWrite` (§2).
  - The 5 s replica-lag alert threshold also comes from 04_02.
- Module 04_03 ([03-home-task-solution.md](../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md)):
  - `job-orchestrator` is sharded by `JobId` into 2 shards, each with its own replicas and its own claim leader.
  - `JobRun` and `JobRunOutbox` are partitioned by day.

Decisions carried forward and kept as they are:
- Writes always go to the primary.
- Updates and deletes are a CAS on `Version`.
- The UC 1.1 → UC 2.1 hand-off is a transactional outbox plus a version-guarded snapshot upsert.
- The stuck-run scan only nominates candidates. Every action it triggers is a CAS on the primary.
- Lag is alerted on, not rerouted around (04_02 §7).

This step closes the gap that 04_02 §6 accepted: "after a create, rename or delete the list can briefly be out of date".

## 1. Consistency requirements analysis

### 1.1 Summary

| Use case | Data | How critical | Short lag acceptable? | Level |
|---|---|---|---|---|
| UC 1.1 | Job writes (create, edit, delete) | High: name uniqueness, no lost updates | No, writes go to one primary | Primary (write) |
| UC 1.1 | Author's own reads right after a write | Medium: the user must see their change, or they retry and get "name already exists" | No, for the author during a short window | **ReadAfterWrite** |
| UC 1.1 | Edit form load | High: a stale `Version` causes a false conflict | No | **Strong** |
| UC 1.1 | Other reads: lists and details outside the window, dashboards | Low: display only | Yes, seconds | **Eventual** |
| UC 1.1 → 2.1 | Job → snapshot propagation | Medium: a late first run is tolerable, a lost or duplicate one is not | Yes, seconds (outbox) | **Eventual**, by design |
| UC 2.1 | Claim, singleton lock, status, lock release, run outbox | Critical: a stale read means a double run, a lost lock or a missed run | No | **Strong** |
| UC 2.1 | A run read to make a decision | Critical | No | **Strong** |
| UC 2.1 | Stuck-run scan, run display, history | Low: candidates and display only | Yes, seconds | **Eventual** |
| UC 2.1 | Job outputs (Cosmos, analysis only) | Medium: a Runner must read back its own log lines | Others yes, the writer no | Session (database-native read-your-writes) |

Rule of thumb, used for every row below:
- **Strong** is used where a stale read leads to a wrong write or a wrong action: a run, a lock, a CAS input.
- **Eventual** is used where a stale read is only displayed, or is re-checked by a CAS on the primary.
- **ReadAfterWrite** is used where only the author must see their own write at once, and global strong reads would put the 500 reads/s design load on the primary.

### 1.2 What "short lag" means here

| Copy | Replication | Typical lag | Bound | Source |
|---|---|---|---|---|
| `job-details` BC readable secondary | Commit is synchronous to a quorum; redo on the secondary is async | Tens of ms to seconds | None | 04_02 §4 |
| `job-orchestrator` HA replica, each shard | Log apply from the log service, async | ms to seconds; peaks during the top-of-the-minute burst | None | 04_02 §4, 04_03 §4.1 |
| `job-orchestrator-reporting` (shard 0 only) | Log apply, async | As HA | None | 04_02 §4 |
| `job-details` → snapshot | Outbox relay, polling plus REST, retries | Seconds; longer while the Orchestrator is down | None (retries until success) | 04_02 §2 |
| `job-outputs` (Cosmos) | Synchronous in region, quorum 3 of 4 | Session token gives the writer its own writes | n/a | 04_02 §3 |

- No copy has an upper bound on lag. Azure SQL read scale-out has no "max staleness" setting. An Eventual read is therefore accepted only where any staleness is harmless, not just staleness below some number.
- **5 s** is the operating threshold (the lag alert from 04_02 §7). The same number sizes the ReadAfterWrite window (§1.5). The BFF already uses it for the second Redis invalidation (04_02 §6).

### 1.3 UC 1.1 Create a New Job

Flow (04_01, 04_02):
1. Job Manager writes `Job`, `JobSchedule`, `JobLaunchDetails` and `JobOutbox` in one transaction on the `job-details` primary.
2. It returns `201`.
3. The relay later upserts `JobScheduleSnapshot` on the shard that owns the `JobId`.

The user then usually lands on the job list or the job details page.

| Operation | Who | What goes wrong if the data is stale | Level | Why |
|---|---|---|---|---|
| Create, edit, soft delete | Author | Two live jobs with the same name; a lost update | Primary | The filtered unique index `(UserId, Name)` and the `Version` CAS are checked only inside the write transaction on the primary. A uniqueness pre-check on a replica would be advisory only, so the UI does not do one. |
| Create response | Author | — | No read | The view is built in memory (`CreateJobAsync`), so the response never depends on lag. |
| Get job, list jobs by user, **author, within 5 s of their write** | Author | The new job is missing, or a rename or delete is not visible. The user thinks the create failed and submits again → "name already exists". | **ReadAfterWrite** | Only the author is affected, and only right after their write. Making every read Strong for that would move all job reads to the primary. |
| Get job, list jobs by user, after the window or another user | Any | The view is a few seconds old | **Eventual** | Display only. Read:write is ≈25:1, and the design load is 500 reads/s. These reads are the reason the BC readable secondary exists. |
| Load the edit form | Author | An old `Version` → a false concurrency conflict on save (no data loss, but a bad experience) | **Strong** | The value is the input of a CAS. Unchanged from 04_02 §6. |
| Reload after a conflict | Author | The same conflict happens again | **Strong** | Same reason. |
| `JobOutbox` read and mark processed | Relay | Delivery is delayed; the relay races with the mark and sends twice | **Strong** | A queue must be read where it is written. Unchanged from 04_02 §5. |
| Snapshot upsert | Relay → Orchestrator | — | Primary of the owning shard | Version-guarded: older or duplicate messages are ignored. |
| Snapshot get | Diagnostics | — | **Eventual** (Strong only to make a decision) | No UC 1.1 user flow reads the snapshot. |

Propagation from `job-details` to `job-orchestrator` is **eventual on purpose** (decided in lessons 3 and 04_01):
- What is acceptable: the first run of a new job may be late by the relay delay. For a schedule that starts "now", that is seconds. A job's `StartAt` is normally in the future, so in practice nothing is lost.
- What is not acceptable, and is prevented:
  - Lost propagation: the outbox row commits in the same transaction as the job, and the relay retries until it succeeds.
  - Out-of-order or duplicate propagation: the snapshot upsert ignores a `Version` less than or equal to the stored one.
  - A deleted job that runs again: `Deleted` is never overridden.
- Rejected, strong propagation (a synchronous call, or 2PC across the two databases): a create would fail whenever the Orchestrator or one of its shards is down. UC 1.1 must stay available on its own. See §1.7.

### 1.4 UC 2.1 Execute a Job At a Scheduled Time

Flow (04_02, 04_03), per shard:
1. The shard's leader claims due snapshots. In one transaction it advances `NextRunAt`, takes the singleton lock, and inserts `JobRun` and `JobRunOutbox`.
2. The run outbox relay sends `ExecuteJob`.
3. Status consumers move the run through `Pending → Running → Succeeded/Failed` with a CAS and release the lock.
4. The stuck-run scan nominates overdue runs.

| Operation | What goes wrong if the data is stale | Level | Why |
|---|---|---|---|
| `ClaimDueJobsAsync` (due query plus claim) | A replica still shows an old `NextRunAt` → the run fires twice. A replica still shows a released lock as held → the run is skipped. | **Strong** | The claim decides what runs. It reads with `UPDLOCK, READPAST, ROWLOCK` in the same transaction that writes, so it can only run on the primary. |
| Singleton lock take-over (`LockedUntil < now`) | Two runs of a Singleton job at the same time | **Strong** | Same transaction as the claim. |
| `TryUpdateStatusAsync` (status CAS) | A terminal status is overwritten; a run is marked twice | **Strong** | The CAS compares with the current row on the primary. On 0 rows it re-reads on the primary (04_02 §9.3). |
| `ReleaseLockAsync` | The next Singleton run waits until the lease expires | **Strong** | Conditional update on the owning shard's primary. |
| `SetServiceBusSequenceNumberAsync` | A scheduled message cannot be cancelled later | **Strong** | A write. |
| Run outbox read and mark | Delayed `ExecuteJob`; sent twice | **Strong** | Same reason as the job outbox. Service Bus duplicate detection (`MessageId = RunId`) is a second safety net. |
| `GetRunAsync` before a decision (retry, cancel, CAS input) | Acting on an old status | **Strong** | The value is used to write. |
| `GetRunAsync` for display or monitoring | The status is a few seconds old | **Eventual** | Display only. Goes to the shard's HA replica. |
| `GetOverdueRunsAsync` (fan-out over all shards) | A finished run is shown as stuck; a stuck run is found late | **Eventual** | It only nominates candidates. Every action on a candidate is a CAS on the primary, so a false positive does nothing. Late detection delays `TimedOut` by ≤10 s plus lag. The claim takes over expired leases by itself, so scheduling never waits for this scan. |
| `GetRunHistoryAsync` | The newest run is missing for a few seconds | **Eventual** (`Reporting`) | Uses the named replica on shard 0 and the HA replica on shard 1, so history queries over 450 GB never compete with 30,000 writes/s on the primary. A single named replica also gives monotonic reads (04_02 §6). |
| Runner writes and reads its job outputs (Cosmos) | A Runner misses its own last log line | Session | Cosmos gives read-your-writes per session token at a lower cost than Strong (04_01). Other readers get consistent-prefix order. Not deployed. |

Sharding does not change these levels:
- Each Strong operation touches exactly one job, so it goes to exactly one shard primary (04_03 §4.3). No operation needs a consistent read across shards.
- The only cross-shard read is the overdue fan-out, which is Eventual on purpose. It has no global snapshot: each shard answers from its own replica at its own lag. That is acceptable for a candidate list.

### 1.5 ReadAfterWrite: mechanism

**Decision: a per-user and per-job write cooldown, recorded and resolved in the data access layer. Window = 5 s.**
- The Business Logic of Job Manager **chooses** `ReadAfterWrite` for the author-facing reads (get and list). It never records writes and never picks the replica.
- After a successful create, edit or delete, the data access layer records `lastWrite[user] = now` and `lastWrite[job] = now`, each with a 5 s expiry.
- For a get or list: if the entry for the user (list) or the job (get) exists, the read is `Strong` (primary). Otherwise it is `Eventual` (secondary).
- The key is the **user** (and the job), not a session or a tab. The same user in a second tab or on a second device also sees their change.
- API consumers never pass a consistency level. The business logic picks it (task §3). Why the tracking sits in the data access layer: §2.2.

Why this mechanism:
- **Azure SQL has no native read-your-writes.** It has no session token like Cosmos and no "wait for LSN" on a readable secondary. The only database-native tool is the routing itself: `ApplicationIntent=ReadWrite` reaches the primary and `ReadOnly` reaches the secondary. The cooldown chooses between the two.
- **Cheap:** about 2 writes a day per active user means about 40,000 short windows a day. Almost every read stays on the secondary.
- **Bounded:** after 5 s, reads go back to the secondary. If lag is above 5 s, the 04_02 §7 alert is already firing.

Where it lives:

| Environment | Store | Why |
|---|---|---|
| Demo (single Job Manager instance) | In-process memory cache | No extra infrastructure |
| Production (Job Manager scales out on Container Apps) | Azure Managed Redis (already in the lesson 3 design) | The read can land on a different instance than the write. An in-memory cache there would miss and read from the secondary. |

Limits, accepted:
- If lag is above 5 s, the author can still miss their write. It shows in the lag alert. A larger window moves more reads to the primary.
- If the cooldown store is unavailable, reads fall back to Eventual (fail open). Writes are not affected. The worst case is the 04_02 behaviour.
- The BFF Redis cache sits in front of Job Manager. The BFF must not serve the author's list from the cache during the window. It already deletes the job and user-list keys after a write and again after ≈5 s (04_02 §6), so the refill also comes from the primary.

Rejected alternatives:

| Alternative | Why not |
|---|---|
| Always Strong for job reads | Up to 500 reads/s on the primary, which competes with writes; the readable secondary would sit unused |
| Sticky connection to the primary per HTTP session | Same effect as the cooldown, but sessions live longer than the lag, and it does not cover a second tab or device |
| Client-carried write token (version or timestamp; the read falls back to the primary if the secondary is behind) | More precise, but the client must store and send a token, and a list read cannot cheaply compare one version per row. Noted in 04_02 §6 as a future option. |
| Read the secondary, then retry on the primary if the new job is missing | Covers only creates, not renames or deletes, and doubles the reads |

### 1.6 Mapping to database-native consistency

| Level | `job-details` (BC) | `job-orchestrator` shard (Hyperscale) | `job-outputs` (Cosmos) |
|---|---|---|---|
| **Strong** | `ApplicationIntent=ReadWrite` → primary. The commit is hardened on a quorum before the ack, and RCSI gives committed reads. | `ReadWrite` → primary of the owning shard. The commit is hardened in the log service. Claims use `UPDLOCK, READPAST, ROWLOCK`. | n/a (Strong would cost more RU and latency, rejected in 04_01) |
| **Eventual** | `ApplicationIntent=ReadOnly` → readable secondary (snapshot isolation, no torn reads) | `ReadOnly` → HA replica; `Reporting` → named replica (shard 0) or HA (shard 1) | Consistent prefix for non-writers |
| **ReadAfterWrite** | Cooldown active → primary, otherwise secondary | Not used: no user-facing read-after-write in UC 2.1 | Session token (native) |

Step 2 replaces the two-value read consistency (`Eventual`, `Strong`) with the task's three levels (`Strong`, `Eventual`, `ReadAfterWrite`):
- `Strong` maps to `ReadWrite` and `Eventual` to `ReadOnly` or `Reporting`, unchanged.
- `ReadAfterWrite` is resolved to one of the two by the cooldown before it reaches the router. The router stays pure. Details: §2.

### 1.7 Consensus already in the design

The design writes no consensus code of its own. It relies on the platform where agreement is needed, and avoids agreement across services.

| Where | What is agreed | Mechanism |
|---|---|---|
| `job-details` commit | That a transaction is durable before the ack; which secondary takes over | BC Always On replica set: synchronous commit to a quorum of secondaries. The platform runs failover and picks a synchronized secondary. |
| `job-orchestrator` commit | Durability of each shard's writes | Hyperscale log service: a commit is acked once it is hardened in the durable landing zone. Compute replicas only apply the log. |
| Claim leader per shard | Which Orchestrator instance claims a shard | Blob Storage lease `scheduler-leader-shard-{n}` (lease = lock with expiry). Safety does not depend on the lease alone: during a handover two claimers may overlap, and `UPDLOCK, READPAST` plus `UQ(JobId, ScheduledFor)` stop them from claiming the same run (04_02 §4, 04_03 §4.6). |
| Singleton run per job | Which run owns the job | Conditional update on the snapshot (`CurrentRunId`, `LockedUntil`). An expired lease can be taken over, and only the owner releases. |
| Job create across services | That `job-details` and `job-orchestrator` agree on a job | No 2PC. A transactional outbox plus an idempotent, version-guarded upsert, which is a choreography-style saga with one step. Rejected, elastic database transactions (2PC across Azure SQL databases): they couple the availability of the two services and block on a coordinator failure. |
| Job outputs | Durability of a log line | Cosmos replica set, majority quorum (3 of 4) |

### 1.8 Operation → consistency level (input for step 2)

| Repository method | Caller | Level | Target |
|---|---|---|---|
| `IJobRepository.CreateJobAsync`, `UpdateJobAsync`, `SoftDeleteJobAsync` | Job Manager BL | Write | `job-details` primary; then the cooldown for the user and the job starts. Update and delete are not exposed by an endpoint in step 3. |
| `IJobRepository.GetJobAsync` — details view | Job Manager BL | **ReadAfterWrite** | Primary in the cooldown, otherwise the secondary |
| `IJobRepository.GetJobAsync` — edit form, reload after a conflict | Job Manager BL | **Strong** | Primary. Supported by the DAL, not exposed by an endpoint in step 3. |
| `IJobRepository.ListJobsByUserAsync` | Job Manager BL | **ReadAfterWrite** | Primary in the cooldown, otherwise the secondary |
| `IJobRepository.GetPendingOutboxAsync`, `MarkOutbox*` | Outbox relay | **Strong** | Primary |
| `IJobScheduleSnapshotRepository.UpsertAsync` | Orchestrator BL (relay endpoint) | Write | Primary of the owning shard |
| `IJobScheduleSnapshotRepository.GetAsync` | Orchestrator BL | **Eventual** (Strong to make a decision) | HA replica / primary |
| `IJobRunRepository.ClaimDueJobsAsync` | Shard leader | **Strong** | Primary of the shard |
| `TryUpdateStatusAsync`, `ReleaseLockAsync`, `SetServiceBusSequenceNumberAsync` | Status consumers | **Strong** | Primary of the owning shard |
| `GetPendingRunOutboxAsync`, `MarkRunOutboxProcessedAsync` | Run outbox relay | **Strong** | Primary of the shard |
| `GetRunAsync` — decision (status report) | Orchestrator BL | **Strong** | Primary |
| `GetRunAsync` — display | Orchestrator BL | **Eventual** | HA replica |
| `GetOverdueRunsAsync` | Stuck-run monitor | **Eventual** | HA replica of every shard (fan-out) |
| `GetRunHistoryAsync` | Orchestrator BL | **Eventual** (`Reporting`) | Named replica (shard 0), HA (shard 1) |

Every row in this table must appear in the step 4 execution logs with its consistency level and the replica that served it. Every read writes the consistency line with its level and replica role. Reads fixed to the primary, which are the job outbox read and the run outbox read, write it with reason `fixed`.

Writes have no level parameter and write no consistency line: job create, update and delete, snapshot upsert, claim, status CAS, lock release, sequence number, and the outbox marks. The claim counts as a write because its read and its write happen in one transaction. Their level is Strong by design, and the connection line shows role `ReadWrite`. How the logs show this: §2.4. Which endpoint reaches which row: §3.3.

## 2. Data access layer

The reasons for every level are in §1. This section describes what the data access layer (DAL) does with them. Configuration, log ids and class names are in the [`job-scheduler` README](../job-scheduler/README.md#consistency-levels).

### 2.1 Levels and routing

| Level | Replica that serves the read |
|---|---|
| **Strong** | Primary (`ReadWrite`) |
| **Eventual** | Readable secondary or HA replica (`ReadOnly`); the named reporting replica for run history (`Reporting`) |
| **ReadAfterWrite** | One of the two above, decided per read (§2.3) |

- The caller passes the level. The DAL turns it into a role, and the existing connection router turns the role into a connection (04_02 §5, 04_03 §4.5).
- The router never sees `ReadAfterWrite`, so it stays a pure function of the role.
- Operations that must be on the primary (claim, CAS, lock release, outboxes) have no level parameter. They are Strong by design.

### 2.2 ReadAfterWrite tracking

The DAL records writes and resolves the level. The Business Logic only chooses it.

- **Why in the DAL:** the DAL is the only code that knows a write succeeded. Business logic cannot forget to record one, and a second service that writes jobs gets the same behaviour.
- **What is recorded:** the time of the last successful write, per user and per job. One job write starts the window for the author's list and for that job's details. Reads of other users are not affected.
- **Window:** 5 s (§1.2), configurable. A new write extends it.
- **Failed writes** (duplicate name, version conflict) start no window: nothing changed, so nothing needs to be read back.
- **A write that is confirmed on retry** (the commit succeeded but the acknowledgement was lost, 04_02 §9.3) starts the window like any other success.
- **Fail open:** if the store is unavailable, the read is Eventual. Recording a write never fails the write.
- **Store:** an in-process cache for the demo and Azure Managed Redis for production (§1.5). The store sits behind an interface, so Redis can replace the cache without touching the repositories. Only the in-process store is built.

### 2.3 Resolution rules

| Requested | Condition | Effective | Replica | Reason |
|---|---|---|---|---|
| Strong | none | Strong | Primary | `requested` |
| Eventual | none | Eventual | Secondary (or reporting replica) | `requested` |
| ReadAfterWrite | The key is in its window | Strong | Primary | `recent-write` |
| ReadAfterWrite | Otherwise | Eventual | Secondary | `no-recent-write` |
| Fixed by design | The method has no level parameter | As designed | As designed | `fixed` |

- The key is `user` for a list and `job` for a get.
- A `ReadAfterWrite` read with no key is treated as `no-recent-write`.

### 2.4 Observability of consistency

Step 4 must show, per operation, what was asked, what was applied and where the read went. The DAL provides it with three Debug log lines:

| Line | Answers |
|---|---|
| Connection opened | Which replica role and server the connection reached |
| Shard operation (`job-orchestrator` only) | Which job bucket, shard and partition |
| **Consistency** (new) | Requested level, effective level, reason (§2.3), replica role, tracked key |

- Every read method with a level, or with a fixed replica role, writes the consistency line, with reason `fixed` where the level is fixed by design. The line is written before the read, so it appears even if the read fails.
- Operations fixed to the primary write no consistency line: the job-details writes, snapshot upsert, claim, status CAS, lock release, sequence number and the outbox marks. Their level is Strong by design (§1.8). The connection line shows role `ReadWrite`, and for the orchestrator the shard line shows the shard and partition.
- The Business Logic adds its own line with the level it chose. It is the decision. The DAL line is the outcome.

### 2.5 Contract changes

| Area | Change |
|---|---|
| Job reads (`GetJobAsync`, `ListJobsByUserAsync`) | The level is a required parameter with no default, so every caller makes the decision on purpose. `ListJobsByUserAsync` used to always read the secondary. |
| Snapshot and run reads (`GetAsync`, `GetRunAsync`) | The level is a parameter. Strong and Eventual are accepted. `ReadAfterWrite` is rejected (§2.6). |
| Job writes | The signatures stay the same. A success starts the window (§2.2). |
| Update and soft delete | They do not take a user id. The DAL reads the owner inside the same transaction, so the window can be started for the right user. |
| Run history, overdue scan, claim, CAS, lock release, sequence number, outboxes | Unchanged. The level is fixed (§1.8). |

### 2.6 Why `job-orchestrator` rejects ReadAfterWrite

- No user-facing read in UC 2.1 needs "my own write" (§1.4, §1.6). A run is either read to make a decision (Strong) or displayed (Eventual).
- The DAL throws an argument error, **before** opening a connection, instead of silently falling back to Eventual. A caller that asks for `ReadAfterWrite` on the orchestrator has misunderstood the design, and a silent fallback would hide it.

## 3. Business logic and presentation layer

### 3.1 Layering

```mermaid
flowchart LR
  C[Consumer<br/>Swagger UI or curl] --> PL
  subgraph JM[Job Manager]
    PL[PL: minimal API] --> BL[BL: job service]
  end
  BL --> DAL[DAL]
  subgraph JO[Job Orchestrator]
    PL2[PL: minimal API] --> BL2[BL: snapshot, scheduler and run services]
  end
  C --> PL2
  BL2 --> DAL
  DAL --> DB[(job-details and<br/>job-orchestrator shards)]
```

- Each service is a Business Logic library plus a thin API. The API only translates HTTP to BL calls and BL results to status codes.
- **The BL chooses the consistency level** for every read, in one place per service. API consumers never send one (task §3).
- Job Manager reads the caller's identity from a request header. This is a demo stand-in for the API gateway and Entra ID from lesson 3, not authentication. The Orchestrator is internal and has no user.
- There are no timers, no Service Bus, no outbox relays and no calls between services. Each endpoint is the function that a trigger will call in the next module: the relay calls the snapshot upsert, a per-shard timer calls the claim, the status queue consumer calls the status report, the stuck-run monitor calls the time-out.
- Scope: Job Manager covers UC 1.1 create, get and list. Update and delete stay in the DAL but have no endpoint. The Orchestrator covers every UC 2.1 operation in §1.8, plus the snapshot side of UC 1.1.

### 3.2 Why minimal APIs

- There are few endpoints per service, so controllers would add structure without value.
- The BL is already separate, so the API layer has nothing left to hold.
- .NET 10 generates OpenAPI for minimal APIs, and a Swagger UI on top of it gives the presentation layer the task asks for.
- Typed results make every status code of an endpoint visible in OpenAPI.
- One small app per service matches the Container Apps hosting from lesson 3.

### 3.3 Endpoints, consistency and target

The levels are the ones of §1.8. The BL picks them. The DAL fixes the ones that have no choice.

**Job Manager** (UC 1.1)

| Endpoint | Operation | Level | Target | Responses |
|---|---|---|---|---|
| `POST /api/jobs` | Create job | Write | `job-details` primary. Starts the window for the user and the job. | 201, 400, 409 |
| `GET /api/jobs/{jobId}` | Get job | **ReadAfterWrite** | Primary in the window, otherwise the secondary | 200, 404 |
| `GET /api/jobs` | List the user's jobs | **ReadAfterWrite** | Primary in the window, otherwise the secondary | 200 |

- Get returns 404 when the job does not exist, belongs to another user, or is deleted.

**Job Orchestrator** (UC 2.1 and the snapshot side of UC 1.1)

| Endpoint | Operation | Level | Target | Responses |
|---|---|---|---|---|
| `PUT /api/snapshots/{jobId}` | Upsert snapshot (the outbox relay's call) | Write | Primary of the owning shard | 200, 400 |
| `GET /api/snapshots/{jobId}` | Get snapshot | **Eventual** | HA replica of the owning shard | 200, 404 |
| `GET /api/shards` | List shards and bucket ranges | None | No database | 200 |
| `POST /api/shards/{shardId}/claims` | Claim due jobs of one shard (the timer's call) | **Strong**, fixed | Primary of that shard | 200, 404 |
| `POST /api/runs/{runId}/status` | Report a run status (the status consumer's call) | **Strong** read, then CAS and lock release | Primary of the owning shard | 200, 404, 409, 422 |
| `GET /api/runs/{runId}` | Get one run (display) | **Eventual** | HA replica of the owning shard | 200, 404 |
| `GET /api/jobs/{jobId}/runs` | Run history | **Eventual**, fixed | Named replica (shard 0), HA replica (shard 1) | 200, 400 |
| `GET /api/runs/overdue` | List overdue runs | **Eventual**, fixed | HA replica of every shard | 200, 400 |
| `POST /api/runs/overdue/timeout` | Time out overdue runs (the monitor's call) | **Eventual** nominates, **Strong** confirms | HA replicas, then the primary | 200, 400 |

- A run is addressed by its id, its job and its scheduled time. The scheduled time is the partition key (04_03 §5.3), so it must be a UTC value.

### 3.4 Flows

**ReadAfterWrite** (UC 1.1)

```mermaid
sequenceDiagram
  participant U as Author
  participant BL as Job Manager BL
  participant DAL
  participant P as job-details primary
  participant S as job-details secondary
  U->>BL: create job
  BL->>DAL: create
  DAL->>P: write (job, schedule, launch details, outbox)
  DAL->>DAL: record write for user and job
  BL-->>U: 201
  U->>BL: list jobs (within 5 s)
  BL->>DAL: list, ReadAfterWrite
  DAL->>P: read (recent-write, Strong)
  Note over U,S: After 5 s the same call reads the secondary (no-recent-write, Eventual)
```

**Status report** (UC 2.1): the BL owns the CAS input, so it reads Strong first.

```mermaid
flowchart TD
  A[Report status X for run R] --> B[Read R on the primary]
  B -->|missing| N[404 not found]
  B -->|status is already X| T{X terminal?}
  T -->|yes| L0[Release lock, idempotent]
  T -->|no| OK0[200 already in state]
  L0 --> OK0
  B -->|other status| V{Transition allowed?}
  V -->|no| I[422 invalid transition<br/>no write]
  V -->|yes| C[CAS on the primary:<br/>expected = status just read]
  C -->|lost| R[Read R again on the primary]
  R --> K[409 conflict with the current status]
  C -->|won| TT{X terminal?}
  TT -->|yes| L1[Release lock]
  TT -->|no| OK1[200 updated]
  L1 --> OK1
```

- Reading Strong first means the CAS input is never a replica's stale value (§1.4).
- A repeated report of the same terminal status still releases the lock. This repairs a first call that wrote the status but failed before the release.

**Time-out of overdue runs** (UC 2.1): "Eventual nominates, Strong confirms" (§1.4).

```mermaid
sequenceDiagram
  participant M as Monitor (endpoint)
  participant BL as Orchestrator BL
  participant H as HA replicas (all shards)
  participant P as Shard primary
  M->>BL: time out overdue (limit)
  BL->>H: overdue runs (Eventual, fan-out)
  H-->>BL: candidates
  loop each candidate
    BL->>BL: status can move to TimedOut?
    BL->>P: CAS status -> TimedOut
    alt CAS won
      BL->>P: release lock
      Note right of BL: counted as timed out
    else CAS lost, or the status cannot move
      Note right of BL: counted as skipped
    end
  end
  BL-->>M: candidates, timed out, skipped
```

- A candidate is skipped when the replica showed a stale status or the run moved on. A skipped run is not lost: the next scan sees its real status and nominates it again.
- The accepted cost is a delay of one scan for a run whose replica status lags its real one. A false nomination changes nothing.

### 3.5 Error contract

| Situation | Status | Where |
|---|---|---|
| Invalid input (field rules, missing or malformed identity header, non-UTC time, history size or scan limit out of range, route and body id differ) | 400 | Both |
| Job name already used by the same user | 409 | Job Manager |
| Job not found, not owned by the caller, or deleted | 404 | Job Manager |
| Snapshot or run not found | 404 | Orchestrator |
| Unknown shard | 404 | Orchestrator |
| Run status changed between the read and the CAS | 409, with the current status | Orchestrator |
| Status transition not allowed | 422, with the current status | Orchestrator |
| Anything else | 500 | Both |

### 3.6 Evidence for step 4

For one request the logs show, in order: the endpoint, the BL's decision, the DAL's consistency line (§2.4), the connection opened (role and server) and, for the Orchestrator, the shard and partition. Together they give the table the task asks for: operation, consistency asked, consistency applied, replica that served it. How to switch the logs on and run the services: [README](../job-scheduler/README.md#run-the-apis).
