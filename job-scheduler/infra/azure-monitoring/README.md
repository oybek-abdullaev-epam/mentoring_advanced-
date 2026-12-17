# Azure Portal setup guide — monitoring the Runner (Application Insights, alerts, dashboard)

This is the **configuration document** for lesson 8 (logging and monitoring, [home task](../../../08_logging_and_monitoring/03-home-task.md)). On top of the lesson 6 stack you create a workspace-based Application Insights resource, give the Runner's managed identity the right to send metrics, ship a new Runner revision that exports its custom metrics, create one action group, **8 alert rules** and one shared dashboard **by hand in the Azure Portal**, generate demo load, prove that the alerts fire, capture the screenshots, and tear everything down. There is no IaC. `az` is used only for `az login`, read-only checks (`show` / `list` / `exists`) and `az acr build` (step 3).

It continues the [SQL guide](../azure-sql/README.md) and the [Container Apps guide](../azure-container-apps/README.md): the same resource group, the same `<suffix>`, the same apps. Every name, threshold, window, severity, alert description, KQL query, dashboard tile and screenshot file name comes from the [spec](../../../08_logging_and_monitoring/implementation/spec.md); if this guide and the spec ever disagree, the spec wins. The demo load reuses the helpers of the [lesson 6 runbook](../../../06_application_scaling/04-demo.md).

**The graded deliverable is the screenshots** in `08_logging_and_monitoring/evidence/` ([Reference 7](#7-evidence)). There are no JSON exports, no KQL output files and no design document.

> ## ⚠️ COST WARNING
> **This guide itself adds only ≈ $0.003/h** (App Insights ingestion inside the free 5 GB, 8 alert rules; the dashboard and the alert e-mails are free; see [Cost](#8-cost)). **But it starts by rebuilding the lesson 6 stack: ≈ $2.57/h idle, up to ≈ $2.80/h under load** (SQL ≈ $2.50/h + Container Apps ≈ $0.07–0.30/h). The demo needs **at least 70 minutes of load**, so plan a 3–4 hour session (≈ $8–11). **Delete the resource group in the same session** (step 10). Create the budget alert in step 0 **before** creating any resource.

Contents: [Reference](#reference) · [Step 0](#0-before-you-start) · [1](#1-application-insights) · [2](#2-rbac) · [3](#3-new-runner-revision) · [4](#4-generate-load-and-verify-the-metrics) · [5](#5-action-group) · [6](#6-alert-rules) · [7](#7-dashboard) · [8](#8-prove-the-alerts-fire) · [9](#9-stop-the-demo-jobs) · [10](#10-teardown) · [11](#11-troubleshooting)

---

## Reference

### 1. Topology

Only the Runner (`ca-runner`) is monitored. The only Service Bus signals used are those of its input queue, `job-execution`.

```mermaid
flowchart LR
  subgraph RG["rg-jobscheduler-repl-eus"]
    RN["ca-runner<br/>Meter JobScheduler.Runner"]
    SB["sb-jobscheduler-suffix-eus<br/>queue job-execution"]
    LAW["log-jobscheduler-eus<br/>ContainerAppConsoleLogs_CL"]
    APPI["appi-jobscheduler-eus<br/>workspace-based, local auth off"]
    AG["ag-jobscheduler-oncall<br/>e-mail"]
    AL["8 alert rules<br/>alert-runner-*"]
    DASH["dash-jobscheduler-runner"]
    ID["id-jobscheduler-apps"]
  end
  RN -->|console logs| LAW
  RN -->|"OTel metrics (Entra)"| APPI
  APPI -.->|stores in| LAW
  SB -->|ExecuteJob| RN
  AL --> AG
  ID -.->|Monitoring Metrics Publisher| APPI
  DASH -.- APPI
  DASH -.- SB
  DASH -.- RN
  DASH -.- LAW
```

`<suffix>` is the same token you chose in the SQL guide (e.g. `oa42`).

| Resource | Name | Notes |
|---|---|---|
| Resource group | `rg-jobscheduler-repl-eus` | rebuilt in step 0; East US |
| Container app (monitored) | `ca-runner` | from the Container Apps guide; gets the `runner:v2` revision in step 3 |
| Service Bus namespace | `sb-jobscheduler-<suffix>-eus` | queue `job-execution` = the Runner's input |
| Log Analytics workspace | `log-jobscheduler-eus` | console logs of the apps (`ContainerAppConsoleLogs_CL`); also stores the App Insights data |
| Managed identity | `id-jobscheduler-apps` | the identity the Runner already uses |
| Container registry | `acrjobscheduler<suffix>` | `runner:v2` is built into it |
| **Application Insights** | `appi-jobscheduler-eus` | **new**; workspace-based on `log-jobscheduler-eus`; *Local Authentication* = **Disabled** |
| **Role assignment** | *Monitoring Metrics Publisher* | **new**; scope `appi-jobscheduler-eus`, member `id-jobscheduler-apps` |
| **Action group** | `ag-jobscheduler-oncall` | **new**; display (short) name `js-oncall`; one e-mail receiver `email-me`; common alert schema **On** |
| **Alert rules** | `alert-runner-*` | **new**; 7 metric alerts + 1 log search alert ([Reference 4](#4-alert-rules)) |
| **Dashboard** | `dash-jobscheduler-runner` | **new**; shared, published to the resource group, East US |
| **Runner image** | `runner:v2` | **new tag**; new revision of `ca-runner` |

Tags on every **new** resource: `project=job-scheduler`, `lesson=8-monitoring`. The rebuilt lesson 4/6 resources keep the tags of their own guides.

### 2. Runner configuration

The Runner's metrics code (meter `JobScheduler.Runner`) is already in the image; it exports **only when** `APPLICATIONINSIGHTS_CONNECTION_STRING` is non-empty, and it authenticates with the existing `DefaultAzureCredential` (`AZURE_CLIENT_ID` = client id of `id-jobscheduler-apps`). Step 3 adds two plain (non-secret) environment variables to `ca-runner`; all lesson 6 variables stay unchanged.

| Env var | Value | Default without it |
|---|---|---|
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | the *Connection String* of `appi-jobscheduler-eus` → *Overview* | empty → exporter off, nothing is sent |
| `Runner__LongRunningThreshold` | `00:00:05` | `00:00:30` |

- **Why the connection string is a plain variable and not a secret:** once local authentication is disabled on App Insights (step 1), the instrumentation key in the string can no longer ingest anything; only a sender with an Entra token and the *Monitoring Metrics Publisher* role can. The string only says *where* to send.
- **Why 5 seconds:** the demo's slow job calls `https://httpbin.org/delay/8`, and httpbin caps `/delay/{n}` at 10 s, so the 30 s default could never be reached. With 5 s, every 8 s run counts as long-running.

### 3. Signals

**Built-in** (no code):

| Task item | Resource | Metric (Portal name / REST name) | Filter |
|---|---|---|---|
| CPU | `ca-runner` | *CPU Usage Percentage (Preview)* / `CpuPercentage` | — |
| CPU (fallback if the preview metric is missing) | `ca-runner` | *CPU Usage* / `UsageNanoCores` | 70 % of 0.5 vCPU = `350000000` |
| Memory | `ca-runner` | *Memory Percentage (Preview)* / `MemoryPercentage`; *Memory Working Set Bytes* / `WorkingSetBytes` | — |
| Replicas / restarts | `ca-runner` | *Replica Count* / `Replicas`; *Total Replica Restart Count* / `RestartCount` | — |
| Requests Count | `sb-jobscheduler-<suffix>-eus` | *Completed Messages* / `CompletedMessages` | `EntityName = job-execution` |
| Backlog | `sb-jobscheduler-<suffix>-eus` | *Count of active messages…* / `ActiveMessages`; *Count of scheduled messages…* / `ScheduledMessages` | `EntityName = job-execution` |
| Retry / DLQ | `sb-jobscheduler-<suffix>-eus` | *Count of dead-lettered messages…* / `DeadletteredMessages` | `EntityName = job-execution` |
| Request Time | `appi-jobscheduler-eus` | `runner.task.duration` (Avg, Max) + KQL p95/p99 | — |

The Runner has no ingress, so the HTTP *Requests* / *Response Time* metrics of Container Apps stay empty: **Requests Count = Completed Messages** of `job-execution` (each run completes exactly one `ExecuteJob` before the call), **Request Time = `runner.task.duration`** plus the KQL percentiles.

**Custom** (meter `JobScheduler.Runner`, no dimensions on any instrument). In App Insights → *Metrics* they appear under the metric namespace **`azure.applicationinsights`** (*Custom*). **If your Portal lists them under a namespace named after the meter (`JobScheduler.Runner`) instead, use that one**; the metric names do not change. In App Insights → *Logs* they are rows of the `customMetrics` table.

| Instrument | Kind | Recorded | Task metric | Portal aggregation |
|---|---|---|---|---|
| `runner.tasks.processed` | counter | +1 for every run the Runner finished calling (Succeeded **or** Failed) | **TasksProcessedPerHour** | Sum, time grain **1 hour** |
| `runner.tasks.failed` | counter | +1 when the outcome is `Failed` (non-2xx, exception, or time-out at the deadline) | **FailedTasksCount** | Sum |
| `runner.tasks.long_running` | counter | +1 when the duration is **>** `Runner:LongRunningThreshold` (any outcome) | **LongRunningTasksCount** | Sum |
| `runner.task.duration` | histogram (ms) | duration of every finished run (= `DurationMs` of log 5003) | Request Time | Avg, Max |

A long-running task is counted when it **finishes**. Azure Monitor has no percentiles for custom metrics, so p50/p95/p99 come from KQL over log line 5003.

### 4. Alert rules

All rules: resource group `rg-jobscheduler-repl-eus`, action group `ag-jobscheduler-oncall`, **Automatically resolve alerts** on, tags as above. The **operational hint** goes into the rule's **Description** (it is printed in the alert e-mail) and starts with `Check first:`.

| # | Rule name | Scope | Signal | Condition | Window / frequency | Severity |
|---|---|---|---|---|---|---|
| 1 | `alert-runner-cpu` | `ca-runner` | `CpuPercentage` | Average **≥ 70** | 5 min / 1 min | 2 – Warning |
| 2 | `alert-runner-memory` | `ca-runner` | `MemoryPercentage` | Average **≥ 80** | 5 min / 1 min | 2 – Warning |
| 3 | `alert-runner-executions-spike` | Service Bus namespace | `CompletedMessages`, `EntityName = job-execution` | Total **> 300** | 5 min / 1 min | 3 – Informational |
| 4 | `alert-runner-backlog` | Service Bus namespace | `ActiveMessages`, `EntityName = job-execution` | Average **> 100** | 5 min / 1 min | 2 – Warning |
| 5 | `alert-runner-dead-letters` | Service Bus namespace | `DeadletteredMessages`, `EntityName = job-execution` | Maximum **> 0** | 5 min / 5 min | 2 – Warning |
| 6 | **`alert-runner-failed-tasks`** | `appi-jobscheduler-eus` | `runner.tasks.failed` | Total **≥ 3** | 5 min / 1 min | **1 – Error** |
| 7 | `alert-runner-long-running` | `appi-jobscheduler-eus` | `runner.tasks.long_running` | Total **≥ 1** | 15 min / 5 min | 3 – Informational |
| 8 | `alert-runner-duration-p95` | `log-jobscheduler-eus` (log search) | KQL p95 query (step 6h) | `p95DurationMs` **> 30000**, ≥ 1 row | 15 min / 5 min | 3 – Informational |

In the metric-rule wizard, *window* = **Lookback period** and *frequency* = **Check every**; in the log search wizard, *window* = **Aggregation granularity** and *frequency* = **Frequency of evaluation**.

Descriptions (operational hints), verbatim:

1. `Check first: Replica Count of ca-runner - if it is at max (3), KEDA cannot scale further; then the job-execution backlog and Runner:MaxConcurrentCalls; then the log stream for a hot loop or exception storm.`
2. `Check first: Memory Working Set trend (steady climb = leak, steps = load); Total Replica Restart Count (OOM kills); unusually large responses from job endpoints.`
3. `Check first: which jobs are firing (KQL: 5001 lines by job); a burst of schedules at the top of the hour; a redelivery loop (Abandoned messages on job-execution).`
4. `Check first: Replica Count at max and CPU of ca-runner; run duration p95 (slow endpoints hold concurrency slots); the KEDA scale rule status in the revision's system logs.`
5. `Check first: peek the job-execution DLQ in Service Bus Explorer. DeadLetterReason=MaxDeliveryCountExceeded -> Runner keeps abandoning (bad body, or RunStarted publish to job-status failing: look for 401/403). TTLExpiredException -> Runner was down or backlog older than 6 min.`
6. `Check first: KQL "failed runs by job and HTTP code" on log-jobscheduler-eus. One job/endpoint -> the target is down (owner's issue). Many jobs -> Runner egress/DNS problem or deadline time-outs (check duration).`
7. `Check first: KQL top slow runs by job (duration from 5003 lines); latency of those target endpoints; runs close to the 5 min run lease will time out.`
8. `Check first: which jobs dominate the tail (KQL top slow runs); whether Runner CPU or backlog is also high (Runner-side) or only a few endpoints are slow (target-side).`

With the demo load ([step 4](#4-generate-load-and-verify-the-metrics)) **rules 6 and 7 fire**; that is the proof of the e-mail path. Rules 1–5 and 8 stay quiet (CPU, memory and backlog are low, there are no dead letters, and the slowest run is ≈ 8 s, far below 30 s).

### 5. Dashboard tiles

`dash-jobscheduler-runner`: default time range **Past 4 hours**, auto-refresh on. Metric tiles are pinned from *Metrics* (*Save to dashboard → Pin to dashboard*), log tiles from *Logs* (*Save → Pin to Azure dashboard*), then titled exactly as below.

| # | Row | Title | Source | Content |
|---|---|---|---|---|
| 1 | Runtime (built-in) | `CPU %` | `ca-runner` | `CpuPercentage` Avg + Max, line |
| 2 | Runtime | `Memory %` | `ca-runner` | `MemoryPercentage` Avg + Max, line |
| 3 | Runtime | `Replicas` | `ca-runner` | `Replicas` Max, line |
| 4 | Runtime | `Executions (Requests Count)` | Service Bus | `CompletedMessages` Sum, `EntityName = job-execution`, 1 min grain, bar |
| 5 | Runtime | `job-execution backlog` | Service Bus | `ActiveMessages` Avg + `ScheduledMessages` Avg, `EntityName = job-execution`, line |
| 6 | Runtime | `Dead-lettered (job-execution)` | Service Bus | `DeadletteredMessages` Max, `EntityName = job-execution` |
| 7 | Tasks (custom) | `TasksProcessedPerHour` | App Insights | `runner.tasks.processed` Sum, **time grain 1 hour**, bar; tile time range **Past 24 hours** |
| 8 | Tasks | `FailedTasksCount` | App Insights | `runner.tasks.failed` Sum, 5 min grain, bar |
| 9 | Tasks | `LongRunningTasksCount` | App Insights | `runner.tasks.long_running` Sum, 5 min grain, bar |
| 10 | Tasks | `Task duration avg / max (ms)` | App Insights | `runner.task.duration` Avg + Max, line |
| 11 | Tasks | `Task duration p50 / p95 / p99 (ms)` | Log Analytics | KQL: duration percentiles (step 7) |
| 12 | Tasks | `Failure rate %` | Log Analytics | KQL: failure rate (step 7) |

### 6. KQL

All queries run on `log-jobscheduler-eus` (table `ContainerAppConsoleLogs_CL`, column `Log_s`, as in lesson 6), except the `customMetrics` cross-check, which runs in App Insights → *Logs*. They parse log 5003: `Run completed run={RunId} status={Status} http={HttpStatusCode} duration={DurationMs}ms` (`http=` is empty on exceptions and time-outs). **Every `let RunnerRuns = …;` block must be pasted together with the query that uses it**; the steps give each one as a single ready-to-paste block:

| Query | Used by | Where |
|---|---|---|
| Duration percentiles (base + p50/p95/p99) | tile 11 | [step 7](#7-dashboard) |
| Failure rate (base + 15 min rate) | tile 12 | [step 7](#7-dashboard) |
| p95 alert query (base + p95 with `runs >= 5`) | rule 8 | [step 6h](#6-alert-rules) |
| `customMetrics` cross-check | optional check | [step 4](#4-generate-load-and-verify-the-metrics) |
| Failed runs by job and HTTP code | the hint of rule 6 | below |

**Failed runs by job and HTTP code** (the first thing to run when `alert-runner-failed-tasks` fires). Log 5003 has no job id, so it is joined to log 5001 (`Run started run={RunId} job={JobId} …`) by run id:

```kusto
let RunnerRuns = ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-runner" and Log_s has "Run completed"
| extend Status = extract(@"status=(\w+)", 1, Log_s),
         Http = extract(@"http=(\d*)", 1, Log_s),
         DurationMs = toint(extract(@"duration=(\d+)ms", 1, Log_s));
let Started = ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-runner" and Log_s has "Run started"
| extend RunId = extract(@"run=([0-9a-f-]+)", 1, Log_s), JobId = extract(@"job=([0-9a-f-]+)", 1, Log_s);
RunnerRuns
| where TimeGenerated > ago(1h) and Status == "Failed"
| extend RunId = extract(@"run=([0-9a-f-]+)", 1, Log_s)
| join kind=leftouter (Started | project RunId, JobId) on RunId
| summarize failures = count() by JobId, Http
| order by failures desc
```

During the demo it returns one row: the job id of `mon-fail` with `Http = 500`.

### 7. Evidence

Screenshots only, in `08_logging_and_monitoring/evidence/` (step 0 creates it). Each one must show the resource name and, where relevant, the values listed.

**Scoreboard screenshots** (each proves one criterion of the task's scoreboard):

| # | Criterion | File | Must be visible | Step |
|---|---|---|---|---|
| S1 | 60–89: dashboard with built-in **CPU, Memory, Requests Count, Request Time** | `01_dashboard_builtin.png` | `dash-jobscheduler-runner` row 1 with data: `CPU %`, `Memory %`, `Executions (Requests Count)`, and Request Time tiles 10/11 (`Task duration …`) | 7 |
| S2 | 60–89: an alert with **evaluation window, severity, notification channel, operational hint** | `02_alert_cpu_condition.png` | `alert-runner-cpu` *Condition*: signal, threshold, *Check every* 1 min, *Lookback period* 5 min | 6a |
| S3 | ″ | `03_alert_cpu_actions_details.png` | the same rule's *Actions* (`ag-jobscheduler-oncall`) and *Details* (severity 2, Description = hint); two screenshots side by side are fine | 6a |
| S4 | ″ (channel) | `04_action_group_email.png` | `ag-jobscheduler-oncall` with the e-mail receiver `email-me` | 5 |
| S5 | 90–100: custom metrics **implemented** | `05_custom_metrics_explorer.png` | App Insights *Metrics* with `runner.tasks.processed`, `runner.tasks.failed`, `runner.tasks.long_running` plotted with data | 4 |
| S6 | 90–100: custom metrics **on the dashboard** | `06_dashboard_custom.png` | dashboard row 2: `TasksProcessedPerHour` (hourly bar), `FailedTasksCount`, `LongRunningTasksCount` with data | 7 |
| S7 | 90–100: **failed-tasks alert configured** | `07_alert_failed_tasks.png` | `alert-runner-failed-tasks`: `runner.tasks.failed` Total ≥ 3, 5 min / 1 min, Sev 1, action group, Description | 6f |
| S8 | 90–100: failed-tasks alert **works** | `08_alert_failed_tasks_fired.png` | *Monitor → Alerts* with `alert-runner-failed-tasks` fired (Sev 1) | 8 |
| S9 | ″ | `09_email_failed_tasks.png` | the received e-mail, description (hint) visible | 8 |

**Supporting screenshots:**

| File | Shows | Step |
|---|---|---|
| `10_alert_rules_list.png` | all 8 `alert-runner-*` rules (*Monitor → Alerts → Alert rules*) with the severity column | 6 |
| `11_dashboard_full.png` | the whole dashboard (both rows) | 7 |
| `12_appi_overview.png` | App Insights, workspace-based on `log-jobscheduler-eus`, local authentication disabled | 1 |
| `13_appi_role_assignment.png` | *Monitoring Metrics Publisher* for `id-jobscheduler-apps` | 2 |
| `14_runner_revision_env.png` | `ca-runner` v2 revision with the two new env vars | 3 |
| `15_alert_long_running_fired.png` | `alert-runner-long-running` fired | 8 |

Taking a screenshot on macOS: `⌘ ⇧ 4`, then `Space` and click the browser window (or drag a region). The file lands on the Desktop; rename it and move it into the folder, e.g. `mv ~/Desktop/Screenshot*.png "$EV/<file name>.png"` (with only that one screenshot on the Desktop).

### 8. Cost

Prices from the Azure Retail Prices API (`https://prices.azure.com/api/retail/prices`, checked **2026-12-17**, USD, `armRegionName eq 'eastus'`):

| Meter (API `$filter`, meter name) | Price |
|---|---|
| Log Analytics, *Analytics Logs Data Ingestion*, pay-as-you-go (`serviceName eq 'Log Analytics'`) | **$2.30 per GB**; the first **5 GB per month** are free (tier 0–5 GB = $0) |
| Application Insights ingestion (`serviceName eq 'Application Insights'`) | **no meter of its own** for a workspace-based resource: its data lands in `log-jobscheduler-eus` and is billed as the Log Analytics ingestion above. (The API only lists the legacy meters *Enterprise Overage Data* $2.30/GB and *Data Retention* $0.10/GB-month.) |
| Custom metrics without dimensions (the Runner's 4 instruments) | **free** (Microsoft Learn: storing nondimensional custom metrics is free up to a quota); only their copy in `customMetrics` counts as log ingestion. Leave *custom metric dimensions* off. |
| Metric alert rule, *Alerts Metric Monitored* (`serviceName eq 'Azure Monitor'`) | **$0.10 per monitored time series per month**; the first **10** time series are free (tier 0–10 = $0) |
| Log search alert rule at 5 min frequency, *Alerts System Log Monitored at 5 Minute Frequency* (`serviceName eq 'Azure Monitor'`) | **$1.50 per rule per month** |
| Action group e-mail, *Emails* (`serviceName eq 'Azure Monitor'`, product *Azure Monitor Emails*) | the first **1,000 per month are free**, then $0.00002 each |
| Azure Portal shared dashboard | no meter: **free** |

Each metric rule here watches exactly **one** time series (no dimension splitting; the Service Bus rules *filter* on one `EntityName` value), so the 7 metric rules are 7 time series, inside the free 10. Monthly meters are charged pro rata for the hours the rule exists.

| Item | $/h |
|---|---|
| Console logs + `customMetrics` rows: a few MB over the session, inside the free 5 GB | ≈ 0 (≤ 0.01 if the free grant is already used up) |
| 7 metric rules: inside the free 10 time series (otherwise 7 × $0.10 / 730 h) | 0 (≤ 0.001) |
| 1 log search rule at 5 min: $1.50 / 730 h | 0.002 |
| Action group, e-mails, dashboard | 0 |
| **This guide** | **≈ $0.003/h** |
| Rebuilt stack: SQL ([SQL guide](../azure-sql/README.md#5-cost)) ≈ 2.50 + Container Apps ([Container Apps guide](../azure-container-apps/README.md#5-cost)) 0.07–0.30 | 2.57–2.80 |

The SQL stack dominates the bill. Delete it with the rest.

---

## Step-by-step

Every step: **Portal path** → **field = value** → *why*, then a **✅ Check**. Screenshots go to `08_logging_and_monitoring/evidence/` with exactly the file name given. Portal labels shift slightly between releases; if a label differs, pick the closest one and keep the **values**. The labels below were checked against Microsoft Learn on 2026-12-17. Put the tags `project=job-scheduler` and `lesson=8-monitoring` on every resource you create here (the *Tags* tab of each wizard): step 10 and the cost analysis use them to find leftovers.

### 0. Before you start

1. **Define the shell variables** (re-define them in every new terminal; edit `SUFFIX`):
   ```bash
   export SUFFIX="oa42"
   export RG="rg-jobscheduler-repl-eus"
   export EUS_FQDN="sql-jobscheduler-${SUFFIX}-eus.database.windows.net"
   export SB_NS="sb-jobscheduler-${SUFFIX}-eus"
   export SB_FQDN="${SB_NS}.servicebus.windows.net"
   export ACR="acrjobscheduler${SUFFIX}"
   export APPI="appi-jobscheduler-eus"
   export LAW="log-jobscheduler-eus"
   export EV="/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/08_logging_and_monitoring/evidence"
   echo "$SB_FQDN"
   ```
   ✅ Check: the host name prints with your suffix.
2. **Budget alert**: *Cost Management + Billing → Cost Management → Budgets → + Add* → scope = your subscription; name `lesson-8-budget`; amount = **20** USD (monthly); alert conditions = **50 %, 90 %, 100 %** of actual cost, recipient = your e-mail. *Why:* the rebuilt SQL stack alone is ~$2.50/h; $20 is reached in about 8 hours.
   ✅ Check: the budget appears in the *Budgets* list.
3. **Evidence folder** (from `job-scheduler/`):
   ```bash
   cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"
   mkdir -p ../08_logging_and_monitoring/evidence
   ```
   ✅ Check: `ls "$EV"` runs without error.
4. **Get the current code.** The images must contain the Runner metrics code:
   ```bash
   git switch main && git pull
   ls src/JobScheduler.Runner/RunnerMetrics.cs
   ```
   ✅ Check: the file exists. If it does not, the metrics code is not on `main` yet; stop here.
5. **Rebuild the stack.** The lesson 6 stack was torn down; rebuild it with the existing guides, in this order:
   - [SQL guide](../azure-sql/README.md) **steps 0–6 and 9** (resource group, server, the databases and the named replica, schema and seed, DAL secrets);
   - [Container Apps guide](../azure-container-apps/README.md) **steps 0–11** (Service Bus and entities, identity, RBAC, SQL access, registry, images, workspace and environment, the three apps, verify). You can skip its `lesson-6-budget` (you have `lesson-8-budget`).

   **Skip every 📸 and every evidence export of those guides**: the lesson 4 and 6 evidence already exists and must not be overwritten. Concretely: skip Container Apps step 3 (the JSON exports), drop the `| tee …` part of the commands in Container Apps steps 6b and 11.3, and skip the KQL export of step 11.4.

   The images of Container Apps step 8 are built from the current `main`, so **`runner:v1` already contains the instrumentation**; it just exports nothing until `APPLICATIONINSIGHTS_CONNECTION_STRING` is set (step 3).

   ✅ Check: the three apps are *Running* ([Container Apps guide step 11](../azure-container-apps/README.md#11-verify)). Read-only CLI check:
   ```bash
   az group exists -n "$RG"
   az containerapp list -g "$RG" --query "[].{name:name, state:properties.runningStatus}" -o table
   az resource show -g "$RG" -n "$LAW" --resource-type Microsoft.OperationalInsights/workspaces --query "{name:name, location:location}" -o table
   ```
   prints `true`, the three apps `Running`, and `log-jobscheduler-eus` in `eastus`.

### 1. Application Insights

1. *Application Insights → + Create* (or *Create a resource → Monitoring & Diagnostics → Application Insights*).
2. *Basics*: **Resource group** = `rg-jobscheduler-repl-eus` · **Name** = `appi-jobscheduler-eus` · **Region** = `East US` · *Workspace details*: **Subscription** = yours, **Log Analytics Workspace** = `log-jobscheduler-eus`. *Why:* a workspace-based resource stores its data in the workspace that already holds the console logs, so one workspace, one bill, and KQL can see both. (Classic App Insights is retired, so the Portal no longer asks for a *Resource Mode*; older Portals: *Resource Mode* = **Workspace-based**.)
3. *Tags*: `project=job-scheduler`, `lesson=8-monitoring`. *Review + create → Create*.
4. **Disable local authentication.** Open the resource → *Configure → Properties* → **Local Authentication**: `Enabled (click to change)` → select **Disabled** → *Apply*. (The *Overview* then shows *Local Authentication: Disabled*; some Portal versions let you click it there too.) *Why:* only Entra-authenticated senders can ingest. The instrumentation key in the connection string stops being a write credential, the Runner sends with its managed identity (step 2), and the posture matches Service Bus (keys disabled).
5. **Copy the connection string**: *Overview → Essentials → Connection String* → copy button. It starts with `InstrumentationKey=` and contains `IngestionEndpoint=https://eastus-…`. Keep it in your clipboard or a scratch note for step 3; do not commit it anywhere.
6. 📸 Screenshot: the *Overview* with *Workspace* = `log-jobscheduler-eus` and *Local Authentication* = `Disabled` visible (add the *Properties* blade next to it if the Overview does not show both) → `12_appi_overview.png`.

✅ Check: the Overview names the workspace and shows local authentication disabled. Read-only CLI check:
```bash
az resource show -g "$RG" -n "$APPI" --resource-type Microsoft.Insights/components \
  --query "{location:location, workspace:properties.WorkspaceResourceId, disableLocalAuth:properties.DisableLocalAuth}" -o json
```
prints `eastus`, a workspace id ending in `/workspaces/log-jobscheduler-eus`, and `"disableLocalAuth": true`.

> Creating App Insights in the Portal may also create a smart-detection rule `Failure Anomalies - appi-jobscheduler-eus` and an action group `Application Insights Smart Detection` in the same resource group. They are not part of this guide; leave them and ignore them in the alert rule list.

### 2. RBAC

1. *appi-jobscheduler-eus → Access control (IAM) → + Add → Add role assignment*.
2. *Role*: search **Monitoring Metrics Publisher** → select it → *Next*.
3. *Members*: **Assign access to** = `Managed identity` → *+ Select members* → subscription, **Managed identity** = `User-assigned managed identity` → `id-jobscheduler-apps` → *Select* → *Review + assign*.
   *Why:* with local authentication off, ingestion needs an Entra token whose principal has this role **on the App Insights resource**. Despite its name, the role publishes all telemetry, not only metrics. The scope is the App Insights resource, not the workspace.
4. 📸 Screenshot: *Access control (IAM) → Role assignments*, filtered to *Monitoring Metrics Publisher*, showing `id-jobscheduler-apps` → `13_appi_role_assignment.png`.

> **RBAC can take 5–10 minutes to apply.** Until then the exporter is refused (401/403) and no metric appears; wait before debugging.

✅ Check: *Role assignments* lists `id-jobscheduler-apps` with *Monitoring Metrics Publisher*. Read-only CLI check:
```bash
az role assignment list --scope "$(az resource show -g "$RG" -n "$APPI" --resource-type Microsoft.Insights/components --query id -o tsv)" \
  --query "[].{role:roleDefinitionName, type:principalType, principalId:principalId}" -o table
az identity show -g "$RG" -n id-jobscheduler-apps --query principalId -o tsv
```
the first command lists `Monitoring Metrics Publisher` with `ServicePrincipal` and the same `principalId` that the second prints.

### 3. New Runner revision

1. **Build `runner:v2`** (from `job-scheduler/`, after the `git pull` of step 0):
   ```bash
   cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"
   az acr build -r "$ACR" -t runner:v2 -f src/JobScheduler.Runner/Dockerfile .
   ```
   *Why v2 when v1 already has the code:* `runner:v1` was built in step 0 from the same `main`, so the two images normally contain the same code. The new tag makes the monitoring revision explicit (the screenshot of this step shows `runner:v2`) and guarantees that the image has the metrics code even if v1 came from an older checkout. **How to tell whether v1 already has it:** v1 has it if `RunnerMetrics.cs` was in your checkout when you ran step 0's `az acr build`, i.e. its last commit is older than the image:
   ```bash
   git log -1 --format='%ci' -- src/JobScheduler.Runner/RunnerMetrics.cs
   az acr repository show -n "$ACR" --image runner:v1 --query createdTime -o tsv
   ```
   If the image time is later, you may keep `v1` in the next sub-step instead of `v2` (and the screenshot shows `v1`). Building v2 takes ≈ 2 minutes and is the documented path.
2. *ca-runner → Application → Revisions and replicas → + Create new revision* (this is *Edit and deploy*). In the *Container* tab select the container → *Edit container* pane:
   - **Image tag** = `v2` (registry, image `runner` and the managed-identity authentication stay as they are).
   - *Environment variables* → *+ Add* twice, each with **Source** = `Manual entry`:
     - **Name** = `APPLICATIONINSIGHTS_CONNECTION_STRING` · **Value** = the connection string of step 1;
     - **Name** = `Runner__LongRunningThreshold` · **Value** = `00:00:05`.
   - *Save → Create*.
   *Why:* the exporter is registered only when the connection string is non-empty; the threshold is lowered so the 8 s demo job counts as long-running ([Reference 2](#2-runner-configuration)). The connection string is a **plain** variable, not a secret reference: with local auth disabled it cannot ingest on its own. Everything else (the lesson 6 variables, the identity, the KEDA scale rule) carries over; double underscores in `Runner__…` are required.
3. 📸 Screenshot: *ca-runner → Application → Containers* (or the new revision's details) showing image `runner:v2` and the *Environment variables* list with the two new rows (the connection string may be visible; it is not a secret) → `14_runner_revision_env.png`.

✅ Check: the new revision (`ca-runner--<suffix>`) is *Active* and *Running* with 100 % traffic, the old one *Inactive*; *Monitoring → Log stream → Console* shows the normal startup (`Application started`, `Hosting environment: Development`) and no exception. Read-only CLI check (prints the variable **names** only):
```bash
az containerapp revision list -g "$RG" -n ca-runner --query "[].{name:name, active:properties.active, image:properties.template.containers[0].image}" -o table
az containerapp show -g "$RG" -n ca-runner --query "properties.template.containers[0].env[].name" -o tsv
```
the active revision runs `acrjobscheduler<suffix>.azurecr.io/runner:v2`; the names include `APPLICATIONINSIGHTS_CONNECTION_STRING` and `Runner__LongRunningThreshold` next to the four lesson 6 ones.

### 4. Generate load and verify the metrics

Three **Concurrent, recurring, every-minute** jobs, created through the Job Manager API exactly like lesson 6 runbook S1:

| Job name | Endpoint (GET) | Expected per hour |
|---|---|---|
| `mon-ok` | `https://httpbin.org/status/200` | 60 processed |
| `mon-fail` | `https://httpbin.org/status/500` | 60 processed, 60 failed |
| `mon-slow` | `https://httpbin.org/delay/8` | 60 processed, 60 long-running (8 s > 5 s) |

**Plan the timing.** The jobs must run **at least 70 minutes** and tile 7 (`TasksProcessedPerHour`) must show one **full clock-hour bar** (≈ 180). Hourly bars cover whole clock hours, so **create the jobs about 10 minutes before a full hour** (e.g. at 14:50 for the 15:00–16:00 bar, ready at ≈ 16:05). If you start at another time, run until the first complete clock hour is over. Keep the jobs running until step 8 is done; do steps 5–7 while they run:

| Time after the jobs start | What |
|---|---|
| + 5–10 min | the custom metrics appear (this step) |
| + 10–40 min | action group and alert rules (steps 5–6); rules 6 and 7 fire 5–15 min after you create them (step 8) |
| + 40–70 min | dashboard (step 7) |
| ≥ 70 min, after a full clock hour | dashboard screenshots (step 7), then stop the jobs (step 9) |

1. **Shell helpers** (from [lesson 6 runbook §1.1](../../../06_application_scaling/04-demo.md#11-shell-variables) and [§3](../../../06_application_scaling/04-demo.md#3-clean-up-of-demo-jobs)). Paste into the terminal and keep it open; take the two host names from *Container App → Overview → Application Url*. You need `jq` (`brew install jq`) and your IP on both IP allow-lists (Container Apps guide step 10a).
   ```bash
   export JM="https://<ca-job-manager fqdn>"          # no trailing slash
   export JO="https://<ca-job-orchestrator fqdn>"
   export USER_ID="11111111-1111-1111-1111-111111111111"

   # A UTC time N minutes ahead with the seconds set to :00 (macOS/BSD date; on Linux: date -u -d "+$1 min" +%Y-%m-%dT%H:%M:00Z)
   at_plus() { date -u -v+"$1"M +%Y-%m-%dT%H:%M:00Z; }

   # Create a job. Usage: create_job <file with the JSON body> <output file>. Prints the status and body, sets $JOB_ID.
   create_job() {
     local resp code body
     resp=$(curl -sS -w $'\n%{http_code}' -X POST "$JM/api/jobs" -H "X-User-Id: $USER_ID" -H "Content-Type: application/json" -d @"$1")
     code=${resp##*$'\n'}; body=${resp%$'\n'*}
     { echo "HTTP $code"; echo "$body" | jq .; } | tee "$2"
     JOB_ID=$(echo "$body" | jq -r .id); export JOB_ID
   }

   # Stop a job: set its Orchestrator snapshot Inactive (version-guarded upsert, version + 1).
   stop_job() {
     curl -sS "$JO/api/snapshots/$1" |
       jq '{jobId, userId, version: (.version + 1), status: "Inactive", concurrencyMode, scheduleType,
            startAt: .nextRunAt, repeatStepSize, repeatStepUnit, launchDetails: (.launchDetails | fromjson)}' |
       curl -sS -X PUT "$JO/api/snapshots/$1" -H "Content-Type: application/json" -d @- | jq .
   }

   # The JSON body of a demo job. Usage: mon_job <name> <endpoint>; uses $START.
   mon_job() {
     cat <<EOF
   {
     "name": "$1",
     "description": "lesson 8 monitoring demo load",
     "concurrencyMode": "Concurrent",
     "schedule": { "scheduleType": "Recurring", "startAt": "$START", "repeatStepSize": 1, "repeatStepUnit": "Minute" },
     "launchDetails": { "endpoint": "$2", "httpMethod": "GET" }
   }
   EOF
   }
   ```
   ✅ Check: `curl -s -o /dev/null -w '%{http_code}\n' "$JM/openapi/v1.json"` prints `200`.
2. **Create the three jobs**, starting ≈ 3 minutes ahead (`create_job` reads the body through process substitution, so no temp file is written; the output goes to the terminal only, as this lesson's evidence is screenshots):
   ```bash
   export START="$(at_plus 3)"; echo "start at $START"

   create_job <(mon_job mon-ok   https://httpbin.org/status/200) /dev/null; export MON_OK="$JOB_ID"
   create_job <(mon_job mon-fail https://httpbin.org/status/500) /dev/null; export MON_FAIL="$JOB_ID"
   create_job <(mon_job mon-slow https://httpbin.org/delay/8)    /dev/null; export MON_SLOW="$JOB_ID"

   printf '%s\n' "$MON_OK" "$MON_FAIL" "$MON_SLOW" > "$HOME/lesson8-mon-jobs.txt"    # the ids, for step 9
   for J in "$MON_OK" "$MON_FAIL" "$MON_SLOW"; do curl -sS "$JO/api/snapshots/$J" | jq -c '{jobId, status, nextRunAt}'; done
   ```
   Each call prints `HTTP 201`; the three snapshots are `Active` with `nextRunAt` = `$START`. (In a new terminal, restore the ids with `{ read -r MON_OK; read -r MON_FAIL; read -r MON_SLOW; } < "$HOME/lesson8-mon-jobs.txt"`.)
3. **Watch the Runner** after `$START`: *ca-runner → Monitoring → Log stream → Console*. Every minute three 5003 lines: `Run completed … status=Succeeded http=200 duration=<~100–500>ms`, `… status=Failed http=500 …` and `… status=Succeeded http=200 duration=<~8000>ms`.
4. **Wait 5–10 minutes**, then *appi-jobscheduler-eus → Monitoring → Metrics*:
   - **Metric Namespace** = `azure.applicationinsights` (under *Custom*; if your Portal shows a namespace `JobScheduler.Runner` instead, take that one). The **Metric** list shows the four `runner.*` metrics: `runner.tasks.processed`, `runner.tasks.failed`, `runner.tasks.long_running`, `runner.task.duration`.
   - Plot `runner.tasks.processed` with **Aggregation** = `Sum`; *Add metric* → `runner.tasks.failed`, `Sum`; *Add metric* → `runner.tasks.long_running`, `Sum`. Time range **Last hour**, **Time granularity** = `5 minutes`.
   - 📸 Screenshot, **once there is data** (lines above zero): the chart with the resource name and the three metrics in the legend → `05_custom_metrics_explorer.png`.
5. *Optional cross-check* (no evidence file): *appi-jobscheduler-eus → Monitoring → Logs*, KQL mode:
   ```kusto
   customMetrics
   | where name startswith "runner."
   | summarize total = sum(valueSum) by name, bin(timestamp, 1h)
   | order by timestamp desc, name asc
   ```

✅ Check: per minute, processed ≈ **3**, failed ≈ **1**, long_running ≈ **1** (at 5-minute grain ≈ 15 / 5 / 5; single 1-minute points can jump between 0 and 6 because the exporter sends on its own timer). Read-only CLI check:
```bash
APPI_ID=$(az resource show -g "$RG" -n "$APPI" --resource-type Microsoft.Insights/components --query id -o tsv)
az monitor metrics list --resource "$APPI_ID" --namespace azure.applicationinsights \
  --metric runner.tasks.processed runner.tasks.failed runner.tasks.long_running \
  --aggregation Total --interval PT5M --offset 1h -o table
```
Keep the jobs running until step 8 is done.

### 5. Action group

1. *Monitor → Alerts → Action groups → + Create*.
2. *Basics*: *Project details*: **Subscription** = yours · **Resource group** = `rg-jobscheduler-repl-eus` · **Region** = `Global` (default). *Instance details*: **Action group name** = `ag-jobscheduler-oncall` · **Display name** = `js-oncall`. *Why:* the display name (max 12 characters) is what the e-mail and SMS show; one action group serves all 8 rules.
3. *Notifications* tab: **Notification type** = `Email/SMS message/Push/Voice` → in the pane tick **Email** = your e-mail address → **Enable the common alert schema** = **Yes** → *OK*; **Name** = `email-me`. *Why:* e-mail is the simplest channel with no infrastructure; the common alert schema gives every rule the same e-mail layout, including the rule's **Description** (the operational hint).
4. *Actions* tab: nothing. *Tags*: `project=job-scheduler`, `lesson=8-monitoring`. *Review + create → Create*.
5. **Verify the e-mail address.** New receivers get a **one-time passcode** e-mail: enter it within **30 minutes** (open the action group → the e-mail receiver → enter the code; *Resend* if it expired). An unverified receiver gets neither alerts nor test e-mails. Addresses already verified in your tenant get a plain "added to action group" e-mail instead.
6. **Test it**: *Action groups* → select `ag-jobscheduler-oncall` → *Test* (top bar) → **Select sample type** = `Metric alert - Static threshold` → tick `email-me` → *Test*. Wait for **Success**; an e-mail with "Test" in the subject arrives (sender `azure-noreply@microsoft.com`; check spam).
7. 📸 Screenshot: the action group page showing `ag-jobscheduler-oncall` and, under *Notifications*, `email-me` with type *Email* → `04_action_group_email.png`.

✅ Check: the test status is *Success* and the test e-mail is in your inbox. Read-only CLI check:
```bash
az monitor action-group show -g "$RG" -n ag-jobscheduler-oncall \
  --query "{short:groupShortName, enabled:enabled, emails:emailReceivers[].{name:name, commonSchema:useCommonAlertSchema, status:status}}" -o json
```
prints `js-oncall`, `true`, and `email-me` with `commonSchema: true`, `status: Enabled`.

### 6. Alert rules

Create the 8 rules of [Reference 4](#4-alert-rules). Rules 6 and 7 can only be created **after** step 4 shows data: a custom metric is not offered as a signal until it has been emitted. **A metric rule cannot be renamed** after creation; type the names carefully.

**Common recipe for the metric rules (6a–6g)**:
1. Open the **scope resource** → *Monitoring → Alerts* → *+ Create → Alert rule*. The scope is preset to that resource.
2. *Condition* tab: **Signal name** = the rule's signal (pick it from the list or *See all signals* → search) → *Alert logic*: **Threshold** = `Static` · **Aggregation type** · **Operator** · **Threshold value**. For the three Service Bus rules also *Split by dimensions*: **Dimension name** = `EntityName` · **Operator** = `=` · **Dimension values** = `job-execution` (if it is not listed, *Add custom value*) · **Include all future values** = off. *When to evaluate*: **Check every** · **Lookback period**. The *Preview* chart shows recent values against the threshold line.
3. *Actions* tab: **Select action groups** → tick `ag-jobscheduler-oncall` → *Select*.
4. *Details* tab: *Project details*: **Resource group** = `rg-jobscheduler-repl-eus` · *Alert rule details*: **Severity** · **Alert rule name** · **Alert rule description** = the rule's hint (copy it from the code block; keep it verbatim) · *Advanced options*: **Enable upon creation** = ✔ · **Automatically resolve alerts** = ✔. *Why:* auto-resolve makes the alert stateful: it fires once, then resolves (and e-mails "Resolved") when the condition is no longer met, instead of e-mailing on every evaluation.
5. *Tags*: `project=job-scheduler`, `lesson=8-monitoring`. *Review + create → Create*.

*Aggregation type* `Total` is the sum over the lookback period (Learn and some Portal versions call it `Sum`).

**6a. `alert-runner-cpu`** — scope `ca-runner`.
- *Condition*: **Signal name** = `CPU Usage Percentage (Preview)` · **Aggregation type** = `Average` · **Operator** = `Greater than or equal to` · **Threshold value** = `70` · **Check every** = `1 minute` · **Lookback period** = `5 minutes`.
- **Fallback:** if `CPU Usage Percentage (Preview)` is not in the list, use **Signal name** = `CPU Usage` (`UsageNanoCores`) with `Average`, `Greater than or equal to`, **Threshold value** = `350000000` (70 % of 0.5 vCPU in nanocores). Name, description and everything else stay the same.
- *Details*: **Severity** = `2 - Warning` · **Alert rule name** = `alert-runner-cpu` · **Description**:
  ```text
  Check first: Replica Count of ca-runner - if it is at max (3), KEDA cannot scale further; then the job-execution backlog and Runner:MaxConcurrentCalls; then the log stream for a hot loop or exception storm.
  ```
- 📸 Screenshots, **before** *Create* (or later from *Alert rules → alert-runner-cpu → Edit*):
  - the *Condition* tab with the signal, the threshold, *Check every* 1 minute and *Lookback period* 5 minutes → `02_alert_cpu_condition.png`;
  - the *Actions* tab with `ag-jobscheduler-oncall` and the *Details* tab with severity 2 and the description (two screenshots side by side in one image) → `03_alert_cpu_actions_details.png`.

**6b. `alert-runner-memory`** — scope `ca-runner`.
- *Condition*: **Signal name** = `Memory Percentage (Preview)` · `Average` · `Greater than or equal to` · `80` · **Check every** = `1 minute` · **Lookback period** = `5 minutes`.
- *Details*: **Severity** = `2 - Warning` · **Alert rule name** = `alert-runner-memory` · **Description**:
  ```text
  Check first: Memory Working Set trend (steady climb = leak, steps = load); Total Replica Restart Count (OOM kills); unusually large responses from job endpoints.
  ```

**6c. `alert-runner-executions-spike`** — scope `sb-jobscheduler-<suffix>-eus`.
- *Condition*: **Signal name** = `Completed Messages` · **Aggregation type** = `Total` · dimension `EntityName` = `job-execution` · **Operator** = `Greater than` · **Threshold value** = `300` · **Check every** = `1 minute` · **Lookback period** = `5 minutes`.
- *Details*: **Severity** = `3 - Informational` · **Alert rule name** = `alert-runner-executions-spike` · **Description**:
  ```text
  Check first: which jobs are firing (KQL: 5001 lines by job); a burst of schedules at the top of the hour; a redelivery loop (Abandoned messages on job-execution).
  ```

**6d. `alert-runner-backlog`** — scope `sb-jobscheduler-<suffix>-eus`.
- *Condition*: **Signal name** = `Count of active messages in a Queue/Topic.` · `Average` · dimension `EntityName` = `job-execution` · `Greater than` · `100` · **Check every** = `1 minute` · **Lookback period** = `5 minutes`.
- *Details*: **Severity** = `2 - Warning` · **Alert rule name** = `alert-runner-backlog` · **Description**:
  ```text
  Check first: Replica Count at max and CPU of ca-runner; run duration p95 (slow endpoints hold concurrency slots); the KEDA scale rule status in the revision's system logs.
  ```

**6e. `alert-runner-dead-letters`** — scope `sb-jobscheduler-<suffix>-eus`.
- *Condition*: **Signal name** = `Count of dead-lettered messages in a Queue/Topic.` · `Maximum` · dimension `EntityName` = `job-execution` · `Greater than` · `0` · **Check every** = `5 minutes` · **Lookback period** = `5 minutes`.
- *Details*: **Severity** = `2 - Warning` · **Alert rule name** = `alert-runner-dead-letters` · **Description**:
  ```text
  Check first: peek the job-execution DLQ in Service Bus Explorer. DeadLetterReason=MaxDeliveryCountExceeded -> Runner keeps abandoning (bad body, or RunStarted publish to job-status failing: look for 401/403). TTLExpiredException -> Runner was down or backlog older than 6 min.
  ```

**6f. `alert-runner-failed-tasks`** — scope `appi-jobscheduler-eus` (the 90–100 band alert).
- *Condition*: **Signal name** = `runner.tasks.failed` (*See all signals* → signal type *Metrics*, namespace `azure.applicationinsights`) · **Aggregation type** = `Total` · **Operator** = `Greater than or equal to` · **Threshold value** = `3` · **Check every** = `1 minute` · **Lookback period** = `5 minutes`.
- *Details*: **Severity** = `1 - Error` · **Alert rule name** = `alert-runner-failed-tasks` · **Description**:
  ```text
  Check first: KQL "failed runs by job and HTTP code" on log-jobscheduler-eus. One job/endpoint -> the target is down (owner's issue). Many jobs -> Runner egress/DNS problem or deadline time-outs (check duration).
  ```
- 📸 Screenshot, **before** *Create*: the *Review + create* tab, which shows on one page the condition (`runner.tasks.failed`, Total ≥ 3, every 1 minute over 5 minutes), the action group, the severity and the description (or, after creation, the rule's own page) → `07_alert_failed_tasks.png`.
- *Why it fires in the demo:* `mon-fail` fails once a minute, so a 5-minute window holds ≈ 5 failures ≥ 3.

**6g. `alert-runner-long-running`** — scope `appi-jobscheduler-eus`.
- *Condition*: **Signal name** = `runner.tasks.long_running` · `Total` · `Greater than or equal to` · `1` · **Check every** = `5 minutes` · **Lookback period** = `15 minutes`.
- *Details*: **Severity** = `3 - Informational` · **Alert rule name** = `alert-runner-long-running` · **Description**:
  ```text
  Check first: KQL top slow runs by job (duration from 5003 lines); latency of those target endpoints; runs close to the 5 min run lease will time out.
  ```

**6h. `alert-runner-duration-p95`** (log search) — scope `log-jobscheduler-eus`.
1. *log-jobscheduler-eus → Monitoring → Alerts* → *+ Create → Alert rule*.
2. *Condition* tab: **Signal name** = `Custom log search` → in the *Logs* pane paste this query (base + p95, as **one** block) → *Run* → *Continue Editing Alert*:
   ```kusto
   let RunnerRuns = ContainerAppConsoleLogs_CL
   | where ContainerAppName_s == "ca-runner" and Log_s has "Run completed"
   | extend Status = extract(@"status=(\w+)", 1, Log_s),
            Http = extract(@"http=(\d*)", 1, Log_s),
            DurationMs = toint(extract(@"duration=(\d+)ms", 1, Log_s));
   RunnerRuns
   | summarize p95DurationMs = percentile(DurationMs, 95), runs = count()
   | where runs >= 5
   ```
   *Why no time filter:* the rule runs the query over its own window (the aggregation granularity, 15 min). `runs >= 5` drops windows with too few runs for a meaningful p95: no row, no alert.
3. *Measurement*: **Measure** = `p95DurationMs` (if the Portal preselected *Table rows*, change it) · **Aggregation type** = `Maximum` · **Aggregation granularity** = `15 minutes`. *Split by dimensions*: none.
4. *Alert logic*: **Threshold** = `Static` · **Operator** = `Greater than` · **Threshold value** = `30000` · **Frequency of evaluation** = `5 minutes`. *Advanced options*: **Number of violations** = `1` out of `1` evaluation period (default). *Why:* the query returns at most one row per window; the alert fires when that row's p95 is above 30 s (≥ 1 row over the threshold).
5. *Actions* tab: `ag-jobscheduler-oncall` as in the common recipe.
6. *Details* tab: **Resource group** = `rg-jobscheduler-repl-eus` · **Severity** = `3 - Informational` · **Alert rule name** = `alert-runner-duration-p95` · **Description**:
   ```text
   Check first: which jobs dominate the tail (KQL top slow runs); whether Runner CPU or backlog is also high (Runner-side) or only a few endpoints are slow (target-side).
   ```
   **Region** = `East US` · *Identity* = **None** (the rule queries with your permissions as its last editor; a system-assigned identity would first need the *Reader* role on the workspace) · *Advanced options*: **Enable upon creation** = ✔, **Automatically resolve alerts** = ✔ (default).
7. *Tags* as before. *Review + create → Create*.
- It does **not** fire in the demo (the slowest run is ≈ 8 s); it is configured, not exercised.

**When all 8 exist:** *Monitor → Alerts → Alert rules*, filter **Resource group** = `rg-jobscheduler-repl-eus` (and type `alert-runner` in the search box to hide the smart-detection rule). 📸 Screenshot: the list with the 8 `alert-runner-*` rules and the *Severity* column → `10_alert_rules_list.png`.

✅ Check: the list shows exactly 8 `alert-runner-*` rules, all *Enabled*, with severities 2, 2, 3, 2, 2, 1, 3, 3 for rules 1–8. Read-only CLI check:
```bash
az monitor metrics alert list -g "$RG" --query "[].{name:name, sev:severity, every:evaluationFrequency, window:windowSize, autoResolve:autoMitigate, enabled:enabled}" -o table
az resource list -g "$RG" --resource-type Microsoft.Insights/scheduledQueryRules --query "[].name" -o tsv
```
the first lists the 7 metric rules (`PT1M`/`PT5M`, `PT5M`/`PT5M` for dead letters, `PT5M`/`PT15M` for long-running; `autoResolve` `True`); the second prints `alert-runner-duration-p95`.

### 7. Dashboard

The dashboard is a classic **Azure Portal shared dashboard** (the *Dashboard* hub), not *Dashboards with Grafana*: in every pin menu choose *Pin to dashboard* / *Pin to Azure dashboard*, never *Pin to Grafana*.

**7.1 Create it.** Portal menu (☰) → *Dashboard* → *+ Create* → *Custom* (older Portal: *+ New dashboard → Blank dashboard*) → click the name and type `dash-jobscheduler-runner` → *Save*. It is private until you publish it in 7.5.

**7.2 Pin the 12 tiles.** For each tile, build the chart or query, give it the title from the table, then pin it:
- **From Metrics** (*resource → Monitoring → Metrics*): click the chart title (pencil) and type the tile title, set the chart type and the *time picker* (time range, **Time granularity**), then in the chart's upper-right corner *Save to dashboard → Pin to dashboard* → *Existing* → `dash-jobscheduler-runner` → *Pin*. Use *+ New chart* (or change the metric) for the next tile.
- **From Logs** (*log-jobscheduler-eus → Logs*, **KQL mode**): paste the query, *Run*, check that the result renders as a time chart, then *Save → Pin to Azure dashboard* (older Logs UI: *Pin to → Azure dashboard*) → *Existing* → `dash-jobscheduler-runner` → *Pin*.

| # | Title | Open | Build | Time range / granularity |
|---|---|---|---|---|
| 1 | `CPU %` | `ca-runner` → Metrics | `CPU Usage Percentage (Preview)` **Avg**, *Add metric* → same metric **Max**; *Line chart* (fallback: `CPU Usage` Avg + Max) | Last 4 hours / Automatic |
| 2 | `Memory %` | `ca-runner` → Metrics | `Memory Percentage (Preview)` **Avg** + **Max**; *Line chart* | Last 4 hours / Automatic |
| 3 | `Replicas` | `ca-runner` → Metrics | `Replica Count` **Max**; *Line chart* | Last 4 hours / Automatic |
| 4 | `Executions (Requests Count)` | `sb-jobscheduler-<suffix>-eus` → Metrics | `Completed Messages` **Sum**; *Add filter* `EntityName` `=` `job-execution`; *Bar chart* | Last 4 hours / **1 minute** |
| 5 | `job-execution backlog` | `sb-jobscheduler-<suffix>-eus` → Metrics | `Count of active messages in a Queue/Topic.` **Avg**, *Add metric* → `Count of scheduled messages in a Queue/Topic.` **Avg**; *Add filter* `EntityName` `=` `job-execution`; *Line chart* | Last 4 hours / Automatic |
| 6 | `Dead-lettered (job-execution)` | `sb-jobscheduler-<suffix>-eus` → Metrics | `Count of dead-lettered messages in a Queue/Topic.` **Max**; *Add filter* `EntityName` `=` `job-execution`; *Line chart* | Last 4 hours / Automatic |
| 7 | `TasksProcessedPerHour` | `appi-jobscheduler-eus` → Metrics, namespace `azure.applicationinsights` | `runner.tasks.processed` **Sum**; *Bar chart* | **Last 24 hours / 1 hour** |
| 8 | `FailedTasksCount` | `appi-jobscheduler-eus` → Metrics | `runner.tasks.failed` **Sum**; *Bar chart* | Last 4 hours / **5 minutes** |
| 9 | `LongRunningTasksCount` | `appi-jobscheduler-eus` → Metrics | `runner.tasks.long_running` **Sum**; *Bar chart* | Last 4 hours / **5 minutes** |
| 10 | `Task duration avg / max (ms)` | `appi-jobscheduler-eus` → Metrics | `runner.task.duration` **Avg**, *Add metric* → same metric **Max**; *Line chart* | Last 4 hours / Automatic |
| 11 | `Task duration p50 / p95 / p99 (ms)` | `log-jobscheduler-eus` → Logs | query **A** below | set in query (4 h, 5 min bins) |
| 12 | `Failure rate %` | `log-jobscheduler-eus` → Logs | query **B** below | set in query (4 h, 15 min bins) |

Query **A** (tile 11, duration percentiles):
```kusto
let RunnerRuns = ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-runner" and Log_s has "Run completed"
| extend Status = extract(@"status=(\w+)", 1, Log_s),
         Http = extract(@"http=(\d*)", 1, Log_s),
         DurationMs = toint(extract(@"duration=(\d+)ms", 1, Log_s));
RunnerRuns
| where TimeGenerated > ago(4h)
| summarize p50 = percentile(DurationMs, 50), p95 = percentile(DurationMs, 95), p99 = percentile(DurationMs, 99) by bin(TimeGenerated, 5m)
| render timechart
```

Query **B** (tile 12, failure rate):
```kusto
let RunnerRuns = ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-runner" and Log_s has "Run completed"
| extend Status = extract(@"status=(\w+)", 1, Log_s),
         Http = extract(@"http=(\d*)", 1, Log_s),
         DurationMs = toint(extract(@"duration=(\d+)ms", 1, Log_s));
RunnerRuns
| where TimeGenerated > ago(4h)
| summarize total = count(), failed = countif(Status == "Failed") by bin(TimeGenerated, 15m)
| extend failureRatePct = round(100.0 * failed / total, 1)
| project TimeGenerated, failureRatePct
| render timechart
```

*Why these sources:* the Runner has no ingress, so Requests Count comes from `Completed Messages` of its queue and Request Time from `runner.task.duration` plus the KQL percentiles ([Reference 3](#3-signals)). Expect p50 ≈ a few hundred ms and p95/p99 ≈ 8,000 ms (one run in three is the 8 s job), and a failure rate ≈ 33 %.

**7.3 Titles and per-tile time.** Open the dashboard → *Edit*. For any tile whose title is not exactly the one in the table: tile context menu (…) → *Configure tile settings* → **Title** → *Apply*. On the dashboard header set the time filter to **Past 4 hours** and **Auto refresh** to **Every 5 minutes**. Metric tiles follow the dashboard's time (with automatic granularity) unless they override it, so for tiles **4, 7, 8, 9**: context menu → *Configure tile settings* → tick **Override the dashboard time settings at the tile level** → tile 4: *Past 4 hours*, granularity **1 minute**; tile 7: **Past 24 hours**, granularity **1 hour**; tiles 8 and 9: *Past 4 hours*, granularity **5 minutes** → *Apply*.

**7.4 Arrange in two rows.** Still in *Edit*, drag the tiles (resize them from the context menu or the corner handle so six fit across, e.g. 4×3; a wrapped row is acceptable as long as the order holds):
- **Row 1 — Runtime (built-in):** tiles 1–6: `CPU %`, `Memory %`, `Replicas`, `Executions (Requests Count)`, `job-execution backlog`, `Dead-lettered (job-execution)`.
- **Row 2 — Tasks (custom):** tiles 7–12: `TasksProcessedPerHour`, `FailedTasksCount`, `LongRunningTasksCount`, `Task duration avg / max (ms)`, `Task duration p50 / p95 / p99 (ms)`, `Failure rate %`.

*Save*.

**7.5 Publish.** *Share* → *Sharing + access control* → clear **Publish to the 'dashboards' resource group** → **Subscription** = yours · **Resource group** = `rg-jobscheduler-repl-eus` · **Location** = `East US` → *Tags*: `project=job-scheduler`, `lesson=8-monitoring` → *Publish*. *Why:* a published dashboard is an Azure resource in the stack's resource group, so it is tagged, findable, and deleted with the group. No extra access needs to be granted.

**7.6 Screenshots**, once **≥ 70 minutes** of load have accumulated and a full clock hour is covered (see step 4):
- 📸 row 1 with data, **plus** the Request Time tiles 10 and 11 of row 2 (`Task duration …`), in one image (zoom the browser out to fit, or stack two crops in one PNG) → `01_dashboard_builtin.png`;
- 📸 row 2 with `TasksProcessedPerHour` showing a **full hourly bar** (≈ 180), `FailedTasksCount` and `LongRunningTasksCount` with data → `06_dashboard_custom.png`;
- 📸 the whole dashboard, both rows, with its name → `11_dashboard_full.png`.

✅ Check: all 12 tiles show data (tile 6 shows a flat 0, which is the correct value) and carry the exact titles; the dashboard is listed under *Dashboard → Browse all dashboards* with *Type* = *Shared dashboard*. Read-only CLI check:
```bash
az resource list -g "$RG" --resource-type Microsoft.Portal/dashboards --query "[].{name:name, title:tags.\"hidden-title\", location:location, lesson:tags.lesson}" -o table
```
prints one dashboard titled `dash-jobscheduler-runner` in `eastus` with lesson `8-monitoring`.

### 8. Prove the alerts fire

With the jobs running, rules 6 and 7 fire within ≈ 5–15 minutes of their creation (step 6), so you can do this step while you wait for the 70 minutes of step 7.

1. *Monitor → Alerts* (the fired-alerts list), filter **Resource group** = `rg-jobscheduler-repl-eus`, time range *Past 24 hours*. Expect `alert-runner-failed-tasks` (**Sev1**) and `alert-runner-long-running` (**Sev3**) with *Monitor condition* = `Fired`.
   - 📸 the list with `alert-runner-failed-tasks` fired, severity *Sev1* visible → `08_alert_failed_tasks_fired.png`;
   - 📸 the same list (or the alert's detail page) with `alert-runner-long-running` fired → `15_alert_long_running_fired.png`.
2. **The e-mail.** In your inbox: subject like `Fired:Sev1 Azure Monitor Alert alert-runner-failed-tasks on appi-jobscheduler-eus …` from `azure-noreply@microsoft.com`. Open it: the body shows the rule name, severity, the affected resource and the **Description** (`Check first: KQL "failed runs by job and HTTP code" …`). 📸 the opened e-mail with the description visible → `09_email_failed_tasks.png`.
3. *Optional* (no evidence file): to see a built-in-metric alert fire, open *Alert rules → alert-runner-cpu → Edit* → *Condition* → **Threshold value** = `1` → *Save*; within ≈ 5 minutes it fires and e-mails. Then **restore `70`** and *Save*. The fallback rule (`UsageNanoCores`) uses `1` the same way and is restored to `350000000`.

✅ Check: both alerts are listed as *Fired* and the e-mail arrived with the hint. **After step 9** (jobs stopped), within ≈ 5–30 minutes both alerts change to *Monitor condition* = `Resolved` and you get a "Resolved" e-mail for each (rule 6 needs its 5-minute window to be clean, rule 7 its 15-minute window, plus a few evaluations). If you did the optional CPU test, `alert-runner-cpu` shows threshold `70` again under *Alert rules*.

### 9. Stop the demo jobs

A recurring job keeps firing every minute until its Orchestrator snapshot is `Inactive` ([lesson 6 runbook §3](../../../06_application_scaling/04-demo.md#3-clean-up-of-demo-jobs)). Collect the step 7 screenshots first. With the helpers of step 4 in the shell:

```bash
# Restore the ids if this is a new terminal (re-paste the helpers and JM/JO too)
{ read -r MON_OK; read -r MON_FAIL; read -r MON_SLOW; } < "$HOME/lesson8-mon-jobs.txt"

for J in "$MON_OK" "$MON_FAIL" "$MON_SLOW"; do stop_job "$J"; done          # each prints {"result":"Updated"}
for J in "$MON_OK" "$MON_FAIL" "$MON_SLOW"; do curl -sS "$JO/api/snapshots/$J" | jq -c '{jobId, status, version}'; done
```

(Alternative without the API: the SQL `UPDATE dbo.JobScheduleSnapshot SET Status = N'Inactive' …` of runbook §3 *Option B*, on the shard of each job.) The jobs in `job-details` stay `Active`; that is harmless. Afterwards `rm "$HOME/lesson8-mon-jobs.txt"`.

✅ Check: all three snapshots print `"status":"Inactive"` with `version` 2; after 1–2 minutes the Runner's log stream shows no new `Run completed` lines and `runner.tasks.processed` drops to 0 in Metrics. Then wait for the alerts to resolve (step 8 check).

### 10. Teardown

**First, the scoreboard checklist.** The evidence folder is the only thing that survives. Open each file in `08_logging_and_monitoring/evidence/` and tick it only if it shows what the *Must be visible* column of [Reference 7](#7-evidence) says:

- [ ] **S1** `01_dashboard_builtin.png`: `dash-jobscheduler-runner` row 1 with data (`CPU %`, `Memory %`, `Executions (Requests Count)`) and the Request Time tiles 10/11 (`Task duration …`)
- [ ] **S2** `02_alert_cpu_condition.png`: `alert-runner-cpu` *Condition* with the signal, the threshold, *Check every* 1 min, *Lookback period* 5 min
- [ ] **S3** `03_alert_cpu_actions_details.png`: the same rule's *Actions* (`ag-jobscheduler-oncall`) and *Details* (severity 2, Description = hint)
- [ ] **S4** `04_action_group_email.png`: `ag-jobscheduler-oncall` with the e-mail receiver `email-me`
- [ ] **S5** `05_custom_metrics_explorer.png`: App Insights *Metrics* with `runner.tasks.processed`, `runner.tasks.failed`, `runner.tasks.long_running` plotted with data
- [ ] **S6** `06_dashboard_custom.png`: row 2 with `TasksProcessedPerHour` (full hourly bar), `FailedTasksCount`, `LongRunningTasksCount` with data
- [ ] **S7** `07_alert_failed_tasks.png`: `alert-runner-failed-tasks` with `runner.tasks.failed` Total ≥ 3, 5 min / 1 min, Sev 1, the action group and the Description
- [ ] **S8** `08_alert_failed_tasks_fired.png`: *Monitor → Alerts* with `alert-runner-failed-tasks` fired (Sev 1)
- [ ] **S9** `09_email_failed_tasks.png`: the received e-mail with the description (hint) visible

Also check that the six supporting files `10_…` to `15_…` exist (`ls "$EV"` lists 15 PNG files). A missing or unclear screenshot can only be retaken **now**.

1. **Everything** (normal case): *Resource groups → `rg-jobscheduler-repl-eus` → Delete resource group* → type the name → *Delete*. This removes the SQL stack, the Container Apps stack **and** everything of this guide: App Insights, the role assignment, the action group, the 8 alert rules, the smart-detection leftovers and the published dashboard.
2. **Or only what this guide created** (you keep the rest for another session): in the group's resource list filter by tag `lesson` = `8-monitoring` and delete the 8 `alert-runner-*` rules, `ag-jobscheduler-oncall`, the shared dashboard `dash-jobscheduler-runner` and `appi-jobscheduler-eus` (its role assignment goes with it). Also delete the untagged `Failure Anomalies - appi-jobscheduler-eus` rule and `Application Insights Smart Detection` action group if they were created. The `ca-runner` v2 revision keeps a connection string to a deleted resource; the exporter fails silently, but you can create a new revision without the two variables. Do not forget the stack itself still bills ≈ $2.57/h.
3. Verify:
   ```bash
   az group exists -n "$RG"
   az resource list -g "$RG" --tag lesson=8-monitoring --query "[].{name:name, type:type}" -o table
   ```
   ✅ Check: after option 1, `az group exists` prints `false`. After option 2 it prints `true` and the second command lists **no** resources. **Also open *Cost Management → Cost analysis* the next day** (filter by tag `lesson` = `8-monitoring`, and by `4.2-replication`, `4.3-sharding`, `6-app-scaling` for the rebuilt stack) and confirm the daily cost dropped to ~$0. Delete `lesson-8-budget` when you no longer need it.

### 11. Troubleshooting

| Symptom | Fix |
|---|---|
| No custom metrics at all in App Insights *Metrics* | In order: (1) `APPLICATIONINSIGHTS_CONNECTION_STRING` is missing, empty or misspelled on the **active** revision (step 3 check prints the names); (2) the *Monitoring Metrics Publisher* role is not applied yet (wait 5–10 min) or was given to the wrong identity or scope (it must be `id-jobscheduler-apps` on `appi-jobscheduler-eus`); the exporter is then refused with 401/403, which may or may not be printed in the revision's *Log stream* / *Console* (the exporter reports through its own diagnostics, not always through the app log); (3) the image has no metrics code (a `runner` image built before the metrics work: no exporter, no error) or an exporter without an Entra credential (local auth is disabled, so key-only sending is refused): rebuild `runner:v2` from current `main` (step 3); (4) `AZURE_CLIENT_ID` is not the **client id** of `id-jobscheduler-apps`; (5) you are looking at the wrong metric namespace. |
| The metrics are in `customMetrics` (App Insights *Logs*) but not in Metrics explorer | The pre-aggregated copy can lag up to ≈ 10 min behind; wait. Check the namespace: `azure.applicationinsights` under *Custom*, or one named `JobScheduler.Runner`. |
| `runner.tasks.failed` / `runner.tasks.long_running` is not offered as an alert signal | A custom metric is listed only after it has been emitted: run the load first (step 4) and wait until it shows in Metrics explorer. |
| `CPU Usage Percentage (Preview)` (`CpuPercentage`) is not listed | Use the fallback `CPU Usage` (`UsageNanoCores`) with threshold `350000000` (rule 1) and `CPU Usage` Avg + Max on tile 1. |
| No alert e-mail | The e-mail receiver was never verified (one-time passcode within 30 min; open the action group, *Resend*), or the e-mail is in spam (sender `azure-noreply@microsoft.com`), or the rule is disabled, or the rule has no action group, or the threshold, operator, aggregation or window differs from [Reference 4](#4-alert-rules). *Test* on the action group isolates the channel from the rule. |
| An alert stays *Fired* after the jobs stopped | *Automatically resolve alerts* is off on that rule (turn it on via *Edit*), or the window is still full (rule 7 needs 15 clean minutes). You can also close it by hand (*Change state → Closed*). |
| A KQL query returns nothing or `Failed to resolve table` | The environment's log destination decides the table: *Azure Log Analytics* → `ContainerAppConsoleLogs_CL` with `Log_s` / `ContainerAppName_s` (this guide); *Azure Monitor* diagnostic settings → `ContainerAppConsoleLogs` with `Log` / `ContainerAppName`. Logs arrive **2–5 minutes** late; widen the time range. |
| Rule 8 wizard rejects the query or shows no measure | Paste the `let` block **and** the p95 query as one block (step 6h), then *Run* before *Continue Editing Alert*; set **Measure** = `p95DurationMs` (not *Table rows*). |
| The long-running alert never fires; `runner.tasks.long_running` stays 0 | `Runner__LongRunningThreshold` is not set to `00:00:05` on the active revision (default 30 s, and httpbin `/delay` caps at 10 s), or `mon-slow` fails (httpbin down) and its runs are short. |
| Metrics explorer greys out *Add filter* once a chart has two metrics (tile 5) | Set the filter `EntityName = job-execution` **before** adding the second metric. If the Portal still refuses, pin `ActiveMessages` Avg as tile 5 and `ScheduledMessages` Avg as a second chart next to it, both titled `job-execution backlog`, and note it. |
| `TasksProcessedPerHour` shows only partial bars | Hourly bars cover whole clock hours; keep the load running until one full hour (e.g. 15:00–16:00) is over (step 4), and check tile 7's override (*Past 24 hours*, granularity *1 hour*). |
| A pinned tile shows the default title or the wrong time | *Edit* → tile context menu → *Configure tile settings* (title, *Override the dashboard time settings at the tile level*). |
| The dashboard is not in the resource group | It is still private, or it was published to the default `dashboards` group: *Share* → publish again with the checkbox cleared and `rg-jobscheduler-repl-eus` selected. |
| `create_job` prints `HTTP 403`, or `HTTP 400` | 403: your IP is not on the allow-list of `ca-job-manager` (`curl -s https://ifconfig.me`). 400: `startAt` is stale or malformed; recompute `START="$(at_plus 3)"` right before creating. |
| `mon-ok` also fails, or every run is slow | httpbin.org has an outage or rate-limits; check `curl -s -o /dev/null -w '%{http_code}\n' https://httpbin.org/status/200` and retry later. |
