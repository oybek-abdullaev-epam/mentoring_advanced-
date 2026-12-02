# Azure Portal setup guide — replicated and sharded `job-details` / `job-orchestrator`

This is the **configuration document** for lessons 4.2 (replication, task §2) and 4.3 (partitioning and sharding, task part 2). You build the replicated and sharded topology **by hand in the Azure Portal**, apply the SQL scripts from [`../../db/`](../../db/README.md), verify replication, sharding and partitioning, configure the DAL, and tear everything down. There is no IaC and there are no scripts: the point is to learn where every replication and sharding setting lives. `az` is used only for `az login` and read-only checks (`show` / `list` / `exists`).

Lesson 4.3 adds a second `job-orchestrator` shard (step 4b), partitioned `JobRun` / `JobRunOutbox` tables on every shard (step 6), and the verification and DAL steps 7b and 9b. If you already built the 4.2 stack, you only need steps 4b, 6, 7b, 9, 9b and 10.

> ## ⚠️ COST WARNING
> **~$2.50/h while it exists (≈ $60/day if forgotten — more than the whole $50 monthly credit) — delete the resource group in the same session** (step 10). `job-details` is provisioned Business Critical and bills $1.36/h flat; nothing here auto-pauses. Create the budget alert in step 0 **before** creating any resource.

Contents: [Reference](#reference) · [Step 0](#0-before-you-start) · [1](#1-resource-group) · [2](#2-logical-server) · [3](#3-job-details) · [4](#4-job-orchestrator) · [4b](#4b-job-orchestrator-shard-1) · [5](#5-named-replica) · [6](#6-apply-the-schema-and-seed) · [7](#7-verify-replication) · [7b](#7b-verify-sharding-and-partitioning) · [8](#8-observe-replication-learning) · [9](#9-configure-the-dal) · [9b](#9b-capture-the-dal-debug-log) · [10](#10-teardown) · [11](#11-troubleshooting)

---

## Reference

### 1. Topology

```mermaid
flowchart LR
  subgraph RG["rg-jobscheduler-repl-eus"]
    subgraph EUS["sql-jobscheduler-{suffix}-eus (eastus, Entra-only)"]
      JD[("job-details<br/>Business Critical 2 vCores<br/>primary R/W")]
      JDS[("BC readable secondary<br/>read-only")]
      JDH[("other BC secondaries<br/>not exposed for reads, failover targets")]
      JO[("job-orchestrator<br/>Hyperscale serverless<br/>primary R/W")]
      JOR[("HA replica #1<br/>read-only")]
      JON[("job-orchestrator-reporting<br/>named replica, read-only")]
      JO1[("job-orchestrator-shard-1<br/>Hyperscale serverless<br/>primary R/W, buckets 32-63")]
      JO1R[("HA replica #1<br/>read-only")]
    end
  end
  JD == "sync commit to quorum,<br/>async redo" ==> JDS
  JD == "sync commit to quorum" ==> JDH
  JO -. log apply, async .-> JOR
  JO -. log apply, async .-> JON
  JO1 -. log apply, async .-> JO1R
```

`job-orchestrator` is shard 0 (buckets 0-31) and `job-orchestrator-shard-1` is shard 1 (buckets 32-63). `job-details` is not sharded.

`<suffix>` is a short lowercase token you pick once (e.g. `oa42`) so the server name is globally unique. Use it verbatim in every name.

| Resource | Name | Region | Notes |
|---|---|---|---|
| Resource group | `rg-jobscheduler-repl-eus` | eastus | holds everything; tags `project=job-scheduler`, `lesson=4.2-replication` on the 4.2 resources and `lesson=4.3-sharding` on `job-orchestrator-shard-1` |
| Logical server | `sql-jobscheduler-<suffix>-eus` | eastus | hosts `job-details`, `job-orchestrator`, `job-orchestrator-reporting`, `job-orchestrator-shard-1` |

The BC secondaries and the Hyperscale HA replicas are **not separate resources**: they come with the database and share its name and server.

#### Sharding and partitioning

Design: [solution §4 sharding](../../../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md#4-sharding-design-job-orchestrator) and [§5 partitioning](../../../04_03_distributed_data_partitioning_and_sharding/03-home-task-solution.md#5-partitioning-design-inside-each-shard).

| Level | Rule |
|---|---|
| Bucket | `bucket = JobId.ToByteArray()[15] % 64`. In T-SQL: `CAST(SUBSTRING(CAST(JobId AS BINARY(16)), 16, 1) AS INT) % 64`. It is the last two hex digits of the GUID string, so seed ids show their bucket. |
| Shard map | Static, in configuration: shard 0 = buckets 0–31, shard 1 = buckets 32–63 |
| Placement | Every row of `JobScheduleSnapshot`, `JobRun` and `JobRunOutbox` lives on the shard of its `JobId`. Same schema on every shard. |
| `JobRun` partitions | `pf_JobRun_Day` / `ps_JobRun_Day`, `RANGE RIGHT` on `ScheduledFor` (`DATETIME2(3)`), one partition per UTC day. Window D−90 … D+7 = 98 boundaries = **99 partitions**. Retention 90 days. |
| `JobRunOutbox` partitions | `pf_JobRunOutbox_Day` / `ps_JobRunOutbox_Day`, on `CreatedAt`. Window D−2 … D+7 = 10 boundaries = **11 partitions**. Retention 2 days. |
| Maintenance | `dbo.usp_MaintainPartitions`: splits 7 empty days ahead, truncates expired partitions, merges the emptied boundaries. It never truncates an outbox partition that still has `ProcessedAt IS NULL` rows. |

D is today's UTC date when `001_schema.sql` first ran. The maintenance procedure slides the window afterwards.

#### Configuration applied (part 2)

**What is configured**

| Shard | Database | Tier | Replicas | Buckets |
|---|---|---|---|---|
| 0 | `job-orchestrator` (created empty, same name as in 04_02) | Hyperscale serverless Gen5, 0.5–2 vCores | 1 HA + named `job-orchestrator-reporting` | 0–31 |
| 1 | `job-orchestrator-shard-1` (created empty) | Hyperscale serverless Gen5, 0.5–2 vCores | 1 HA, no named replica | 32–63 |

Both shards start as empty databases. `001_schema.sql` creates `JobRun` and `JobRunOutbox` only when they do not exist, so it does not convert tables from the 04_02 layout. If you reuse a `job-orchestrator` database that already has the 04_02 tables, drop it (or those tables) first and recreate it empty.

| Schema change on every shard | Detail |
|---|---|
| `JobRun` keys | `PK_JobRun (Id, ScheduledFor)` clustered, `UQ_JobRun_JobId_ScheduledFor (JobId, ScheduledFor)` and filtered `IX_JobRun_Overdue (Deadline)`, all on `ps_JobRun_Day(ScheduledFor)` (aligned) |
| `JobRunOutbox` keys | `PK_JobRunOutbox (Id, CreatedAt)` clustered and filtered `IX_JobRunOutbox_Pending (CreatedAt)`, on `ps_JobRunOutbox_Day(CreatedAt)` |
| Foreign keys | `FK_JobRunOutbox_JobRun` **dropped** (a referenced table cannot be truncated; the claim inserts both rows in one transaction). `FK_JobRun_Snapshot` kept. |
| `JobScheduleSnapshot` | Unchanged, not partitioned |
| `dbo.usp_MaintainPartitions` | Created by `001_schema.sql`, which also runs it once at the end. Production would archive `JobRun` partitions (`SWITCH` to a staging table, export) before truncating them; out of scope here. |

**Implementation steps**

1. [Step 4b](#4b-job-orchestrator-shard-1): create `job-orchestrator-shard-1` in the Portal.
2. [Step 6](#6-apply-the-schema-and-seed): `db/job-orchestrator/001_schema.sql` on both shards, then `db/job-orchestrator/002_seed.sql` with each shard's `-v FirstBucket=… LastBucket=…`.
3. [Step 7b](#7b-verify-sharding-and-partitioning): `db/verify-sharding.sql` on both shards and on shard 1's HA replica, plus `EXEC dbo.usp_MaintainPartitions;`.
4. [Step 9](#9-configure-the-dal) and [9b](#9b-capture-the-dal-debug-log): configure the shard map in the DAL and capture its Debug log.

**Seed distribution.** 263 rows over both levels: the 3 original jobs (buckets 1–3, shard 0 only) plus 64 jobs, one per bucket, each with 2 runs and 1 outbox row.

| Shard | Buckets | `JobScheduleSnapshot` | `JobRun` | `JobRunOutbox` |
|---|---|---|---|---|
| 0 | 0–31 | 35 | 66 | 34 |
| 1 | 32–63 | 32 | 64 | 32 |
| Total | | 67 | 130 | 66 |

| `JobRun` partition (day) | Rows, shard 0 | Rows, shard 1 | `JobRunOutbox` partition (day) | Rows, shard 0 | Rows, shard 1 |
|---|---|---|---|---|---|
| D−3 | 16 | 16 | | | |
| D−2 | 16 | 16 | | | |
| D−1 | 18 | 16 | D−1 | 18 | 16 |
| D | 16 | 16 | D | 16 | 16 |

- **Shards:** the bucket sits in the last two hex digits of every seed id, so a reader can see the shard of a row from its id. Both shards have rows, and `verify-sharding.sql` finds 0 rows outside a shard's range.
- **Partitions:** runs are spread evenly over 4 daily `JobRun` partitions and the outbox over 2, so the distribution query shows several partitions with rows, not one.
- Shard 0 has 2 extra rows on D−1: the original 4.2 runs and outbox rows, moved to D−1 so they stay inside the window.

**Evidence** (you capture it in Azure; the folder is [`04_03_distributed_data_partitioning_and_sharding/evidence/`](../../../04_03_distributed_data_partitioning_and_sharding/evidence/)):

| File | Created in | Shows |
|---|---|---|
| [`portal_shards.png`](../../../04_03_distributed_data_partitioning_and_sharding/evidence/portal_shards.png) | step 4b | the three orchestrator databases on the server |
| [`portal_query_editor_partitions.png`](../../../04_03_distributed_data_partitioning_and_sharding/evidence/portal_query_editor_partitions.png) | step 7b | rows per daily partition on shard 1 |
| `verify-sharding-<UTC timestamp>.txt` (in the same folder) | step 7b | misplaced rows, buckets, partition distribution, maintenance on both shards |
| [`dal-shard-routing-log.txt`](../../../04_03_distributed_data_partitioning_and_sharding/evidence/dal-shard-routing-log.txt) | step 9b | the DAL's shard and partition Debug lines |

### 2. Configuration parameters

**Database settings** (the step-by-step part uses exactly these values):

| Setting | `job-details` | `job-orchestrator` (shard 0) | `job-orchestrator-reporting` | `job-orchestrator-shard-1` (shard 1) |
|---|---|---|---|---|
| Service tier / compute | Business Critical, **Provisioned**, Gen5 (`BC_Gen5_2`) | Hyperscale, **Serverless**, Gen5 (`HS_S_Gen5`) | Hyperscale named replica, Serverless Gen5 | Hyperscale, **Serverless**, Gen5 (`HS_S_Gen5`) |
| vCores | 2 (smallest BC size) | max 2 / min 0.5 | max 2 / min 0.5 | max 2 / min 0.5 |
| Auto-pause | n/a (provisioned) | n/a (Hyperscale serverless has no auto-pause) | n/a | n/a |
| Replicas | BC built-in: up to 3 secondaries, **only one** readable at a time; **Read scale-out = Enabled** | **1** HA replica | 0 HA replicas | **1** HA replica, **no named replica** |
| Zone redundancy | No | No | No | No |
| Backup storage redundancy | Locally-redundant (LRS) | LRS | (inherits) | LRS |
| Replication | BC replica set: synchronous commit to a quorum of secondaries, asynchronous redo on the readable secondary | log service → HA replica + named replica (async apply) | named replica of `job-orchestrator`, same server. If serverless is not offered for named replicas, use provisioned Hyperscale Gen5 2 vCores | log service → HA replica (async apply). `Reporting` reads fall back to the HA replica |

**Server settings:**

| Setting | Value |
|---|---|
| Authentication | **Microsoft Entra-only authentication**; Entra admin = the signed-in user; no SQL admin login/password |
| Networking | public endpoint; firewall rule *Add your client IPv4 address* (rule name `allow-client-ip`); *Allow Azure services and resources to access this server* = **No** |
| Minimum TLS version | **1.2** |
| Connection policy | Default |
| Tags | `project=job-scheduler`, `lesson=4.2-replication` (`lesson=4.3-sharding` on `job-orchestrator-shard-1`) |

### 3. Replication mode per database

**`job-details` — Business Critical**
- Single leader: one R/W primary replica.
- The database runs on a replica set of 1 primary + **up to 3 secondaries** (Always On availability-group technology). Each replica has its own copy of the data on **local SSD**.
- A commit is acknowledged only after it is hardened on the primary **and a quorum of secondaries** (synchronous commit). So a node failure loses nothing (**RPO 0**), and the service fails over automatically within seconds.
- The log **redo** on the secondaries is asynchronous. The one **readable secondary** (read scale-out, reached with `ApplicationIntent=ReadOnly` on the primary's connection string, no extra cost) is therefore eventually consistent; the lag is typically tens of milliseconds to single-digit seconds, with **no fixed upper bound** (it grows when the replica is busy).
- **Only one secondary is readable at any given time.** You can't choose it, and there is no load-balancing across secondaries. If a different secondary becomes the readable one (after a failover), a reconnecting session may see a slightly different point in time.
- Quorum settings: **applicable, but fixed by the service** (commit quorum of the replica set; not configurable). There are no leaderless/quorum reads.
- No geo-replication in the demo. Regional DR (a geo-secondary in a failover group, asynchronous, RPO ≤ 5 s) is a production option only.

**`job-orchestrator` — Hyperscale**
- Single leader: one R/W primary compute.
- Commits are hardened **synchronously** in the Hyperscale **log service** (durable landing zone), so compute failure loses nothing (RPO 0).
- The **HA replica** and the **named replica** are compute nodes that apply the log **asynchronously**, so reads on them are eventually consistent (lag typically milliseconds to seconds).
- HA replica: a **failover target** and a read scale-out reached with `ApplicationIntent=ReadOnly` on the primary's connection string.
- Named replica: an independent read-only database name on the same server with its own compute size. It is **not** a failover target, which is why it is the right place for history and reporting queries.
- Quorum settings: **N/A** (no quorum or leaderless reads in Hyperscale).

**`job-orchestrator-shard-1` — Hyperscale**
- Same mechanism as `job-orchestrator`: one R/W primary, synchronous log service, one HA replica applying the log asynchronously.
- No named replica, so reporting and history reads use the HA replica. Shards replicate and fail over independently.

### 4. Read routing

DAL role → connection string → physical target (see [§9.2 Routing](../../../04_02_distributed_data_replication/03-home-task-solution.md#92-routing)). `ConsistencyLevel.Strong` → `ReadWrite`, `ConsistencyLevel.Eventual` → `ReadOnly`. All databases use the **same server name** for every role; the gateway routes by application intent. The orchestrator shard is chosen first, from the job's bucket (see [Sharding and partitioning](#sharding-and-partitioning)); the role rules then apply per shard.

| Database | DAL role | Connection string used (key) | Router adds | Physical target |
|---|---|---|---|---|
| `job-details` | `ReadWrite` | `JobDetails:ConnectionString` (eus server) | `ApplicationIntent=ReadWrite` | BC primary replica |
| `job-details` | `ReadOnly` | `JobDetails:ConnectionString` | `ApplicationIntent=ReadOnly` | BC readable secondary |
| `job-details` | `Reporting` | no `ReportingDatabase` ⇒ falls back to the `ReadOnly` rule | `ApplicationIntent=ReadOnly` | BC readable secondary |
| `job-orchestrator` (shard 0) | `ReadWrite` | `JobOrchestratorShards:0:ConnectionString` (eus server) | `ApplicationIntent=ReadWrite` | primary |
| `job-orchestrator` (shard 0) | `ReadOnly` | `JobOrchestratorShards:0:ConnectionString` | `ApplicationIntent=ReadOnly` | HA replica |
| `job-orchestrator` (shard 0) | `Reporting` | `JobOrchestratorShards:0:ConnectionString` with `Database` swapped to `JobOrchestratorShards:0:ReportingDatabase` | `ApplicationIntent=ReadOnly` | named replica `job-orchestrator-reporting` |
| `job-orchestrator-shard-1` | `ReadWrite` | `JobOrchestratorShards:1:ConnectionString` (eus server) | `ApplicationIntent=ReadWrite` | primary |
| `job-orchestrator-shard-1` | `ReadOnly` | `JobOrchestratorShards:1:ConnectionString` | `ApplicationIntent=ReadOnly` | HA replica |
| `job-orchestrator-shard-1` | `Reporting` | no `ReportingDatabase` ⇒ falls back to the `ReadOnly` rule | `ApplicationIntent=ReadOnly` | HA replica |

### 5. Cost

Prices from the Azure Retail Prices API (checked 2026-11-17, USD, eastus):

| Meter | Price |
|---|---|
| Business Critical Gen5 compute, 2 vCores (provisioned), per hour | **$0.60887** |
| Business Critical SQL license, per vCore-hour | **$0.375** |
| Hyperscale serverless primary compute, per vCore-hour | **$0.585** |
| Hyperscale serverless replica (HA or named) compute, per vCore-hour | **$0.378** |

No auto-pause anywhere, so every database bills while it exists. The BC readable secondary is included in the BC price. Storage is negligible.

| Idle cost | $/h |
|---|---|
| `job-details` BC 2 vCores: 0.60887 + 2 × 0.375 | 1.359 |
| `job-orchestrator` primary (0.5 vCore floor): 0.5 × 0.585 | 0.293 |
| HA replica + named replica (0.5 vCore floor): 2 × 0.5 × 0.378 | 0.378 |
| **Subtotal, lesson 4.2** | **≈ $2.03/h ≈ $49/day** |
| `job-orchestrator-shard-1` primary (0.5 vCore floor): 0.5 × 0.585 | 0.293 |
| `job-orchestrator-shard-1` HA replica (0.5 vCore floor): 0.5 × 0.378 | 0.189 |
| **Total, lessons 4.2 + 4.3** | **≈ $2.50/h ≈ $60/day** |

Shard 1 adds about $0.48/h. Under test load (both Hyperscale databases at 2 vCores) it can reach ~$5/h; a 3-hour session costs roughly $8–15. **Always delete the resource group in the same session.**

---

## Step-by-step

Every step: **Portal path** → **field = value** → *why*, then a **✅ Check**. Screenshots of the 4.2 steps go to `04_02_distributed_data_replication/evidence/` (folder is created in step 7; create it earlier if you want to save screenshots sooner). Screenshots and output of the 4.3 steps (4b, 7b, 9b) go to `04_03_distributed_data_partitioning_and_sharding/evidence/`. Portal labels shift slightly between releases; if a label differs, pick the closest one and keep the **values**.

### 0. Before you start

1. **Tools**: run these in a terminal and check the output.
   ```bash
   az login                              # the account that owns the subscription
   az account show --query "{name:name, id:id, user:user.name}" -o table
   brew install sqlcmd                   # go-sqlcmd (Entra auth, no passwords)
   sqlcmd --version
   dotnet --version                      # needs the .NET 10 SDK
   ```
   *Why:* `az login` provides the token that `sqlcmd` (`ActiveDirectoryDefault`) and the DAL (`DefaultAzureCredential`) reuse.
   ✅ Check: `az account show` prints the subscription you intend to pay with (the lesson plan assumes "Visual Studio Professional Subscription"; if it is not the active one, run `az account set --subscription "<name>"` and re-check). `sqlcmd --version` prints a version; `dotnet --version` starts with `10.`.
2. **Choose `<suffix>`**: a short lowercase token, e.g. `oa42`. Keep it for the whole guide. *Why:* server names are global DNS names.
3. **Budget alert**: *Cost Management + Billing → Cost Management → Budgets → + Add* → scope = your subscription; name `lesson-4-2-budget`; amount = **20** USD (monthly); alert conditions = **50 %, 90 %, 100 %** of actual cost, recipient = your e-mail. *Why:* the stack bills ~$2.50/h even when idle, so $20 is reached in about 8 hours.
   ✅ Check: the budget appears in the *Budgets* list.
4. **Look up your Entra UPN** (needed for the Entra admin in step 2):
   ```bash
   az ad signed-in-user show --query userPrincipalName -o tsv
   ```
   ✅ Check: prints something like `first.last@yourtenant.onmicrosoft.com`.
5. **Define the shell variables** used later (re-define them in every new terminal; edit `SUFFIX`):
   ```bash
   export SUFFIX="oa42"
   export EUS_FQDN="sql-jobscheduler-${SUFFIX}-eus.database.windows.net"
   echo "$EUS_FQDN"
   ```
   ✅ Check: the host name prints with your suffix. The server does not exist yet; DNS resolves only after step 2.

### 1. Resource group

1. *Resource groups → + Create*.
2. **Subscription** = your subscription · **Resource group** = `rg-jobscheduler-repl-eus` · **Region** = `East US`. *Why:* one group means a single delete removes everything in step 10.
3. *Tags* tab: `project` = `job-scheduler`, `lesson` = `4.2-replication`. *Why:* you can find leftovers in Cost Management by tag.
4. *Review + create → Create*.

✅ Check: `az group exists -n rg-jobscheduler-repl-eus` prints `true`; the group shows both tags.

### 2. Logical server

1. *SQL servers → + Create* (the standalone path; the database wizard can create a server inline, which is also fine).
2. *Basics*: **Resource group** = `rg-jobscheduler-repl-eus` · **Server name** = `sql-jobscheduler-<suffix>-eus` · **Location** = `(US) East US`.
3. **Authentication method** = `Use Microsoft Entra-only authentication` → *Set admin* → select **yourself** (the UPN from step 0). *Why:* no SQL logins and no passwords anywhere.
4. *Networking* tab: **Connectivity method** = `Public endpoint` · **Allow Azure services and resources to access this server** = **No** · **Add current client IP address** = **Yes**. *Why:* only your machine needs access; the wizard names the rule `ClientIPAddress_…`, which is fine. Connection policy stays **Default**.
5. *Security* tab: **Minimum TLS version** = `1.2`.
6. *Tags* tab: `project=job-scheduler`, `lesson=4.2-replication`. *Review + create → Create*.

✅ Check: the server opens; *Settings → Microsoft Entra ID* shows you as admin with "Microsoft Entra authentication only" ticked; *Security → Networking* lists your IP.

### 3. `job-details`

1. Open the server → *Databases → + Create database* (or *SQL databases → + Create*).
2. *Basics*: **Resource group** = `rg-jobscheduler-repl-eus` · **Database name** = `job-details` · **Server** = `sql-jobscheduler-<suffix>-eus` · **Workload environment** = `Production` (the `Development` preset may hide Business Critical).
3. **Compute + storage → Configure database**: **Service tier** = `Business Critical (…)` · **Compute tier** = **Provisioned** (the only option for BC) · **Hardware** = `Standard-series (Gen5)` · **vCores** = `2` · **Read scale-out** = **Enabled** · *Apply*. *Why:* BC gives an in-region **readable secondary** for the 25:1 read load at no extra cost, and quorum commit (RPO 0). 2 vCores is the smallest BC size.
4. **Backup storage redundancy** = `Locally-redundant backup storage` · **Zone redundant** = **No**. *Why:* cheapest; the demo does not need zone redundancy (production would: 99.995%, no extra charge on BC).
5. *Additional settings*: **Use existing data** = `None`. *Tags*: `project=job-scheduler`, `lesson=4.2-replication`. *Review + create → Create*.
6. 📸 Screenshot: the *Compute + storage* blade of `job-details` showing Business Critical / Provisioned / 2 vCores / Read scale-out Enabled → `portal_job_details_compute.png`.

✅ Check: *job-details → Overview* shows Status `Online`, Pricing tier `Business Critical: Standard-series (Gen5), 2 vCores`. Read-only CLI check:
```bash
az sql db show -g rg-jobscheduler-repl-eus -s "sql-jobscheduler-${SUFFIX}-eus" -n job-details --query "{sku:currentServiceObjectiveName, readScale:readScale, zoneRedundant:zoneRedundant}" -o table
```
prints `BC_Gen5_2`, `Enabled`, `False`.

### 4. `job-orchestrator`

1. Same server (`sql-jobscheduler-<suffix>-eus`) → *+ Create database*.
2. *Basics*: **Database name** = `job-orchestrator` · **Workload environment** = `Development`.
3. **Compute + storage → Configure database**: **Service tier** = **Hyperscale** · **Compute tier** = **Serverless** · **Hardware** = `Standard-series (Gen5)` · **Max vCores** = `2` · **Min vCores** = `0.5` · **High-availability secondary replicas** = **1** · *Apply*. *Why:* the orchestrator's write-heavy, TB-scale history needs Hyperscale; one HA replica gives a failover target and a read scale-out (99.95%; production uses 2).
4. **Backup storage redundancy** = `Locally-redundant` · **Zone redundant** = **No**.
5. *Additional settings*: **Use existing data** = `None`. *Tags* as before. *Review + create → Create*.

✅ Check: *job-orchestrator → Compute + storage* shows Hyperscale, Serverless, max 2 / min 0.5, **High-availability secondary replicas = 1**.

### 4b. `job-orchestrator-shard-1`

Shard 1 of the orchestrator (buckets 32–63). Same settings as step 4, only the name and the tag differ.

1. Same server (`sql-jobscheduler-<suffix>-eus`) → *+ Create database*.
2. *Basics*: **Resource group** = `rg-jobscheduler-repl-eus` · **Database name** = `job-orchestrator-shard-1` · **Workload environment** = `Development`.
3. **Compute + storage → Configure database**: **Service tier** = **Hyperscale** · **Compute tier** = **Serverless** · **Hardware** = `Standard-series (Gen5)` · **Max vCores** = `2` · **Min vCores** = `0.5` · **High-availability secondary replicas** = **1** · *Apply*. *Why:* a second primary doubles the write path (separate log, separate compute, separate claim leader). The same size as shard 0 keeps the shards symmetric. The HA replica gives a failover target and serves `ReadOnly` and `Reporting` reads. There is no named replica here, to save cost.
4. **Backup storage redundancy** = `Locally-redundant` · **Zone redundant** = **No**.
5. *Additional settings*: **Use existing data** = `None`. *Tags*: `project=job-scheduler`, `lesson=4.3-sharding`. *Review + create → Create*.
6. 📸 Screenshot: the server's *Databases* list showing `job-orchestrator`, `job-orchestrator-reporting` and `job-orchestrator-shard-1` → `portal_shards.png` (save it to `04_03_distributed_data_partitioning_and_sharding/evidence/`).

✅ Check: *job-orchestrator-shard-1 → Compute + storage* shows Hyperscale, Serverless, max 2 / min 0.5, **High-availability secondary replicas = 1**. Read-only CLI check:
```bash
az sql db list -g rg-jobscheduler-repl-eus -s "sql-jobscheduler-${SUFFIX}-eus" --query "[].name" -o tsv
```
prints `job-details`, `job-orchestrator`, `job-orchestrator-reporting`, `job-orchestrator-shard-1` and `master`.

### 5. Named replica

1. *job-orchestrator → Data management → Replicas → + Create replica*.
2. **Replica type** = **Named replica** · **Server** = the **same** server · **Database name** = `job-orchestrator-reporting`.
3. **Compute + storage**: **Serverless**, Gen5, **Max vCores** = `2`, **Min vCores** = `0.5`, **High-availability secondary replicas** = `0`. *Why:* the named replica is an independent read-only database with its own compute, so reporting queries cannot slow the scheduler. It is **not** a failover target.
4. *Tags* as before. *Review + create → Create*. Wait for it to come online (a few minutes).
5. **Fallback** if serverless is not offered for named replicas: pick **Provisioned** Hyperscale, Gen5, **2 vCores**. Note the higher cost (billing at 2 vCores × $0.378/h ≈ $0.76/h instead of ≈ $0.19/h).
6. 📸 Screenshot (after the replica is online): the *Replicas* blade of `job-orchestrator` listing the HA replica and the named replica → `portal_job_orchestrator_replicas.png`.

✅ Check: the *Replicas* blade lists `job-orchestrator-reporting` as `Named replica`, status `Online`; the server's database list now shows it.

### 6. Apply the schema and seed

Run from `job-scheduler/` (the folder with `db/`). Re-run the step 0 variable block first if you opened a new terminal. Order matters: schema `001` before seed `002`; paths are quoted because the repo folder name contains `+`.

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"

# job-details (primary replica: default application intent is ReadWrite)
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details --authentication-method ActiveDirectoryDefault -b -i "db/job-details/001_schema.sql"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details --authentication-method ActiveDirectoryDefault -b -i "db/job-details/002_seed.sql"

# job-orchestrator, shard 0 (primary): same schema script, seed for buckets 0-31
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator --authentication-method ActiveDirectoryDefault -b -i "db/job-orchestrator/001_schema.sql"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator --authentication-method ActiveDirectoryDefault -b -v FirstBucket=0 LastBucket=31 -i "db/job-orchestrator/002_seed.sql"

# job-orchestrator-shard-1, shard 1 (primary): same schema script, seed for buckets 32-63
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -i "db/job-orchestrator/001_schema.sql"
sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -v FirstBucket=32 LastBucket=63 -i "db/job-orchestrator/002_seed.sql"
```

*Why:* `-b` aborts with a non-zero exit code on the first SQL error, `ActiveDirectoryDefault` reuses your `az login` token, and the seed is written only to the **primaries**: the replicas receive it by replication (writes on a replica fail with error 3906). The scripts are **idempotent** (`IF OBJECT_ID(...) IS NULL`, `IF NOT EXISTS ...` with fixed GUIDs), so a failed run can simply be repeated. Both shards run the **same two scripts**: `-v FirstBucket=… LastBucket=…` makes `002_seed.sql` insert only the jobs whose bucket falls in that shard's range. Without `-v` it fails on purpose (`'FirstBucket' scripting variable not defined`), so a shard can never be seeded with everything.

`001_schema.sql` also creates the daily partition functions and schemes and calls `dbo.usp_MaintainPartitions` once at the end. **If `job-orchestrator` still has the 4.2 schema and seed, run `001_schema.sql` on it again**: it converts the unpartitioned tables in place (drops `FK_JobRunOutbox_JobRun`, re-creates the keys on the partition schemes) without losing rows. Then run the new `002_seed.sql`; the 3 original jobs are kept and the 64 new ones are added.

✅ Check: each `002_seed.sql` ends by printing its row counts:

| Seed script | Expected output (`TableName`, `RowCount`) |
|---|---|
| `job-details/002_seed.sql` | `Job 3`, `JobSchedule 3`, `JobLaunchDetails 3`, `JobOutbox 3` |
| `job-orchestrator/002_seed.sql`, shard 0 (`-v FirstBucket=0 LastBucket=31`) | `JobScheduleSnapshot 35`, `JobRun 66`, `JobRunOutbox 34` |
| `job-orchestrator/002_seed.sql`, shard 1 (`-v FirstBucket=32 LastBucket=63`) | `JobScheduleSnapshot 32`, `JobRun 64`, `JobRunOutbox 32` |

Together the two shards hold 67 snapshots, 130 runs and 66 outbox rows (263 rows). If shard 0 shows other counts, see [troubleshooting](#11-troubleshooting).

### 7. Verify replication

Run **five commands**, one per target (see [§8 Topology and setup](../../../04_02_distributed_data_replication/03-home-task-solution.md#8-topology-and-setup)). Targets 2 and 4 use `-K ReadOnly` (`ApplicationIntent=ReadOnly`); the read-only probe (`verify-replica-is-readonly.sql`) runs only on targets 2, 4 and 5. Everything goes to **one evidence file**; each block has a `### <target>` header.

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"
mkdir -p "../04_02_distributed_data_replication/evidence"

{
  echo "### 1. job-details primary (eus server)"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details --authentication-method ActiveDirectoryDefault -b -i "db/verify-replication.sql"

  echo "### 2. job-details BC readable secondary (eus server, -K ReadOnly)"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details --authentication-method ActiveDirectoryDefault -K ReadOnly -b -i "db/verify-replication.sql"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details --authentication-method ActiveDirectoryDefault -K ReadOnly -i "db/verify-replica-is-readonly.sql"

  echo "### 3. job-orchestrator primary (eus server)"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator --authentication-method ActiveDirectoryDefault -b -i "db/verify-replication.sql"

  echo "### 4. job-orchestrator HA replica (eus server, -K ReadOnly)"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator --authentication-method ActiveDirectoryDefault -K ReadOnly -b -i "db/verify-replication.sql"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator --authentication-method ActiveDirectoryDefault -K ReadOnly -i "db/verify-replica-is-readonly.sql"

  echo "### 5. job-orchestrator-reporting named replica (eus server)"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-reporting --authentication-method ActiveDirectoryDefault -b -i "db/verify-replication.sql"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-reporting --authentication-method ActiveDirectoryDefault -i "db/verify-replica-is-readonly.sql"
} 2>&1 | tee "../04_02_distributed_data_replication/evidence/verify-replication-$(date -u +%Y%m%dT%H%M%SZ).txt"
```

*Why:* this is the proof that each role really lands on the intended physical copy. Targets 1 and 2 use the same server and database name; only the application intent differs, and `Updateability` shows which replica answered. The probe scripts have no `-b` on purpose: they catch error 3906 themselves and must not abort the evidence run.

**Portal Query editor** (second proof, and the screenshot): *server → job-orchestrator-reporting → Query editor (preview)* → sign in with **Microsoft Entra ID**, then run the first statement of `verify-replication.sql`:
```sql
SELECT DB_NAME() AS DatabaseName,
       CAST(DATABASEPROPERTYEX(DB_NAME(), 'Updateability') AS NVARCHAR(20)) AS Updateability,
       @@SERVERNAME AS ServerName, SYSUTCDATETIME() AS CheckedAtUtc;
```
If the Query editor says your IP is blocked, use *Allow IP …* at the top of the blade. **The Query editor cannot reach the BC readable secondary or the HA replica**: it has no application-intent option (on `job-details` it always shows the primary, `READ_WRITE`), which is why targets 2 and 4 are checked with `sqlcmd -K ReadOnly` only.
📸 Screenshot: the named-replica result → `portal_query_editor_named_replica.png`.

✅ Check — expected output per target:

| # | Target | `Updateability` | `ServerName` (`@@SERVERNAME`) | Row counts | Probe (`verify-replica-is-readonly.sql`) |
|---|---|---|---|---|---|
| 1 | job-details primary | `READ_WRITE` | `sql-jobscheduler-<suffix>-eus` | `Job 3`, `JobLaunchDetails 3`, `JobOutbox 3`, `JobSchedule 3` | not run |
| 2 | job-details BC readable secondary | `READ_ONLY` | the same eus server name (the secondary shares it) | same as target 1 (3 / 3 / 3 / 3) | error **3906** |
| 3 | job-orchestrator primary | `READ_WRITE` | `sql-jobscheduler-<suffix>-eus` | `JobRun 2`, `JobRunOutbox 2`, `JobScheduleSnapshot 3` | not run |
| 4 | job-orchestrator HA replica | `READ_ONLY` | the eus server name (the HA replica shares it) | same as target 3 | error **3906** |
| 5 | named replica `job-orchestrator-reporting` | `READ_ONLY` | the eus server name | same as target 3 | error **3906** |

Row counts on replicas converge asynchronously: if a count is short, wait a few seconds and re-run that block. The 3906 message reads "Failed to update database … because the database is read-only." If a probe prints `UNEXPECTED: write succeeded`, you hit a primary — check `-K ReadOnly`, and for `job-details` check that read scale-out is **Enabled** (step 3).

### 7b. Verify sharding and partitioning

Run `verify-sharding.sql` on **each shard primary** with that shard's bucket range, and once more on **shard 1 with `-K ReadOnly`** (its HA replica). Then call the maintenance procedure on both primaries. Everything goes to **one evidence file**, like step 7.

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"
mkdir -p "../04_03_distributed_data_partitioning_and_sharding/evidence"

{
  echo "### 1. shard 0: job-orchestrator primary (buckets 0-31)"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator --authentication-method ActiveDirectoryDefault -b -v FirstBucket=0 LastBucket=31 -i "db/verify-sharding.sql"

  echo "### 2. shard 1: job-orchestrator-shard-1 primary (buckets 32-63)"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -v FirstBucket=32 LastBucket=63 -i "db/verify-sharding.sql"

  echo "### 3. shard 1: HA replica (-K ReadOnly)"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -K ReadOnly -b -v FirstBucket=32 LastBucket=63 -i "db/verify-sharding.sql"

  echo "### 4. usp_MaintainPartitions on a fresh setup: shard 0, then shard 1 (expect no rows)"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator --authentication-method ActiveDirectoryDefault -b -Q "EXEC dbo.usp_MaintainPartitions;"
  sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-orchestrator-shard-1 --authentication-method ActiveDirectoryDefault -b -Q "EXEC dbo.usp_MaintainPartitions;"
} 2>&1 | tee "../04_03_distributed_data_partitioning_and_sharding/evidence/verify-sharding-$(date -u +%Y%m%dT%H%M%SZ).txt"
```

*Why:* this is the proof of both levels. The misplaced-rows count shows that **every row sits on the shard that owns its bucket**, and the partition distribution shows that **the rows of one table sit in different daily partitions**. The script only reads, so it is safe on a replica; target 3 also shows that shard 1's HA replica has the same data as its primary (`Updateability = READ_ONLY`). The maintenance call right after the seed has nothing to do, because every seed row is inside both windows.

**Portal Query editor** (second proof, and the screenshot): *server → job-orchestrator-shard-1 → Query editor (preview)* → sign in with **Microsoft Entra ID**, then run this partition distribution query. It is the verification script's section 4 without sqlcmd variables or `GO`, so the editor accepts it:
```sql
SELECT t.TableName, p.partition_number AS PartitionNumber,
       CAST(lo.value AS DATETIME2(3)) AS LowerBoundary, CAST(hi.value AS DATETIME2(3)) AS UpperBoundary, p.rows AS [Rows]
FROM (SELECT N'JobRun' AS TableName, N'pf_JobRun_Day' AS FunctionName, OBJECT_ID(N'dbo.JobRun') AS ObjectId
      UNION ALL SELECT N'JobRunOutbox', N'pf_JobRunOutbox_Day', OBJECT_ID(N'dbo.JobRunOutbox')) t
JOIN sys.partitions p ON p.object_id = t.ObjectId AND p.index_id = 1 AND p.rows > 0
JOIN sys.partition_functions f ON f.name = t.FunctionName
LEFT JOIN sys.partition_range_values lo ON lo.function_id = f.function_id AND lo.boundary_id = p.partition_number - 1
LEFT JOIN sys.partition_range_values hi ON hi.function_id = f.function_id AND hi.boundary_id = p.partition_number
ORDER BY t.TableName, p.partition_number;
```
The Query editor, like the one in step 7, has no application-intent option, so it always shows the primary.
📸 Screenshot: the result → `portal_query_editor_partitions.png` (save it to `04_03_distributed_data_partitioning_and_sharding/evidence/`).

✅ Check — expected output (D = the UTC day `001_schema.sql` first ran; if it ran on an earlier day, the partition numbers shift but the rows per day do not):

| Result set | Shard 0 (`job-orchestrator`) | Shard 1 (`job-orchestrator-shard-1`, primary and HA replica) |
|---|---|---|
| Identity | `Updateability = READ_WRITE`, buckets 0–31 | primary `READ_WRITE`, HA replica `READ_ONLY`, buckets 32–63 |
| Misplaced rows (`TotalRows` / `MisplacedRows`) | `JobScheduleSnapshot 35 / 0`, `JobRun 66 / 0`, `JobRunOutbox 34 / 0` | `32 / 0`, `64 / 0`, `32 / 0` |
| Snapshots per bucket | only buckets 0–31: one each, but 2 in buckets 1, 2, 3 (a new job plus an original job) | only buckets 32–63, one each |
| `JobRun` partitions with rows | 4: D−3 16, D−2 16, D−1 **18**, D 16 (partitions 89–92) | 4: 16 each (partitions 89–92) |
| `JobRunOutbox` partitions with rows | 2: D−1 **18**, D 16 (partitions 3–4) | 2: D−1 16, D 16 (partitions 3–4) |
| Totals | `JobRun` 66 in 4 partitions (99 in all, 98 boundaries); `JobRunOutbox` 34 in 2 (11 in all, 10 boundaries) | `JobRun` 64 in 4; `JobRunOutbox` 32 in 2 |
| Sanity check | `Match = 1` on every line, `PartitionCheck = OK` | the same |
| `usp_MaintainPartitions` | no rows | no rows |

The 2 extra rows on shard 0 are the original 4.2 runs and outbox rows, on D−1. A replica may lag the primary briefly: if the HA replica shows fewer rows, wait a few seconds and re-run block 3. If `usp_MaintainPartitions` returns `Split` or `Merge` rows, `001_schema.sql` ran on an earlier day and the window slid forward; that is correct, and a second call returns nothing.

### 8. Observe replication (learning)

1. **Replica set state**: on the `job-details` primary, list the BC replicas and their synchronization state.
   ```bash
   sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details --authentication-method ActiveDirectoryDefault -Q "SELECT replica_id, is_local, is_primary_replica, synchronization_state_desc, log_send_queue_size, redo_queue_size, secondary_lag_seconds FROM sys.dm_database_replica_states;"
   ```
   *Why:* this shows the replica set from the topology diagram: the primary plus secondaries in `SYNCHRONIZED` state (synchronous commit), with redo queue / lag of the asynchronous redo. If the DMV returns no rows or a permission error on your tier, skip this item and note it in the evidence.
2. **Eventual consistency by hand**: write through the primary, then immediately read with `-K ReadOnly`.
   ```bash
   cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"

   sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details --authentication-method ActiveDirectoryDefault -b -Q "INSERT INTO dbo.Job (Id, UserId, Name, Status, ConcurrencyMode) VALUES ('99999999-0000-0000-0000-000000000001', 'AAAAAAAA-0000-0000-0000-000000000001', N'replication-probe', N'Active', N'Singleton'); SELECT SYSUTCDATETIME() AS WrittenAtUtc;"

   sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details --authentication-method ActiveDirectoryDefault -K ReadOnly -b -Q "SELECT Id, Name, DATABASEPROPERTYEX(DB_NAME(), 'Updateability') AS Updateability, SYSUTCDATETIME() AS ReadAtUtc FROM dbo.Job WHERE Id = '99999999-0000-0000-0000-000000000001';"
   ```
   ✅ Check: the second command returns the row with `Updateability = READ_ONLY` (it came from the readable secondary). The gap is usually too short to see by hand (tens of milliseconds); the integration test in step 9 measures it. Clean up afterwards so later counts stay at 3:
   ```bash
   sqlcmd -S "tcp:$EUS_FQDN,1433" -d job-details --authentication-method ActiveDirectoryDefault -b -Q "DELETE FROM dbo.Job WHERE Id = '99999999-0000-0000-0000-000000000001';"
   ```
3. **Failover** is automatic in BC and Hyperscale; there is no Portal button for it on a single database, and a user-initiated failover (`az sql db failover`) is out of scope here (`az` is read-only). The doc explains what a failover means for the DAL (see [§6 Consequences and anomalies](../../../04_02_distributed_data_replication/03-home-task-solution.md#6-consequences-and-anomalies)).

### 9. Configure the DAL

Keys and connection strings follow [§9.2 Routing](../../../04_02_distributed_data_replication/03-home-task-solution.md#92-routing) (no `Authentication=` keyword: the DAL adds the Entra token itself). Run from `job-scheduler/` with `SUFFIX` defined (step 0):

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"

dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobDetails:ConnectionString" "Server=tcp:sql-jobscheduler-${SUFFIX}-eus.database.windows.net,1433;Database=job-details;Encrypt=True;TrustServerCertificate=False;Connect Timeout=30;"
dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestratorShards:0:ConnectionString" "Server=tcp:sql-jobscheduler-${SUFFIX}-eus.database.windows.net,1433;Database=job-orchestrator;Encrypt=True;TrustServerCertificate=False;Connect Timeout=30;"
dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestratorShards:0:ReportingDatabase" "job-orchestrator-reporting"
dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestratorShards:0:FirstBucket" "0"
dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestratorShards:0:LastBucket" "31"
dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestratorShards:0:ShardId" "0"
dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestratorShards:1:ConnectionString" "Server=tcp:sql-jobscheduler-${SUFFIX}-eus.database.windows.net,1433;Database=job-orchestrator-shard-1;Encrypt=True;TrustServerCertificate=False;Connect Timeout=30;"
dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestratorShards:1:FirstBucket" "32"
dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestratorShards:1:LastBucket" "63"
dotnet user-secrets set --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestratorShards:1:ShardId" "1"
```

Shard 1 has no `ReportingDatabase`, so its `Reporting` reads fall back to the HA replica. The shard map must cover every bucket 0–63 exactly once, with unique `ShardId`s and a `ConnectionString` on every shard; the DAL rejects a map that breaks these rules.

**Remove the old orchestrator keys.** Setting both styles is a configuration error (`InvalidOperationException` that names both keys):

```bash
dotnet user-secrets remove --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestrator:ConnectionString"
dotnet user-secrets remove --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobOrchestrator:ReportingDatabase"
```

Equivalent environment variables (the same keys; use these **or** user-secrets, e.g. in a CI shell; unset any old `JobSchedulerDal__JobOrchestrator__*` variables):

```bash
export JobSchedulerDal__JobDetails__ConnectionString="Server=tcp:sql-jobscheduler-${SUFFIX}-eus.database.windows.net,1433;Database=job-details;Encrypt=True;TrustServerCertificate=False;Connect Timeout=30;"
export JobSchedulerDal__JobOrchestratorShards__0__ShardId="0"
export JobSchedulerDal__JobOrchestratorShards__0__ConnectionString="Server=tcp:sql-jobscheduler-${SUFFIX}-eus.database.windows.net,1433;Database=job-orchestrator;Encrypt=True;TrustServerCertificate=False;Connect Timeout=30;"
export JobSchedulerDal__JobOrchestratorShards__0__ReportingDatabase="job-orchestrator-reporting"
export JobSchedulerDal__JobOrchestratorShards__0__FirstBucket="0"
export JobSchedulerDal__JobOrchestratorShards__0__LastBucket="31"
export JobSchedulerDal__JobOrchestratorShards__1__ShardId="1"
export JobSchedulerDal__JobOrchestratorShards__1__ConnectionString="Server=tcp:sql-jobscheduler-${SUFFIX}-eus.database.windows.net,1433;Database=job-orchestrator-shard-1;Encrypt=True;TrustServerCertificate=False;Connect Timeout=30;"
export JobSchedulerDal__JobOrchestratorShards__1__FirstBucket="32"
export JobSchedulerDal__JobOrchestratorShards__1__LastBucket="63"
```

**Legacy fallback:** with `JobOrchestratorShards` empty and `JobSchedulerDal:JobOrchestrator:ConnectionString` set, the DAL treats it as one shard (id 0, buckets 0–63), so a single-database dev setup keeps working. The sharding integration tests skip in that mode.

If you configured an earlier version of this guide, remove the old key: `dotnet user-secrets remove --project tests/JobScheduler.Dal.IntegrationTests "JobSchedulerDal:JobDetails:ReadOnlyConnectionString"` (it is ignored anyway).

Then run the whole suite:

```bash
dotnet test
```

*Why:* the integration tests read exactly these keys and **skip** (not fail) when a primary connection string is empty, so an unset or mistyped key shows up as skipped tests. The `ShardingTests` and `PartitioningTests` skip unless both shards are configured.

✅ Check: `dotnet test` finishes with unit **and** integration tests passed and none skipped. If the integration tests are still skipped, a key is missing: list them with `dotnet user-secrets list --project tests/JobScheduler.Dal.IntegrationTests`.

### 9b. Capture the DAL debug log

The DAL logs, at Debug level, the shard and partition of every orchestrator operation (`{Operation} jobId=… bucket=… shard=… partition=… role=…`) and the shard of every opened connection. The sharding tests write these logs to the test output. Run only them, with detailed output, and keep it:

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"

dotnet test -- --filter-class "JobScheduler.Dal.IntegrationTests.ShardingTests" --output Detailed 2>&1 | tee "../04_03_distributed_data_partitioning_and_sharding/evidence/dal-shard-routing-log.txt"
```

*Why:* this is the DAL half of the proof. The verification script showed where the data **is**; the log shows that the DAL **sent** each operation to that shard and partition.

✅ Check: the file contains `bucket=… shard=0` lines for jobs whose id ends in `00`–`1F`, `shard=1` lines for ids ending in `20`–`3F`, and a `partition=JobRun@yyyy-MM-dd` or `partition=JobRunOutbox@yyyy-MM-dd` value (the UTC day of the run) on run operations; snapshot operations show `partition=none`. Connection lines read `Opened JobOrchestrator/shard-1 connection: requested=… effective=… intent=… target=…`. The test summary shows no failures.

### 10. Teardown

1. *Resource groups → `rg-jobscheduler-repl-eus` → Delete resource group* → type `rg-jobscheduler-repl-eus` → *Delete*. *Why:* one delete removes the server, all databases (including `job-orchestrator-shard-1` and its HA replica) and the named replica, and stops the ~$2.50/h meter.
2. If the delete is **blocked** (e.g. the named replica is still being created): wait until it is online, delete *job-orchestrator-reporting* first, then retry the resource-group delete.
3. Verify:
   ```bash
   az group exists -n rg-jobscheduler-repl-eus
   ```
   ✅ Check: prints `false`. **Also open *Cost Management → Cost analysis* the next day** (filter by tags `lesson=4.2-replication` and `lesson=4.3-sharding`) and confirm the daily cost dropped to ~$0.

Collect all screenshots and the verify output **before** deleting — the evidence folders are the only thing that survives.

### 11. Troubleshooting

| Symptom | Fix |
|---|---|
| `Client with IP address '…' is not allowed to access the server` (your IP changed) | Update the firewall rule: *server → Security → Networking → + Add your client IPv4 address*. |
| `Login failed for user '<token-identified principal>'` | Entra admin propagation takes about **1 minute**; wait and retry. Check that `az login` used the right tenant (`az account show`) and that you are the admin of **that** server. |
| `sqlcmd` rejects `ActiveDirectoryDefault` | Use `--authentication-method ActiveDirectoryAzCli` in every command instead (it uses your `az login` token directly). |
| Business Critical is not offered in the tier list | Set **Workload environment** = `Production` in step 3; if East US has no BC capacity/quota for your subscription, pick another US region for the **whole** stack (server and all databases). |
| Target 2 shows `READ_WRITE` with `-K ReadOnly` | Read scale-out is disabled: *job-details → Compute + storage → Read scale-out = Enabled → Apply*. |
| Named replica: serverless not offered | See [step 5](#5-named-replica): use provisioned Hyperscale Gen5, 2 vCores. |
| `dotnet test` integration tests are skipped | A `JobSchedulerDal` key is missing — see step 9. `ShardingTests` / `PartitioningTests` skip unless **both** shards are configured. |
| `verify-sharding.sql` reports **misplaced rows > 0** | The seed ran with the wrong `-v` range (e.g. shard 1 seeded with `FirstBucket=0 LastBucket=31`). Delete the rows whose bucket is outside the shard's range (`JobRunOutbox`, then `JobRun`, then `JobScheduleSnapshot`), then re-run `002_seed.sql` with the correct `-v` and re-run step 7b. |
| `002_seed.sql` fails with `'FirstBucket' scripting variable not defined` | `-v FirstBucket=… LastBucket=…` is missing. It is required on purpose; add it (see step 6). Error 50000 means the range is invalid (first > last, or a value outside 0–63). |
| `usp_MaintainPartitions` returns `SkippedPending` | A `JobRunOutbox` partition that is due for truncation still has rows with `ProcessedAt IS NULL`. The guard keeps them and reports the partition on every call. Let the run outbox relay deliver them (or, for demo data only, set `ProcessedAt`), then call the procedure again. |
| `usp_MaintainPartitions` fails on a split or a merge | The partition involved is not empty. The procedure only splits the empty top partition and merges partitions it has just truncated, so rows dated after D+7 (top partition) or a table that still holds rows below the window point to data that does not belong there. Check `SELECT partition_number, rows FROM sys.partitions WHERE object_id = OBJECT_ID('dbo.JobRun') AND index_id = 1 AND rows > 0;`, find the stray rows and remove them, then call the procedure again. |
| DAL throws `InvalidOperationException` naming both `JobOrchestrator` and `JobOrchestratorShards` | Old and new orchestrator keys are both set. Remove the old `JobSchedulerDal:JobOrchestrator:*` user secrets and environment variables (step 9). |
| Tests fail with 40613 / 40197 | Transient (a replica reconfiguration or automatic failover); wait ~30 s and re-run. |
