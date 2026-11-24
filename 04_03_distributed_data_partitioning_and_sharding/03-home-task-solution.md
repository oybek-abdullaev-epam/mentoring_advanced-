# Distributed Data: Partitioning and Sharding

**Platform:** Azure. **Scope:** UC 1.1 Create a New Job, UC 2.1 Execute a Job At a Scheduled Time.

This builds on the Module 04_02 design ([03-home-task-solution.md](../04_02_distributed_data_replication/03-home-task-solution.md)): the same three databases, the same load assumptions (100,000 users, 1,000,000 active jobs, 10,000,000 runs a day), and the same per-database replication. Two earlier decisions are carried forward:
- Lesson 3: "the schedule can be sharded by job ID with one leader per shard", and "old execution history is partitioned by date and archived".
- Module 04_02 §4: on `job-orchestrator`, "beyond about 2× today's burst, shard; more vCores do not help".

## 1. Summary

| Database | Approach | Key | Strategy | Count |
|---|---|---|---|---|
| `job-details` | None | (future shard key: `UserId`) | n/a | 1 database |
| `job-orchestrator` | **Sharding** | `JobId` | Hash, 64 virtual buckets, static shard map | 2 shards now, 3 planned for year 3 |
| `job-orchestrator`, each shard | **Partitioning** | `JobRun.ScheduledFor`, `JobRunOutbox.CreatedAt` | Range, one partition per day, sliding window | ≈100 (`JobRun`) and ≈12 (`JobRunOutbox`) partitions per shard |
| `job-outputs` (Cosmos, analysis only) | Partitioning (built into the service) | `RunId` | Hash, managed by Cosmos DB | Automatic |

- **Sharding scales the write path.** Writes are capped by the log rate of one database and by one claim leader.
- **Partitioning manages data lifetime.** About 20M run and outbox rows a day must leave the database again, and dropping a whole day is a metadata operation instead of 20M row deletes.

## 2. Data growth and access patterns

### 2.1 Growth today

| Table | Database | New rows per day | Per month | Row size | Retention | Rows kept | Size |
|---|---|---|---|---|---|---|---|
| `Job` + `JobSchedule` + `JobLaunchDetails` | `job-details` | 40,000 writes; net ≈3,500 new rows | ≈110,000 net | ≈4 KB with indexes | Forever (soft delete) | 1M active, ≈5M by year 3 | 5 GB, ≤20 GB in 3 years |
| `JobOutbox` | `job-details` | 40,000 | 1.2M | 2.5 KB | 7 days | 280,000 | 0.7 GB |
| `JobScheduleSnapshot` | `job-orchestrator` | Net as `Job`; **10M updates** (`NextRunAt`, lock) | — | 3 KB | Forever | ≈1M active | 3 GB |
| `JobRun` | `job-orchestrator` | **10M** | **300M** | 0.5 KB | 90 days hot, then archived | 900M | **450 GB** |
| `JobRunOutbox` | `job-orchestrator` | **10M** | **300M** | 3 KB | 48 h | 20M | 60 GB |
| `JobOutputEntry` | `job-outputs` | 100M | 3B | 0.5 KB | 30-day TTL | 3B | 1.5 TB |

Net new `Job` rows come from Module 04_02 (5 GB growing to ≤20 GB in 3 years ≈ 4M more jobs ≈ 3,500 a day; soft-deleted jobs stay).

### 2.2 Projection

The only new assumption: **users grow 50% a year**, and jobs and runs grow with them.

| Metric | Today | Year 1 | Year 2 | Year 3 |
|---|---|---|---|---|
| Runs per day | 10M | 15M | 22.5M | 34M |
| Burst runs/s (top of the hour) | 5,000 | 7,500 | 11,250 | 16,900 |
| Burst log rate, `job-orchestrator` | ≈40 MB/s | ≈60 MB/s | ≈90 MB/s | ≈135 MB/s |
| `JobRun`, 90 days hot | 450 GB | 675 GB | 1.0 TB | 1.5 TB |
| `JobRunOutbox`, 48 h | 60 GB | 90 GB | 135 GB | 200 GB |
| `job-details` | 5 GB | ≈10 GB | ≈15 GB | ≤20 GB |

Size is not the problem: Hyperscale holds 128 TB. The problem is the log rate: **100 MiB/s per database at every size from 2 to 80 vCores** ([vCore limits](https://learn.microsoft.com/azure/azure-sql/database/resource-limits-vcore-single-databases)). One database reaches that limit in year 2.

### 2.3 Query patterns

| # | Operation | Table | Predicate | Kind | Frequency |
|---|---|---|---|---|---|
| Q1 | Create, edit, delete a job | `Job` + 1:1 tables + `JobOutbox` | `Id`; uniqueness `(UserId, Name)` | Point write | 0.5/s avg, 50/s design |
| Q2 | Get job, list jobs of a user | `Job` | `Id`; `UserId` | Point; **by user** | 12/s avg, 500/s design |
| Q3 | Job outbox relay | `JobOutbox` | `ProcessedAt IS NULL` order by `CreatedAt` | Time-ordered queue | Continuous, small |
| Q4 | Snapshot upsert | `JobScheduleSnapshot` | `JobId` | Point write | 0.5/s avg |
| Q5 | Due-job claim | `JobScheduleSnapshot` → `JobRun`, `JobRunOutbox` | `NextRunAt <= now`, then per `JobId` | **Time range across all jobs**, then point writes | 116 runs/s avg, 5,000/s burst |
| Q6 | Status CAS, lock release, sequence number | `JobRun`, `JobScheduleSnapshot` | `RunId`; `JobId` | Point write | ≈2 per run |
| Q7 | Run outbox relay | `JobRunOutbox` | `ProcessedAt IS NULL` order by `CreatedAt` | Time-ordered queue | As Q5 |
| Q8 | Stuck-run scan | `JobRun` | `Status IN (Pending, Running) AND Deadline < now` | **Time range across all jobs** | Every 10 s |
| Q9 | Run history | `JobRun` | `JobId`, newest `ScheduledFor` first | Per job, **time-ordered** | 50–200/s |
| Q10 | Get one run | `JobRun` | `RunId` | Point | Monitoring |
| Q11 | Run logs | `JobOutputEntry` | `RunId` | Per run | ≈50/s |
| Q12 | Purge | `JobRun`, `JobRunOutbox`, `JobOutbox` | Older than the retention window | **Time range delete** | Daily |

Conclusions:
- `job-details` is small, read-mostly and accessed by `Id` and `UserId`. Nothing in it is time-based.
- `job-orchestrator` is write-bound. Every write path (Q4–Q7) touches **one job**. Only the scans (Q5's due query, Q8) cross all jobs, and they are time-based.
- `JobRun` and `JobRunOutbox` are time-series tables: insert today, read recent days, delete after N days.
- No orchestrator query filters runs by user.

## 3. Partitioning vs sharding

| Database | Limit we hit | Fix | Decision |
|---|---|---|---|
| `job-details` | None. 20 GB and 50 writes/s by design are far inside one BC database. | Read scale-out from 04_02 covers reads | **Neither** |
| `job-orchestrator`, write rate | 100 MiB/s log cap per database; one claim leader per database | Spread writes over several primaries | **Sharding** |
| `job-orchestrator`, data lifetime | 20M rows a day inserted **and** deleted; history scans grow with retention | Drop whole days; skip old days in queries | **Partitioning** |
| `job-outputs` | Already handled by Cosmos DB | Hash partition by `RunId` | Keep as in 04_02 |

**Why sharding, not only partitioning:** partitioning splits a table inside one database. It still shares one transaction log, one primary compute and one leader, so it does not raise the write ceiling. Only separate databases (shards) do.

**Alternatives tried first, and why they are not enough:**
- Scale up: more vCores do not raise the log cap (100 MiB/s at 2–80 vCores). Premium-series raises it to 150 MiB/s, which postpones sharding by about one year (≈90 MB/s in year 2 is above 50% of 150).
- Read replicas: they scale reads. The bottleneck is writes.
- Batching and a set-based claim (04_02 §4): fewer commits, but about the same log bytes per run. Still worth doing per shard.
- Caching: does not apply to writes.
- Functional split: already done. Each service has its own database (vertical partitioning by service), and `Job` is already split into three 1:1 tables.

**Why partitioning as well:** a row-by-row purge of 10M runs and 10M outbox rows (30 GB) a day logs every deleted row, holds locks on the hottest tables, and leaves ghost records to clean up. Run in a nightly window it competes with the top-of-the-hour bursts. `TRUNCATE TABLE ... WITH (PARTITIONS (n))` removes a day in milliseconds and logs only page deallocations. Daily partitions also let history and scan queries skip old days.

## 4. Sharding design (`job-orchestrator`)

### 4.1 Number of shards

Target: each shard stays at **≤50% of the log cap at burst** (≈50 MB/s). The other half is headroom for:
- an estimate that 04_02 has not yet confirmed with a load test;
- replica throttling (`RBIO_RG_REPLICA`, 04_02 §4);
- skew between shards (§4.7).

Shards needed = ceiling(burst log rate ÷ 50 MB/s):

| | Today | Year 1 | Year 2 | Year 3 |
|---|---|---|---|---|
| Burst log rate | 40 MB/s | 60 MB/s | 90 MB/s | 135 MB/s |
| Shards needed | 1 | 2 | 2 | 3 |
| Per shard with 2 shards | 20 MB/s | 30 MB/s | 45 MB/s | 68 MB/s ✗ |
| Per shard with 3 shards | | | | 45 MB/s |

**Decision: 2 shards now, plan a 3rd for year 3.** One shard would fit today at about 80% of the target. Two shards are chosen now because:
- one database runs out of headroom within the first year;
- each shard has its own claim leader, so the burst per leader is halved (5,000 → 2,500 runs/s);
- the expensive change is going from 1 database to N, because every caller must start passing the shard key. After that, adding a shard is a map change plus moving buckets (§4.7).

**Trigger for the next shard:** burst log rate on any shard above 50% of the cap for a week, or claim lag above 10 s at the top of the hour.

| Shard | Database | Compute | Replicas | Buckets |
|---|---|---|---|---|
| 0 | `job-orchestrator` (existing) | As in 04_02 | 1 HA + named `job-orchestrator-reporting` | 0–31 |
| 1 | `job-orchestrator-shard-1` (new) | Hyperscale serverless, same server | 1 HA, no named replica; `Reporting` falls back to `ReadOnly` | 32–63 |

Production gives every shard the 04_02 production topology (2 HA plus a named replica, zone redundancy, a geo-secondary). The demo keeps shard 1 minimal to save cost.

### 4.2 Strategy: hash with virtual buckets

```
bucket = JobId byte[15] mod 64          (0..63)
shard  = shardMap[bucket]               (bucket ranges → shard)
```

- **Hash, not range or list.** The key is a GUID with no meaningful order, and the goal is an even spread of writes.
- **The hash is the GUID's own last byte.** Job ids are UUID v7 (`Ids.NewId`). Their last byte is part of the 62 random bits, so it is already uniformly distributed and needs no extra hash function. 256 is a multiple of 64, so each bucket gets exactly 1/64 of the values.
  - .NET `Guid.ToByteArray()[15]` and T-SQL `SUBSTRING(CAST(JobId AS BINARY(16)), 16, 1)` read the same byte, so placement can be checked with SQL on each shard.
  - `Guid.GetHashCode()` is not used. It is randomized per process, so different services would route the same job to different shards.
- **Virtual buckets, not `hash mod shardCount`.** With plain modulo, going from 2 to 3 shards moves about 2/3 of all jobs. With buckets, only the buckets assigned to the new shard move: about 1/3 of jobs, a bucket at a time. 64 buckets allow up to 64 shards.
- **Static shard map in configuration.** Each shard has a connection string, reporting database name and bucket range. A pure resolver (`JobId` → bucket → shard) sits next to the existing `ConnectionStringRouter`, so it is unit-testable and needs no I/O.
  - Rejected, Elastic Database client library (`ShardMapManager`): an extra catalog database and library for a map that changes once a year.
  - Rejected, a shard map table: also an extra catalog database. The map would have to be cached, and a stale cache would route writes to the wrong shard.

### 4.3 Shard key: `JobId`

- **No cross-shard transactions.** Every UC 1.1 and UC 2.1 transaction is about one job:
  - snapshot upsert;
  - the claim of a job (advance `NextRunAt`, singleton lock, `JobRun` insert, `JobRunOutbox` insert);
  - status CAS;
  - lock release.
- **Integrity stays local.** `UQ(JobId, ScheduledFor)`, the claim idempotency guard, is enforced inside one shard, and so is the foreign key `JobRun → JobScheduleSnapshot`.
- **Even spread.** About 1M jobs give ≈15,600 jobs per bucket, so per-job differences in run frequency average out.
- **Fits the operating model.** Lesson 3 already planned one leader per shard keyed by job ID.
- **The key is everywhere.** `JobId` is in the job-details outbox payload, `ClaimedRun`, `ExecuteJobPayload`, and `ReleaseLockAsync`.

| Rejected key | Why |
|---|---|
| `UserId` | Large users create hot shards. The due query crosses users anyway, and nothing on the orchestrator queries by user. |
| `NextRunAt` or `ScheduledFor` range | All due work lands on the "now" shard. That is the definition of a hot shard. |
| `RunId` | Splits a claim across shards: the snapshot lives by job, the run by run. |
| Region or tenant list | One region, no tenant tiers. |

### 4.4 Data placement

| Table | Sharded by | Note |
|---|---|---|
| `JobScheduleSnapshot` | `JobId` | |
| `JobRun` | `JobId` (shard), `ScheduledFor` (partition) | Run lives with its job |
| `JobRunOutbox` | `JobId` of the run (shard), `CreatedAt` (partition) | Written in the claim transaction |

Every shard has the same schema. There is no global table and no reference data to replicate.

### 4.5 Operation routing

| Operation | Routing | Key the caller supplies | Change |
|---|---|---|---|
| `UpsertAsync` (snapshot) | Single shard | `JobId` from the snapshot | None |
| Snapshot `GetAsync` | Single shard | `JobId` | None |
| `ClaimDueJobsAsync` | **Per shard**: one leader per shard claims only its shard | Shard | New shard argument |
| `TryUpdateStatusAsync`, `SetServiceBusSequenceNumberAsync`, `GetRunAsync` | Single shard, single partition | `JobId`, `ScheduledFor`, `RunId` | **Adds `JobId` + `ScheduledFor`** |
| `ReleaseLockAsync` | Single shard | `JobId` (already passed) | None |
| `GetPendingRunOutboxAsync`, `MarkRunOutboxProcessedAsync` | **Per shard**: one relay per shard | Shard; outbox `Id` + `CreatedAt` | New shard argument, adds `CreatedAt` |
| `GetRunHistoryAsync` | Single shard (named replica on shard 0, HA on shard 1) | `JobId` | None |
| `GetOverdueRunsAsync` | **Fan-out** to every shard's HA replica in parallel, merged by `Deadline`, top `limit` | None | Fan-out + merge |

Where callers get the keys:
- Runners receive `JobId` and `ScheduledFor` in `ExecuteJobPayload` and echo them in status messages.
- The relay reads them from the outbox row.
- The overdue scan returns them in `JobRunView`.

Every operation logs bucket, shard and partition at Debug level, alongside the 04_02 routing log.

```mermaid
flowchart LR
  REL["Job outbox relay<br/>(job-details)"]
  L0["Scheduler leader + run relay<br/>shard 0"]
  L1["Scheduler leader + run relay<br/>shard 1"]
  ST["Status consumers"]
  MON["Stuck-run scan"]
  R{{"Shard resolver<br/>bucket = JobId byte15 mod 64"}}
  subgraph S0["Shard 0: buckets 0-31"]
    P0[("job-orchestrator<br/>primary")]
    H0[("HA replica")]
    N0[("job-orchestrator-reporting")]
  end
  subgraph S1["Shard 1: buckets 32-63"]
    P1[("job-orchestrator-shard-1<br/>primary")]
    H1[("HA replica")]
  end
  REL -- "Upsert(JobId)" --> R
  ST -- "Status CAS, ReleaseLock<br/>(JobId, ScheduledFor, RunId)" --> R
  R --> P0
  R --> P1
  L0 -- "Claim, outbox" --> P0
  L1 -- "Claim, outbox" --> P1
  MON -- "fan-out, merge" --> H0
  MON -- "fan-out, merge" --> H1
  P0 -.-> H0
  P0 -.-> N0
  P1 -.-> H1
```

### 4.6 Leaders and background workers

- Each shard has its own Blob Storage lease (`scheduler-leader-shard-{n}`). Leaders for different shards can run on the same or different Orchestrator instances.
- A leader failover affects only its shard. `UPDLOCK, READPAST` and `UQ(JobId, ScheduledFor)` keep overlapping claimers safe, as in 04_02.
- The run outbox relay and the partition maintenance job (§5.2) also run once per shard.

### 4.7 Hot shards and resharding

**Why no hot shard is expected:**
- The key is uniformly random, so each shard gets the same share of jobs.
- A "hot job" is bounded: the smallest step is 1 minute, so at most 1,440 runs a day per job. That is noise among ≈15,600 jobs per bucket.
- The top-of-the-hour burst is spread by job, not by time, so every shard takes its share of the burst at the same moment.
- Remaining skew: with 3 shards, 64 buckets split 22/21/21 (≈5% imbalance). Accepted.

**Detection:** per-shard log rate, `RBIO_RG_REPLICA` waits and claim lag, the same signals as 04_02 §7 but per shard.

**Mitigation: move buckets** (documented, not automated):
1. Create the target shard with the same schema.
2. For the moving bucket, the source leader stops claiming its jobs, and the job-details relay holds that bucket's messages. The outbox retries, so nothing is lost.
3. Copy the bucket's snapshots, hot runs and unprocessed run outbox rows to the target.
4. Change the shard map and redeploy.
5. Delete the source rows.

Runs of that bucket are delayed for the copy time only. Other buckets are not affected.

**Secondary indexes are local to each shard.** There is no global index. A query without `JobId` (the stuck-run scan) must ask every shard. That is acceptable for one scan every 10 s. A future "all runs of a user" view would need a fan-out or an analytics store.

## 5. Partitioning design (inside each shard)

### 5.1 Layout

| Table | Partition column | Function | Granularity | Hot retention | Partitions | Purge |
|---|---|---|---|---|---|---|
| `JobRun` | `ScheduledFor` | `pf_JobRun_Day`, `RANGE RIGHT`, `DATETIME2(3)` | 1 day (UTC midnight) | 90 days | ≈100 (90 past + today + 7 future + 2 edge) | Archive, then `TRUNCATE ... WITH (PARTITIONS)` |
| `JobRunOutbox` | `CreatedAt` | `pf_JobRunOutbox_Day`, `RANGE RIGHT` | 1 day | 48 h (effective 2–3 days) | ≈12 (2 past + today + 7 future + 2 edge) | `TRUNCATE ... WITH (PARTITIONS)` |

- Range, not hash, inside a shard: the reason to partition is time (purge and recent-day queries). Writes are already spread by sharding.
- Partition count = days kept + today + 7 empty future days (so a new day never has to split a partition that already holds data) + 2 edge partitions (`RANGE RIGHT` always has one partition below the first boundary and one above the last; both stay empty).
- Each table has its own scheme. All partitions go on `[PRIMARY]` because Azure SQL Database has no user filegroups. The benefit is manageability, not I/O placement.
- All inserts go to today's partition. That is not a hotspot: the clustered key leads with a random v7 `Id`, so inserts spread across today's B-tree (`Ids.cs`).
- Daily granularity keeps the partition count small (far below the 15,000 limit) and matches the daily purge. Hourly outbox partitions would trim retention to exactly 48 h at the cost of 24 times more maintenance. Not worth it.

**Not partitioned:**
- `JobScheduleSnapshot`: no time dimension, and every row is hot.
- `job-details` tables: small and keyed by job and user.
- `JobOutbox`: 280,000 rows; a batched `DELETE` is enough.

### 5.2 Sliding window

A daily maintenance job per shard (outside the DAL, like the 04_02 cleanup jobs):
1. `SPLIT` to keep 7 empty future days. Splitting an empty partition is metadata only, which is why the window stays ahead.
2. `JobRun`: archive partitions older than 90 days (`SWITCH` to a staging table, export; the archive store is out of scope), then `TRUNCATE ... WITH (PARTITIONS (n))`.
3. `JobRunOutbox`: truncate partitions that are entirely older than 48 h. **Guard:** if a partition still has `ProcessedAt IS NULL` rows, skip it and alert. Undelivered messages are never dropped.
4. `MERGE` the emptied boundary.

### 5.3 Schema consequences

- **Primary keys include the partition column.** `PK_JobRun (Id, ScheduledFor)` and `PK_JobRunOutbox (Id, CreatedAt)`.
  - A unique index on a partitioned table must contain the partition column to be aligned.
  - `Id` alone is no longer enforced unique. It is a v7 GUID, so this is accepted.
- **All indexes are aligned**, a requirement for `TRUNCATE ... WITH (PARTITIONS)`.
  - `UQ(JobId, ScheduledFor)` already contains the column.
  - The filtered `IX_JobRun_Overdue` and `IX_JobRunOutbox_Pending` are built on the scheme.
- **`FK_JobRunOutbox_JobRun` is dropped.** A table referenced by a foreign key cannot be truncated, and the two tables have different windows. Integrity is kept by the claim, which inserts both rows in one transaction.
- **`FK_JobRun_Snapshot` stays.** `JobRun` is the referencing side, so truncation is allowed, and both tables live on the same shard.
- **Point lookups carry the partition column.** A seek by `Id` alone would probe all ≈100 partitions. That is why run operations take `ScheduledFor` (§4.5).
  - `GetRunHistoryAsync` seeks `JobId` in each partition, newest first. That is cheap, and an optional time bound would cut it further.

## 6. Consequences and trade-offs

- **Stuck-run scan fans out:** one query per shard instead of one. Each shard returns at most `limit` rows, and the DAL merges by `Deadline`. If a shard is down, the scan returns the others and logs a warning, because the scan only nominates candidates (04_02 §6).
- **No global ordering of runs:** each shard claims on its own clock-driven loop. Nothing depends on order across jobs.
- **Cross-shard reporting** ("all runs between 10:00 and 11:00") becomes a fan-out over named replicas. A larger reporting need would go to an analytics store fed from the shards. Out of scope.
- **API change:** run operations need `JobId` and `ScheduledFor` (§4.5). Callers already have both values.
- **Static map:** changing the shard map needs a redeploy. That is acceptable for an event that happens about once a year, and it keeps routing free of runtime lookups.
- **Cost:** one more Hyperscale database (demo: serverless 0.5–2 vCores, 1 HA replica).
- **Demo topology differs per shard:** shard 1 has no named replica, so its history reads use the HA replica. The routing code still handles a per-shard reporting database name.
- **Replication is unchanged:** each shard is a 04_02 Hyperscale database with its own replicas and lag. Shards replicate and fail over independently.
- **The outbox loses its foreign key:** an orphaned outbox row is now possible only through a manual delete. Partition truncation removes outbox rows before their runs, never the other way round, because the outbox window is shorter.
