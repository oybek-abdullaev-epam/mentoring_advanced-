# Demo runbook: UC 1.1 and UC 2.1 on Container Apps (task step 4)

This is the runbook for **step 4 of the task**: show that the batch and stream processing of the [design](03-home-task-solution.md) works end to end for both use cases, including the failure paths. You run it by hand against the deployment built with the [Container Apps guide](../job-scheduler/infra/azure-container-apps/README.md). Every scenario says what to type, what to watch, which log lines and states to expect, and which evidence file to save. Behaviour, names and log ids follow the [spec](implementation/spec.md) and the code as built.

| Use case | Processing model | What the demo shows |
|---|---|---|
| **UC 1.1** Create a job | Real-time, event-driven: HTTP → transactional outbox → `JobCreated` on `job-events` → snapshot consumer | S1 |
| **UC 2.1** Execute a job at its time | Hybrid: a time-triggered micro-batch (claim timer, 60 s look-ahead) selects the work; a per-run message stream (`ExecuteJob` → Runner → `RunStarted`/`RunCompleted`) executes and reports it | S2 (happy path), S3 (HTTP failure), S4 (lock, `LockFailed`, time-out), S5 (Orchestrator down) |

Time needed: S1–S3 ≈ 20 min, S4 ≈ 15 min, S5 ≈ 10 min. The Container Apps stack bills ≈ $0.07–0.30/h on top of the SQL stack (guide, *Reference 5*); do the demo in one session and tear down afterwards.

> **Prerequisites.** Steps 1–11 of the Container Apps guide are done: all three apps are *Running*, the Runner has 1 replica, `GET https://<job-manager-fqdn>/openapi/v1.json` returns 200, your IP is on both IP allow-lists, and you have *Azure Service Bus Data Owner* (guide step 5) for Service Bus Explorer. You need `curl` and `jq` (`brew install jq`).

Contents: [Setup](#1-setup) · [S1](#s1-uc-11--create-a-job-event-driven) · [S2](#s2-uc-21--the-first-run-look-ahead-claim-and-scheduled-delivery) · [S3](#s3-uc-21--failure-path-http-503) · [S4](#s4-uc-21--singleton-lock-lockfailed-and-time-out) · [S5](#s5-optional-the-orchestrator-is-down-at-run-time) · [Clean-up](#3-clean-up-of-demo-jobs) · [Evidence](#4-evidence-checklist) · [Mapping](#5-mapping-to-the-task) · [Troubleshooting](#6-troubleshooting)

---

## 1. Setup

### 1.1 Shell variables

Run in one terminal and keep it open (re-define the variables in a new terminal). Take the two host names from the Portal: *Container App → Overview → Application Url*.

```bash
export JM="https://<ca-job-manager fqdn>"          # no trailing slash
export JO="https://<ca-job-orchestrator fqdn>"
export USER_ID="11111111-1111-1111-1111-111111111111"
export EV="/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/06_application_scaling/evidence"
mkdir -p "$EV"

# A UTC time N minutes ahead with the seconds set to :00. Minute alignment makes every claim and run instant predictable.
# macOS (BSD date); on Linux use: date -u -d "+$1 min" +%Y-%m-%dT%H:%M:00Z
at_plus() { date -u -v+"$1"M +%Y-%m-%dT%H:%M:00Z; }

export NOW_PLUS_3M="$(at_plus 3)"; echo "$NOW_PLUS_3M"
```

✅ Check: `echo "$NOW_PLUS_3M"` prints an instant 2–3 minutes ahead, ending in `:00Z`. **`NOW_PLUS_3M` goes stale as time passes**: recompute it right before each job you create.

Two more helpers, used by every scenario:

```bash
# Create a job. Usage: create_job <file with the JSON body> <evidence file>. Prints and saves the status and body, sets $JOB_ID.
# (Do not pipe the call into tee: a pipe would run it in a subshell and $JOB_ID would be lost.)
create_job() {
  local resp code body
  resp=$(curl -sS -w $'\n%{http_code}' -X POST "$JM/api/jobs" -H "X-User-Id: $USER_ID" -H "Content-Type: application/json" -d @"$1")
  code=${resp##*$'\n'}; body=${resp%$'\n'*}
  { echo "HTTP $code"; echo "$body" | jq .; } | tee "$2"
  JOB_ID=$(echo "$body" | jq -r .id); export JOB_ID
}

# The run history of a job, newest first (reporting replica: it may lag the primary by a few seconds).
runs() {
  curl -sS "$JO/api/jobs/$1/runs?take=${2:-10}" |
    jq '[.[] | {runId: .id, scheduledFor, status, startedAt, finishedAt, errorSummary, seq: .serviceBusSequenceNumber}]'
}
```

> Run and snapshot times come back **without the trailing `Z`** (they are read from `DATETIME2` columns), but they are UTC. `GET /api/runs/{runId}` insists on `…Z`, so add it yourself (S2).

### 1.2 Where to look

| What | How |
|---|---|
| **Log stream** (live console of one app) | Portal → the Container App → *Monitoring → Log stream* → **Console**. Keep three browser tabs open: `ca-job-manager`, `ca-job-orchestrator`, `ca-runner`. Lines look like `10:02:55.123 info: JobScheduler…ClaimLoop[4201] …`: the number in brackets is the EventId. |
| **Log Analytics** (history, search, CSV export) | Portal → `log-jobscheduler-eus` → *Logs*. Lines reach it **2–5 minutes late**, so use the Log stream while a scenario runs and Log Analytics afterwards. *Export → CSV* saves a result. |
| **Service Bus Explorer** (peek messages, counts, DLQ) | Portal → namespace → the queue or subscription → *Service Bus Explorer*. Switch between **Active/Scheduled** and **Dead-letter**. The *Overview* of the queue shows the counts (Active, Scheduled, Dead-letter). Needs *Data Owner* or *Data Receiver*. |

Log levels: the apps run with `Development`, so the Debug lines 4001 and 4004 are on. Without it only Information and above show.

### 1.3 The reusable KQL query

```kusto
let ids = dynamic(["<jobId or runId>"]);          // one or more ids, or a log id such as "[4201]"
ContainerAppConsoleLogs_CL
| where TimeGenerated > ago(1h)
| where ContainerAppName_s in ("ca-job-manager", "ca-job-orchestrator", "ca-runner")
| where Log_s has_any (ids)
| project TimeGenerated, App = ContainerAppName_s, Log_s
| order by TimeGenerated asc
```

For one run, replace the list with `["<jobId>", "<runId>"]` to see the whole story across the three apps. Every message log line carries the `MessageId`, the subject and the job id; run lines also carry the run id. The `MessageId` is the outbox id for `JobCreated`, the `runId` for `ExecuteJob`, and `{runId}:started` / `{runId}:completed` / `{runId}:failed` for the others.

### 1.4 Which shard owns a job (needed for clean-up and SQL checks)

A job's bucket is the last byte of its id, `% 64`; shard 0 owns buckets 0–31 and shard 1 owns 32–63.

```bash
shard_of() { echo $(( (16#${1: -2} % 64) < 32 ? 0 : 1 )); }
shard_of "$JOB_ID"        # after a job exists; prints 0 or 1
curl -sS "$JO/api/shards" | jq .
```

---

## S1. UC 1.1 — create a job (event-driven)

**Proves:** a job created through the HTTP API reaches the Orchestrator as an event, with no direct call and no polling of Job Manager: *HTTP request → `Job` + `JobOutbox` row in one transaction → job outbox relay → topic `job-events` → snapshot consumer → `JobScheduleSnapshot`*.

A **Concurrent**, recurring job, every minute, calling `https://httpbin.org/status/200`, starting in about 3 minutes:

```bash
export NOW_PLUS_3M="$(at_plus 3)"; echo "start at $NOW_PLUS_3M"

cat > /tmp/s1-job.json <<EOF
{
  "name": "demo-s1-concurrent-every-minute",
  "description": "S1 and S2: UC 1.1 and the first runs",
  "concurrencyMode": "Concurrent",
  "schedule": { "scheduleType": "Recurring", "startAt": "$NOW_PLUS_3M", "repeatStepSize": 1, "repeatStepUnit": "Minute" },
  "launchDetails": { "endpoint": "https://httpbin.org/status/200", "httpMethod": "GET" }
}
EOF

create_job /tmp/s1-job.json "$EV/s1-create-job.txt"
export S1_JOB="$JOB_ID"; export S1_START="$NOW_PLUS_3M"
```

Then, a few seconds later, read the snapshot the Orchestrator built from the event (Job Manager is not involved in this call):

```bash
curl -sS "$JO/api/snapshots/$S1_JOB" | jq '{jobId, status, version, concurrencyMode, scheduleType, nextRunAt, currentRunId, lockedUntil}' | tee "$EV/s1-snapshot.json"
```

**Watch** (the Log stream of `ca-job-manager`, then `ca-job-orchestrator`), within about 1–3 seconds of the `201`:

| Where | Log | Expect |
|---|---|---|
| Request | HTTP | `201 Created`, a body with `id` (= `$S1_JOB`), `status: Active`, `version: 1` |
| `ca-job-manager` | 4001 (Debug) | `Published job-events JobCreated id=<outboxId> job=<jobId>` |
| `ca-job-manager` | **4101** | `Relayed job outbox sent=1 failed=0` (logged only when the batch is not empty) |
| `ca-job-orchestrator` | 4004 (Debug) | `Received job-events JobCreated id=<outboxId> delivery=1` |
| `ca-job-orchestrator` | **4005** | `Settled job-events JobCreated id=<outboxId> disposition=Complete reason=…` |
| Snapshot | HTTP | `status: Active`, `version: 1`, **`nextRunAt` = `$S1_START`** (without the `Z`), `currentRunId: null` |

The `id` in 4001, 4004 and 4005 is the same outbox id: that is the `MessageId` the broker uses for duplicate detection (a relay retry within 10 minutes would be dropped). The snapshot appears within ≈ 1–2 s; a `404` for a few seconds means the event is still on its way, so repeat the call.

📸 Evidence:
- `s1-create-job.txt` and `s1-snapshot.json` (written by the commands above).
- `portal_s1_log_stream.png`: the two Log stream tabs side by side showing 4101 and 4005.
- `portal_s1_job_events_counts.png`: *job-events → `orchestrator` subscription → Overview*: Active = 0, Dead-letter = 0 (the event was consumed and completed).
- `kql-s1-job-created.csv`: the KQL of 1.3 with `ids = ["<S1_JOB>"]`, exported.

---

## S2. UC 2.1 — the first run: look-ahead claim and scheduled delivery

**Proves:** the **time trigger** (claim timer, every 5 s, 60 s look-ahead) selects the run *before* its time; the run outbox relay **schedules** the `ExecuteJob` message on the broker for the exact time; the Runner executes it on time and reports back through `job-status`.

Do this scenario with the job of S1. Let `T` = `$S1_START`, the first scheduled time. Open the Log stream of `ca-job-orchestrator` **about 70 seconds before `T`** and follow the timeline. (Times are UTC; `date -u` shows the clock.)

| When | Where | Log / state | Expect |
|---|---|---|---|
| `T − 60 s … T − 55 s` | `ca-job-orchestrator` | **4201** | `Claimed shard=<n> pending=1 lockFailed=0 lookAhead=00:01:00`, where `<n>` = `shard_of "$S1_JOB"`. The claim timer ticks every 5 s, so it fires up to 5 s after the horizon reaches `T`. |
| ≤ 1 s later | `ca-job-orchestrator` | **4202** | `Relayed run outbox shard=<n> execute=1 failed=0` |
| same moment | `ca-job-orchestrator` | **4002** | `Scheduled job-execution ExecuteJob id=<runId> job=<S1_JOB> at=<T>… seq=<n>`. **`id` is the `runId`**; `at` is `T`; `seq` is the sequence number kept for a later cancel. |
| `T − 55 s … T` | Service Bus Explorer, `job-execution` | **one Scheduled message** | state *Scheduled*, `ScheduledEnqueueTimeUtc = T`, `MessageId = <runId>`, Subject `ExecuteJob`, `CorrelationId = <runId>`; *Overview*: Scheduled = 1, Active = 0 |
| `T − 55 s … T` | history call | run `Pending` | `status: Pending`, `seq` set, `startedAt: null` |
| **`T`** | `ca-runner` | **5001** | `Run started run=<runId> job=<S1_JOB> scheduledFor=<T>… delay=<0–2000>ms`. `delay` is the start delay: broker delivery plus Runner startup. |
| `T + ≈ 0.5 s` | `ca-runner` | **5003** | `Run completed run=<runId> status=Succeeded http=200 duration=<ms>ms` |
| right after | `ca-job-orchestrator` | **4204** ×2 | `Status event run=<runId> status=Running outcome=Applied`, then `status=Succeeded outcome=Applied` |
| last | `ca-runner` | 4005 | `Settled job-execution ExecuteJob id=<runId> disposition=AlreadySettled …`: the Runner settles the message itself, **before** the HTTP call, so the framework has nothing left to do. It is logged when the handler returns, i.e. after 5003. |
| after `T` | history call | run `Succeeded` | `startedAt ≈ scheduledFor` (within ≈ 2 s), `finishedAt` a moment later |

Commands for the checks:

```bash
# Poll the history until the run shows up, then until it is Succeeded
runs "$S1_JOB" 5 | tee "$EV/s2-history-after-claim.json"      # R1 Pending, with a sequence number
# … after T:
runs "$S1_JOB" 5 | tee "$EV/s2-history-after-run.json"        # R1 Succeeded, R2 (T + 1 min) Pending

# The first run (the one scheduled for T), with its exact key. scheduledFor must be UTC with a 'Z'.
RUN=$(runs "$S1_JOB" 5 | jq -c --arg t "${S1_START%Z}" '[.[] | select(.scheduledFor | startswith($t))][0]')
RUN_ID=$(echo "$RUN" | jq -r .runId); SCHED=$(echo "$RUN" | jq -r .scheduledFor); case "$SCHED" in *Z) ;; *) SCHED="${SCHED}Z";; esac
curl -sS "$JO/api/runs/$RUN_ID?jobId=$S1_JOB&scheduledFor=$SCHED" | jq . | tee "$EV/s2-run.json"
```

✅ Check: the run is `Succeeded`; the snapshot (`curl -sS "$JO/api/snapshots/$S1_JOB" | jq .`) shows `currentRunId: null` (a Concurrent job takes no lock). **At the same moment the run executes, the claim timer claims the next occurrence** (`T + 1 min` is inside the 60 s horizon at `T`): you see 4201 → 4202 → 4002 again every minute, one run per minute, each `Succeeded` with a small `delay`. Let it produce **three occurrences**, then stop the job (see [Clean-up](#3-clean-up-of-demo-jobs)).

*Why it works:* the claim happens ≈ 60 s early, so the broker holds the message and releases it **at the second**; nothing polls at `:00`. `Deadline` is `ScheduledFor + 5 min`, not claim time + 5 min, so the early claim costs the run no lease.

📸 Evidence:
- `portal_s2_scheduled_message.png`: Service Bus Explorer on `job-execution` showing the **Scheduled** message (and the queue *Overview* with Scheduled = 1), taken between `T − 55 s` and `T`.
- `portal_s2_log_stream_runner.png` and `portal_s2_log_stream_orchestrator.png`: 5001/5003 and 4201/4202/4002/4204.
- `s2-history-after-claim.json`, `s2-history-after-run.json`, `s2-run.json`.
- `kql-s2-first-run.csv`: the KQL with `ids = ["<runId>", "<S1_JOB>"]`, exported once Log Analytics has the lines (2–5 min).

---

## S3. UC 2.1 — failure path (HTTP 503)

**Proves:** a failed external call is a *result*, not an error: the Runner reports `Failed`, the Orchestrator records it and emits a `JobRunFailed` event for the (future) Notification Manager.

A one-time job to `https://httpbin.org/status/503`, due in about 2 minutes:

```bash
export S3_START="$(at_plus 2)"; echo "start at $S3_START"

cat > /tmp/s3-job.json <<EOF
{
  "name": "demo-s3-one-time-503",
  "description": "S3: failure path",
  "concurrencyMode": "Singleton",
  "schedule": { "scheduleType": "OneTime", "startAt": "$S3_START" },
  "launchDetails": { "endpoint": "https://httpbin.org/status/503", "httpMethod": "GET" }
}
EOF

create_job /tmp/s3-job.json "$EV/s3-create-job.txt"; export S3_JOB="$JOB_ID"
```

**Watch:** at `S3_START − 60 s` 4201, 4202 and 4002 as in S2. At `S3_START`:

| Where | Log / state | Expect |
|---|---|---|
| `ca-runner` | 5001 | `Run started run=<runId> …` |
| `ca-runner` | **5003** | `Run completed run=<runId> status=Failed http=503 duration=<ms>ms` |
| `ca-job-orchestrator` | **4204** ×2 | `status=Running outcome=Applied`, then `status=Failed outcome=Applied` |
| `ca-job-orchestrator` | **4202** | `Relayed run outbox shard=<n> execute=0 failed=1`. Here `failed` is the count of **`JobRunFailed` notifications relayed**, not errors. |
| `ca-job-orchestrator` | 4001 (Debug) | `Published job-run-events JobRunFailed id=<runId>:failed job=<S3_JOB>` |
| history call | `Failed` | `errorSummary: "503 Service Unavailable"`, `startedAt`, `finishedAt` set |
| Service Bus Explorer, `job-run-events` → `notification-manager` | **one message** | Subject `JobRunFailed`, `MessageId = <runId>:failed`, `CorrelationId = <runId>`, body with `status: Failed`, `errorSummary`, `userId` |

The `Failed` run and its outbox row are written in **one transaction**, so there is never a failed run without a notification and never one without a failed run. The `job-run-events` topic delivers it to the `notification-manager` subscription, where nobody consumes it in this round: it waits there (TTL 7 days) and you only **peek** it.

```bash
runs "$S3_JOB" 3 | tee "$EV/s3-history.json"
curl -sS "$JO/api/snapshots/$S3_JOB" | jq '{status, nextRunAt, currentRunId, lockedUntil}' | tee "$EV/s3-snapshot.json"
```

✅ Check: the run is `Failed`; the snapshot of this OneTime job is `Inactive` (it fired once and will never fire again), `currentRunId: null` (the lock was released when the run ended).

📸 Evidence: `s3-history.json`, `s3-snapshot.json`, `portal_s3_job_run_events_peek.png` (the peeked `JobRunFailed` message with its properties), `portal_s3_log_stream_runner.png` (5003 `Failed http=503`), `kql-s3-failure.csv` (ids `["<runId>"]`).

---

## S4. UC 2.1 — Singleton lock, `LockFailed` and time-out

**Proves:** *(a)* a **Singleton** job never has two live runs; *(b)* a due run that finds the lock held is recorded as `LockFailed` (with a notification), not executed; *(c)* a run whose message nobody picked up is `TimedOut` by the stuck-run timer after its deadline; *(d)* a late message is **not executed** after its deadline; and *(e)* no run ever executes twice.

The trick is to stop the Runner so that the first run keeps the lock and cannot finish, and then let the clock run.

### S4.1 The numbers

| Setting | Value | Where it comes from |
|---|---|---|
| Schedule | every **1 min** | the job you create |
| `RunLease` | **5 min** | `JobOrchestrator:Scheduler:RunLease`; `Deadline = max(ScheduledFor, now) + RunLease`; the Singleton lock `LockedUntil = Deadline` |
| `LookAhead` | **60 s** | `JobOrchestrator:Scheduler:LookAhead` |
| `ClaimInterval` | **5 s** | `JobOrchestrator:Scheduler:ClaimInterval` (a claim is up to 5 s late) |
| Stuck-run interval | **10 s** | `JobOrchestrator:StuckRuns:Interval` (a time-out is up to 10 s late) |
| `job-execution` message TTL | **6 min** | entity setting (spec §4); dead-letters on expiry |

Let **`T0`** be the scheduled time of the first run (`R1`) of a Singleton job that fires every minute, with the Runner off. The runs are `R1` at `T0`, `R2` at `T0 + 1 min`, `R3` at `T0 + 2 min`, and so on.

| Time | What the system does, and why |
|---|---|
| `T0 − 60 s … −55 s` | **`R1` is claimed.** The lock is free, so `R1` takes it: `LockedUntil = Deadline = T0 + 5:00`. Its `ExecuteJob` message is **scheduled** for `T0`. |
| `T0` | The message becomes **Active** in `job-execution`. **The Runner is off**, so nobody takes it. `R1` stays `Pending`. |
| `T0 + 1 … + 4` | `R2 … R5` come due. The lock is held (`LockedUntil = T0 + 5:00` is in the future), so they are **not** claimed early (an early claim could fail for nothing) and they are claimed **when due** (≤ 5 s late): `TakeLock` fails → each is born **`LockFailed`**, with a `JobRunFailed` notification each. **4 × `LockFailed`.** |
| `T0 + 5:00` | `R1` passes its deadline. Two things happen within seconds: *(i)* the stuck-run timer (≤ 10 s) finds `R1` overdue (`Pending`, `Deadline < now`) and times it out: **3002 `TimeOut run=R1 result=TimedOut`** plus a `JobRunFailed(TimedOut)`; *(ii)* `R6` comes due and the claim timer (≤ 5 s) claims it. The old lock has expired (`LockedUntil < now`), so **`R6` takes the lock over** (`Deadline = T0 + 10:00`, `Pending`). The release that follows `R1`'s time-out is **owner-checked** (`CurrentRunId = R1`) and leaves `R6`'s lock alone, in either order. `R6`'s message is scheduled for a time in the past, so it is **immediate**. |
| `T0 + 6:00` | `R1`'s message reaches its TTL (6 min after it became active at `T0`) and is **dead-lettered**. `R7` comes due while `R6` holds the lock: **`LockFailed`**. |
| `T0 + 7:00` | `R8` comes due: `LockFailed` if `R6` is still holding the lock. |

The 6-minute TTL is one minute longer than the 5-minute lease. That gives **two different outcomes** for a late message, depending on when the Runner comes back:

| The Runner is back at | `R1`'s message | `R6`'s message |
|---|---|---|
| **`T0 + 5:00 … + 6:00` (S4b)** | still alive, but `now ≥ Deadline`: the Runner **skips it**, logs **5002**, and completes it. No HTTP call. | alive, before its deadline → **executed** |
| **after `T0 + 6:00`, e.g. `T0 + 7:00` (S4a)** | expired → **dead-letter queue** (nobody reads it) | alive (it expires at `T0 + 11:00`, deadline `T0 + 10:00`) → **executed late** |

So the TTL is housekeeping; the **Runner's deadline check is the authority** (and the DLQ count is the visible signal of a Runner backlog).

### S4.2 Run it

1. Create the job. Use a time that gives you time to stop the Runner (about 4–5 minutes ahead):

   ```bash
   export S4_START="$(at_plus 4)"; echo "T0 = $S4_START"

   cat > /tmp/s4-job.json <<EOF
   {
     "name": "demo-s4-singleton-every-minute",
     "description": "S4: Singleton lock, LockFailed, time-out",
     "concurrencyMode": "Singleton",
     "schedule": { "scheduleType": "Recurring", "startAt": "$S4_START", "repeatStepSize": 1, "repeatStepUnit": "Minute" },
     "launchDetails": { "endpoint": "https://httpbin.org/status/200", "httpMethod": "GET" }
   }
   EOF

   create_job /tmp/s4-job.json "$EV/s4-create-job.txt"; export S4_JOB="$JOB_ID"; export T0="$S4_START"
   ```

2. **Stop the Runner** before `T0 − 60 s`: *Portal → `ca-runner` → Application → Revisions and replicas →* select the active revision → **Deactivate**. Replicas drop to 0. (Do not use "min = max = 0": the Portal does not accept a max of 0, and with min 0 the KEDA rule would start a replica as soon as a message is waiting.) 📸 `portal_s4_runner_deactivated.png`.

3. **Watch `R1`** at `T0 − 60 s` (4201 `pending=1`, 4202, 4002), then at `T0`. Open Service Bus Explorer on `job-execution` and peek the message: **Active** (not Scheduled any more), with **`ExpiresAtUtc`**. 📸 `portal_s4_message_expiry.png`. **Check that `ExpiresAtUtc` = `T0 + 6:00`**: the table above assumes the TTL starts when a scheduled message becomes active. If it shows `T0 − 1:00 + 6:00 = T0 + 5:00` (TTL counted from sending), `R1`'s message dies exactly at its deadline and the S4b path cannot happen; the rest is unchanged.

   ```bash
   curl -sS "$JO/api/snapshots/$S4_JOB" | jq '{status, currentRunId, lockedUntil, nextRunAt}' | tee "$EV/s4-snapshot-locked.json"   # lock held by R1
   ```

4. **`T0 + 1 … + 4`: the `LockFailed` runs.** Each minute you see **4201 with `pending=0 lockFailed=1`** (≤ 5 s after the minute), then 4202 `execute=0 failed=1` (the notification), and no 4002. Show the history after `T0 + 4`:

   ```bash
   runs "$S4_JOB" 10 | tee "$EV/s4-history-1-lockfailed.json"
   ```

   ✅ Expected: `R1 Pending`, `R2 … R5 LockFailed` with `errorSummary: "Singleton lock held by run <R1 id>"`, `finishedAt` = their claim time. In `job-run-events/notification-manager` there are 4 `JobRunFailed` messages (peek: 📸 `portal_s4_notifications_lockfailed.png`).

5. **`T0 + 5:00 … + 5:15`: the time-out and the takeover.** In the Orchestrator log: **3002** `TimeOut run=<R1 id> result=TimedOut`, and 4201 `pending=1 lockFailed=0` for `R6`.

   ```bash
   runs "$S4_JOB" 10 | tee "$EV/s4-history-2-timedout.json"
   curl -sS "$JO/api/snapshots/$S4_JOB" | jq '{currentRunId, lockedUntil}' | tee "$EV/s4-snapshot-takeover.json"   # held by R6, LockedUntil = T0 + 10:00
   ```

   ✅ Expected: `R1` is **`TimedOut`**, `R6` is `Pending`, `currentRunId` = `R6`'s id, `lockedUntil` = `T0 + 10:00`. A fifth notification (`TimedOut`) appears in `notification-manager`.

6. **Bring the Runner back** (*Revisions → Activate*; the replica needs ≈ 30 s to start, so activate ≈ 30 s before the moment you want).
   - **S4a (the main run): back at ≈ `T0 + 7:00`.** `R1`'s message is already in the **dead-letter queue**: 📸 `portal_s4_dlq.png` (`job-execution` → *Dead-letter* tab: the message with reason *TTLExpiredException*; expiry is applied lazily, so it may appear a little late, or when the Runner first looks at the queue). The Runner takes `R6`'s message: **5001** `Run started run=<R6 id> … delay≈<~2 min>ms` (started late, but before its deadline at `T0 + 10:00`), 5003 `Succeeded http=200`, 4204 ×2 `Applied`. The lock is released.
   - **S4b (optional second pass): back at ≈ `T0 + 5:30`.** Repeat S4 on a new job (stop the first one, [Clean-up](#3-clean-up-of-demo-jobs)) and **Activate** the Runner at ≈ `T0 + 5:00`, so that the replica is up at ≈ `T0 + 5:30`, inside the one-minute window between the deadline and the TTL. The Runner first takes `R1`'s message and logs **5002** `Run skipped, deadline passed run=<R1 id> deadline=<T0+5:00>`, completes it (no `RunStarted`, no HTTP call), then runs `R6`. Use this pass if you want the 5002 line as evidence.

7. **Afterwards** (one or two more minutes): the next runs are claimed **early again** (the lock is free), start with `delay ≈ 0`, and are `Succeeded`.

   ```bash
   runs "$S4_JOB" 15 | tee "$EV/s4-history-3-final.json"
   ```

   ✅ Expected history (newest first), for S4a: `Succeeded` runs at the end of the list; `R7` (and `R8` if `R6` was still running) `LockFailed`; `R6` `Succeeded`; `R5 … R2` `LockFailed`; `R1` `TimedOut`. **Never** two runs of the same job `Running` at the same time, and **one 5001 per `runId`** (the Runner's `Idempotency-Key` header is the `runId`, so the external service sees each run once).

8. **Stop the job** ([Clean-up](#3-clean-up-of-demo-jobs)); it would otherwise keep firing.

📸 Evidence: the files named above, plus `kql-s4-lock-timeout.csv`: the KQL with `ids = ["<S4_JOB>"]` or the log ids `["[3002]", "[4201]", "[5002]", "[5001]"]`, exported after the scenario. Include the peek of `notification-manager` (`portal_s4_notifications_all.png`: ≥ 5 messages: `LockFailed` × 4–5 and `TimedOut` × 1).

---

## S5 (optional). The Orchestrator is down at run time

**Proves:** the two halves are decoupled by the broker: a run that is already scheduled still executes when the Orchestrator is down, and its status events wait in `job-status` and are applied after the restart.

Use the job of S1 (still running every minute; recreate it per S1 if you stopped it, with `startAt` ≈ 3 min ahead).

1. Wait for **4002** of the next occurrence (`Scheduled … at=<T>`). From this moment the run exists in the broker and in SQL.
2. *Portal → `ca-job-orchestrator` → Revisions and replicas →* **Deactivate**. (A plain *Restart* takes only ≈ 30 s, too short to see anything; deactivating gives a controlled window.) 📸 `portal_s5_orchestrator_deactivated.png`.
3. At `T` the **Runner still executes** the run: **5001** and **5003** `Succeeded http=200` appear in `ca-runner`. Open `job-status`: **Active ≥ 2** (`RunStarted` and `RunCompleted`). 📸 `portal_s5_job_status_waiting.png`.
4. After ≈ 1 minute, **Activate** the Orchestrator revision. Within seconds: **4204** ×2 `status=Running outcome=Applied`, `status=Succeeded outcome=Applied` for that run; `job-status` Active = 0; the history shows the run `Succeeded`. The claim timer resumes: the occurrences missed while it was down are handled by the missed-run policy (one run, then the schedule jumps forward), so expect one run with a past `scheduledFor` and an immediate start.
5. Stop the job.

📸 Evidence: the three screenshots above, `s5-history.json`, `kql-s5-orchestrator-down.csv`.

---

## 3. Clean-up of demo jobs

There is no delete endpoint. A recurring demo job keeps firing every minute (and calling httpbin) until you stop it, so stop each job when its scenario is done. The claim only picks up **`Active`** snapshots, so setting the Orchestrator's snapshot to `Inactive` is enough.

**Option A — through the Orchestrator API (no SQL).** The upsert is version-guarded, so send the snapshot back with `version + 1` and `status: Inactive`:

```bash
stop_job() {
  curl -sS "$JO/api/snapshots/$1" |
    jq '{jobId, userId, version: (.version + 1), status: "Inactive", concurrencyMode, scheduleType,
         startAt: .nextRunAt, repeatStepSize, repeatStepUnit, launchDetails: (.launchDetails | fromjson)}' |
    curl -sS -X PUT "$JO/api/snapshots/$1" -H "Content-Type: application/json" -d @- | jq .
}

stop_job "$S1_JOB"       # prints {"result":"Updated"}
curl -sS "$JO/api/snapshots/$S1_JOB" | jq '{status, version}'     # Inactive, version 2
```

**Option B — SQL** (on the shard from `shard_of`), as in the [SQL guide](../job-scheduler/infra/azure-sql/README.md):

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"
DB=$([ "$(shard_of "$S1_JOB")" = 0 ] && echo job-orchestrator || echo job-orchestrator-shard-1)
sqlcmd -S "tcp:$EUS_FQDN,1433" -d "$DB" --authentication-method ActiveDirectoryDefault -b \
  -Q "UPDATE dbo.JobScheduleSnapshot SET Status = N'Inactive' WHERE JobId = '$S1_JOB';"
```

The job in `job-details` stays `Active`; that is harmless (nothing reads it for scheduling). The whole stack goes away at teardown (guide step 14). **Collect the evidence before it.**

---

## 4. Evidence checklist

All files live in [`06_application_scaling/evidence/`](evidence/). Files from the [Container Apps guide](../job-scheduler/infra/azure-container-apps/README.md#4-evidence) are listed there; this table is the demo.

| File | Scenario | Shows |
|---|---|---|
| `servicebus-*.json` (6 files, from the guide, step 3) | setup | the exported settings of the 4 entities and 2 subscriptions |
| `s1-create-job.txt`, `s1-snapshot.json` | S1 | 201 and the snapshot with `nextRunAt = startAt` built from the event |
| `portal_s1_log_stream.png` | S1 | 4101 (Job Manager) and 4005 (Orchestrator) |
| `portal_s1_job_events_counts.png` | S1 | `orchestrator` subscription: Active 0, Dead-letter 0 |
| `kql-s1-job-created.csv` | S1 | the log of the job-creation flow across the apps |
| `portal_s2_scheduled_message.png` | S2 | one **Scheduled** message on `job-execution` before `T` |
| `portal_s2_log_stream_orchestrator.png`, `portal_s2_log_stream_runner.png` | S2 | 4201/4202/4002 about 60 s early; 5001/5003 at `T` |
| `s2-history-after-claim.json`, `s2-history-after-run.json`, `s2-run.json` | S2 | `Pending` with a sequence number, then `Succeeded` with `startedAt ≈ scheduledFor` |
| `kql-s2-first-run.csv` | S2 | the timeline of the first run |
| `s3-create-job.txt`, `s3-history.json`, `s3-snapshot.json` | S3 | a `Failed` run with `503 Service Unavailable`; the one-time snapshot is `Inactive` |
| `portal_s3_log_stream_runner.png`, `portal_s3_job_run_events_peek.png`, `kql-s3-failure.csv` | S3 | 5003 `Failed http=503`; the `JobRunFailed` message in `notification-manager` |
| `s4-create-job.txt`, `portal_s4_runner_deactivated.png`, `portal_s4_message_expiry.png` | S4 | the setup and the message's `ExpiresAtUtc` |
| `s4-snapshot-locked.json`, `s4-history-1-lockfailed.json`, `portal_s4_notifications_lockfailed.png` | S4 | the lock held by `R1`; `R2…R5` `LockFailed` with notifications |
| `s4-history-2-timedout.json`, `s4-snapshot-takeover.json` | S4 | `R1` `TimedOut` (3002); `R6` took over the expired lock |
| `portal_s4_dlq.png` | S4a | `R1`'s message dead-lettered on TTL |
| `s4-history-3-final.json`, `portal_s4_notifications_all.png`, `kql-s4-lock-timeout.csv` | S4 | the whole sequence, one execution per run, the notifications; 5002 if you ran S4b |
| `portal_s5_orchestrator_deactivated.png`, `portal_s5_job_status_waiting.png`, `s5-history.json`, `kql-s5-orchestrator-down.csv` | S5 | the Runner ran with the Orchestrator down; the status events waited, then were applied (4204) |

---

## 5. Mapping to the task

| Task requirement | Where it is shown |
|---|---|
| **1.** Strategy decision per use case: processing type, events, consumers, messaging infrastructure | [`03-home-task-solution.md`](03-home-task-solution.md) §4 (UC 1.1 real-time, UC 2.1 hybrid) |
| **2.** Set up the messaging infrastructure and document it with screenshots or configuration files | Container Apps guide steps 1–3; `servicebus-*.json` and the entity *Properties* screenshots |
| **3.** Consumer services for both use cases, deployed with Job Manager and Job Orchestrator | The three Container Apps (guide step 10): snapshot consumer and status consumer (Orchestrator), Runner; S1, S2 |
| **3.** HTTP trigger | S1: `POST /api/jobs` → outbox → relay → `JobCreated` |
| **3.** Time triggers | S2: the claim timer (5 s, 60 s look-ahead) and the scheduled delivery at `T`; S4: the stuck-run timer (10 s) and the time-out |
| **3.** Communication between services through the broker | S1 (`job-events`), S2 (`job-execution`, `job-status`), S3 (`job-run-events`) with the message ids and subjects in the logs |
| **3.** *[Optional]* Dead-letter queue and retries | Not built as a pattern (spec §1.1). Visible as **broker behaviour**: S4a (TTL expiry → DLQ), abandon and redelivery up to the max delivery count (`job-execution` 5, others 10) |
| **4.** Demonstrate both use cases with the chosen processing models | UC 1.1: S1. UC 2.1: S2 (happy path), S3 and S4 (failure paths), S5 (decoupling) |
| Robust error handling | S3 (failed call), S4 (lock, time-out, late message), S5 (consumer down) |

---

## 6. Troubleshooting

| Symptom | Fix |
|---|---|
| `create_job` prints `HTTP 403` or hangs | Your IP is not on the allow-list of `ca-job-manager` (guide step 10a); `curl -s https://ifconfig.me`. |
| `HTTP 400` with `schedule.startAt` or `launchDetails.endpoint` | `startAt` must end with `Z`; the endpoint must be an absolute **https** URL. A recurring job needs `repeatStepSize` and `repeatStepUnit`, a one-time job must not have them. |
| The snapshot stays `404` for more than ≈ 10 s | The job outbox relay or the snapshot consumer is not running: check 4101 in `ca-job-manager` and 4004/4005 in `ca-job-orchestrator`; check `Messaging__Enabled` and the RBAC (guide step 15). |
| No 4201 around `T − 60 s` | The job's snapshot is `Inactive`, or `T` is already past (`at_plus` is stale, recompute it), or the claim loop is failing: search for `[4203]`. |
| 4002 appears but the run never starts | The Runner is off or has no RBAC (S4 does this on purpose). Check the replica count and `[5001]`. |
| `GET /api/runs/{id}` returns `400` | `scheduledFor` must be the exact UTC time **with `Z`** and `jobId` is required (see S2). |
| `GET …/runs` is empty or a run is missing | The history is read from the reporting replica and can lag by a few seconds: repeat the call. |
| Nothing in Log Analytics | Lines arrive 2–5 min late. Use the Log stream while a scenario runs. |
| The dead-letter queue is empty in S4a | Expiry is applied lazily. Refresh after the Runner is back (it receives from the queue, which triggers it), or check after a few minutes. |
| `[4205] Unexpected subject … abandoning` | A message with an unknown subject reached the snapshot consumer (not part of the demo); it is retried and dead-lettered by the broker. |
