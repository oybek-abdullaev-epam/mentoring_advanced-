# Azure Portal setup guide — Service Bus, managed identity, ACR and Container Apps

This is the **configuration document** for lesson 6 (application scaling, batch and stream processing): task step 2 (messaging infrastructure) and the deployment half of step 3. You build the Service Bus namespace and its four entities, one managed identity, a container registry and three Container Apps **by hand in the Azure Portal**, then verify the deployment, capture the configuration as evidence, and tear everything down. There is no IaC. `az` is used only for `az login`, read-only checks (`show` / `list` / `exists`) and two exceptions: exporting entity settings with `az servicebus … show` (read-only, step 3) and building images with `az acr build` (steps 8 and 13).

It continues the [SQL guide](../azure-sql/README.md): the same resource group, the same SQL server and databases. The behaviour of the apps is fixed by the [spec](../../../06_application_scaling/implementation/spec.md) (§2 deployed shape, §4 entities, §7 configuration) and the [design document](../../../06_application_scaling/03-home-task-solution.md).

> ## ⚠️ COST WARNING
> **This guide adds ≈ $0.07/h idle and up to ≈ $0.30/h under load on top of the ~$2.50/h of the SQL stack** (see [Cost](#5-cost)). Nothing here scales to zero: the Orchestrator and Job Manager run 1 replica each, the Runner at least 1. **Delete what you built in the same session** (step 14). Create the budget alert in step 0 **before** creating any resource.

Contents: [Reference](#reference) · [Step 0](#0-before-you-start) · [1](#1-service-bus-namespace) · [2](#2-entities) · [3](#3-export-the-configuration-as-evidence) · [4](#4-managed-identity) · [5](#5-rbac) · [6](#6-sql-access) · [7](#7-container-registry) · [8](#8-build-images) · [9](#9-log-analytics-and-container-apps-environment) · [10](#10-container-apps) · [11](#11-verify) · [12](#12-local-development) · [13](#13-ship-a-new-image) · [14](#14-teardown) · [15](#15-troubleshooting)

---

## Reference

### 1. Topology

```mermaid
flowchart LR
  subgraph RG["rg-jobscheduler-repl-eus"]
    subgraph ACA["Container Apps environment cae-jobscheduler-eus"]
      JM["ca-job-manager<br/>API + job outbox relay<br/>1 replica"]
      JO["ca-job-orchestrator<br/>API + snapshot consumer + status consumer<br/>+ claim loop and run relay per shard + stuck-run loop<br/>1 replica"]
      RN["ca-runner<br/>worker, 1-3 replicas (KEDA)"]
    end
    SB["sb-jobscheduler-suffix-eus<br/>job-events / orchestrator<br/>job-execution<br/>job-status<br/>job-run-events / notification-manager"]
    SQL[("sql-jobscheduler-suffix-eus<br/>job-details, job-orchestrator (+reporting), job-orchestrator-shard-1")]
    ID["id-jobscheduler-apps<br/>(user-assigned managed identity)"]
    ACR["acrjobschedulersuffix"]
  end
  EXT["https://httpbin.org"]
  JM --> SQL
  JO --> SQL
  JM --> SB
  JO <--> SB
  RN <--> SB
  RN --> EXT
  ID -.- JM
  ID -.- JO
  ID -.- RN
  ACR -.->|"image pull"| ACA
```

`<suffix>` is the same token you chose in the SQL guide (e.g. `oa42`). Use it verbatim in every name.

Message flow in one line: Job Manager relays its job outbox to `job-events` → the Orchestrator's snapshot consumer reads it from `orchestrator`, its claim loop writes the due runs to the shard's run outbox and the run outbox relay schedules the `ExecuteJob` messages into `job-execution` → the Runner executes them and reports `RunStarted` / `RunCompleted` to `job-status` → the Orchestrator's status consumer updates the run; failures go to `job-run-events`, where they wait in `notification-manager` (nobody consumes them in this round).

| Resource | Name | Notes |
|---|---|---|
| Resource group | `rg-jobscheduler-repl-eus` | the same group as the SQL stack; East US; tags `project=job-scheduler`, `lesson=6-app-scaling` on every resource you create here |
| Service Bus namespace | `sb-jobscheduler-<suffix>-eus` | Standard, local (SAS) authentication **disabled** |
| Topic / subscription | `job-events` / `orchestrator` | Job Manager → Orchestrator |
| Queue | `job-execution` | Orchestrator → Runner (scheduled messages) |
| Queue | `job-status` | Runner → Orchestrator |
| Topic / subscription | `job-run-events` / `notification-manager` | failure notifications; peeked only |
| Managed identity | `id-jobscheduler-apps` | user-assigned, one for all three apps |
| Container registry | `acrjobscheduler<suffix>` | Basic, admin user disabled |
| Log Analytics workspace | `log-jobscheduler-eus` | receives the console logs of the apps |
| Container Apps environment | `cae-jobscheduler-eus` | Consumption only |
| Container apps | `ca-job-manager`, `ca-job-orchestrator`, `ca-runner` | 0.5 vCPU / 1 GiB each |

### 2. Service Bus entities

Exactly these values (spec §4). Everything else stays at the Portal default.

| Entity | Type | Lock | Max delivery | Default TTL | Dead-letter on expiry | Duplicate detection | Sessions | Partitioning |
|---|---|---|---|---|---|---|---|---|
| `job-events` | Topic | — | — | 14 days | — | On, 10 min | — | Off |
| `job-events` / `orchestrator` | Subscription (no filter) | 1 min | 10 | 14 days | Yes | — | Off | — |
| `job-execution` | Queue | 30 s | 5 | 6 min | Yes | On, **1 h** | Off | Off |
| `job-status` | Queue | 30 s | 10 | 1 day | Yes | On, 10 min | Off | Off |
| `job-run-events` | Topic | — | — | 7 days | — | On, 10 min | — | Off |
| `job-run-events` / `notification-manager` | Subscription (no filter) | 1 min | 10 | 7 days | Yes | — | Off | — |

> **Duplicate detection, sessions and partitioning can only be set when the entity is created.** A wrong value means deleting and recreating the entity. The windows are what makes a retried send harmless: the relays and the Runner send with a deterministic `MessageId` (spec §5.2), and the broker drops the second copy within the window. `job-execution` uses 1 hour because the claim loop schedules messages up to a minute ahead and a crashed relay may retry the same run much later.

The broker dead-letters a message after the max delivery count and on expiry (that is entity configuration). Nothing reads the dead-letter queues in this round.

### 3. Configuration of the apps

Every key is an environment variable on the container app (spec §7). Connection strings use the same format as [step 9 of the SQL guide](../azure-sql/README.md#9-configure-the-dal): **no `Authentication=` keyword**, the DAL adds the Entra token itself. They contain no secret, so plain (non-secret) variables are fine.

Define `<CS>` = `Server=tcp:sql-jobscheduler-<suffix>-eus.database.windows.net,1433;Database=<db>;Encrypt=True;TrustServerCertificate=False;Connect Timeout=30;` with the database name from the table.

| Variable | `ca-job-manager` | `ca-job-orchestrator` | `ca-runner` |
|---|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | `Development` | `Development` | — |
| `DOTNET_ENVIRONMENT` | — | — | `Development` |
| `AZURE_CLIENT_ID` | client id of `id-jobscheduler-apps` | same | same |
| `Messaging__Enabled` | `true` | `true` | `true` |
| `Messaging__FullyQualifiedNamespace` | `sb-jobscheduler-<suffix>-eus.servicebus.windows.net` | same | same |
| `JobSchedulerDal__JobDetails__ConnectionString` | `<CS>` with `Database=job-details` | — | — |
| `JobSchedulerDal__JobOrchestratorShards__0__ShardId` | — | `0` | — |
| `JobSchedulerDal__JobOrchestratorShards__0__ConnectionString` | — | `<CS>` with `Database=job-orchestrator` | — |
| `JobSchedulerDal__JobOrchestratorShards__0__FirstBucket` | — | `0` | — |
| `JobSchedulerDal__JobOrchestratorShards__0__LastBucket` | — | `31` | — |
| `JobSchedulerDal__JobOrchestratorShards__0__ReportingDatabase` | — | `job-orchestrator-reporting` | — |
| `JobSchedulerDal__JobOrchestratorShards__1__ShardId` | — | `1` | — |
| `JobSchedulerDal__JobOrchestratorShards__1__ConnectionString` | — | `<CS>` with `Database=job-orchestrator-shard-1` | — |
| `JobSchedulerDal__JobOrchestratorShards__1__FirstBucket` | — | `32` | — |
| `JobSchedulerDal__JobOrchestratorShards__1__LastBucket` | — | `63` | — |

- `Development` turns on Swagger/OpenAPI and Debug logs of `JobScheduler.*` for the demo (4001, 4004 and the DAL's shard lines).
- The Runner has **no** DAL keys: it never touches SQL.
- The [monitoring guide](../azure-monitoring/README.md) later adds `APPLICATIONINSIGHTS_CONNECTION_STRING` and `Runner__LongRunningThreshold` to `ca-runner`.
- All other keys keep their defaults (spec §7): `Messaging__MaxConcurrentCalls` 8, `JobOrchestrator__Scheduler__LookAhead` 1 min, `ClaimInterval` 5 s, `Runner__MaxConcurrentCalls` 16, and so on. Override them only if a demo scenario needs it.

### 4. Evidence

You capture it in Azure; the folder is [`06_application_scaling/evidence/`](../../../06_application_scaling/evidence/) (step 0 creates it).

| File | Created in | Shows |
|---|---|---|
| `servicebus-job-events.json`, `servicebus-job-events-orchestrator.json`, `servicebus-job-execution.json`, `servicebus-job-status.json`, `servicebus-job-run-events.json`, `servicebus-job-run-events-notification-manager.json` | step 3 | the exported settings of the 6 entities (lock, delivery count, TTL, duplicate detection, …) |
| `portal_sb_<entity>_properties.png` (6 files) | step 3 | the *Properties* blade of each entity |
| `portal_sb_namespace.png` | step 1 | the namespace: Standard, local authentication disabled |
| `portal_sb_roles.png` | step 5 | role assignments on the namespace |
| `grant-app-identity-<UTC timestamp>.txt` | step 6 | the managed identity and its roles in each of the 3 databases |
| `portal_acr_repositories.png` | step 8 | the three images in the registry |
| `portal_container_apps.png` | step 10 | the three apps, their replicas and revisions |
| `portal_runner_scale_rule.png` | step 10c | the KEDA rule of `ca-runner` |
| `portal_log_stream_<app>.png` (3 files) | step 11 | startup in each app's log stream |
| `openapi-job-manager.txt` | step 11 | `GET /openapi/v1.json` returned 200 |
| `kql-orchestrator-startup.txt` | step 11 | the Orchestrator console log for the first minutes, with no 4203 |

### 5. Cost

Prices from the Azure Retail Prices API (checked 2026-12-11, USD, eastus):

| Meter | Price |
|---|---|
| Service Bus Standard base unit | **$0.0134/h** ($10/month); operations are negligible at demo volumes |
| Container Registry Basic | **$0.1666/day** ≈ $0.0069/h |
| Container Apps Consumption: vCPU active / idle | **$0.000024** / **$0.000003** per second ($0.0864 / $0.0108 per hour) |
| Container Apps Consumption: memory active / idle | **$0.000003** per GiB-second either way ($0.0108 per GiB-hour) |
| Log Analytics | pay-as-you-go per GB ingested; a demo's console logs are a few MB |

One replica of 0.5 vCPU / 1 GiB costs 0.5 × 0.0108 + 0.0108 ≈ **$0.016/h idle** and 0.5 × 0.0864 + 0.0108 ≈ **$0.054/h** while busy. The monthly free grant of the Consumption plan is not counted.

| Item | $/h |
|---|---|
| Service Bus Standard + ACR Basic | 0.020 |
| 3 apps, idle | 0.049 |
| **Idle total** | **≈ $0.07/h** |
| Service Bus + ACR + 3 apps busy + 2 extra Runner replicas busy | 0.290 |
| **Worst case** | **≈ $0.30/h** |
| SQL stack from the [SQL guide](../azure-sql/README.md#5-cost) | ≈ 2.50 |

The SQL stack dominates the bill. Delete it with the rest.

---

## Step-by-step

Every step: **Portal path** → **field = value** → *why*, then a **✅ Check**. Screenshots and exported files go to `06_application_scaling/evidence/`. Portal labels shift slightly between releases; if a label differs, pick the closest one and keep the **values**. Put the tags `project=job-scheduler` and `lesson=6-app-scaling` on every resource you create (the *Tags* tab of each wizard): step 14 and the cost analysis use them to find leftovers.

### 0. Before you start

1. **Define the shell variables** (re-define them in every new terminal; edit `SUFFIX`):
   ```bash
   export SUFFIX="oa42"
   export RG="rg-jobscheduler-repl-eus"
   export EUS_FQDN="sql-jobscheduler-${SUFFIX}-eus.database.windows.net"
   export SB_NS="sb-jobscheduler-${SUFFIX}-eus"
   export SB_FQDN="${SB_NS}.servicebus.windows.net"
   export ACR="acrjobscheduler${SUFFIX}"
   echo "$SB_FQDN"
   ```
   ✅ Check: the host name prints with your suffix. The namespace does not exist yet.
2. **The SQL stack exists.** Steps 0–6 and 9 of the [SQL guide](../azure-sql/README.md) are done: the resource group `rg-jobscheduler-repl-eus`, the server, the three databases (+ the named replica), the schema and seed, and the Entra admin = you. You use the same resource group and the same `<suffix>`.
   ✅ Check:
   ```bash
   az login                              # skip if the session is still valid
   az account show --query "{name:name, id:id, user:user.name}" -o table
   az group exists -n rg-jobscheduler-repl-eus
   az sql db list -g rg-jobscheduler-repl-eus -s "sql-jobscheduler-${SUFFIX}-eus" --query "[].name" -o tsv
   ```
   The group exists (`true`) and the list shows `job-details`, `job-orchestrator`, `job-orchestrator-reporting`, `job-orchestrator-shard-1` and `master`.
3. **Budget alert**: *Cost Management + Billing → Cost Management → Budgets → + Add* → scope = your subscription; name `lesson-6-budget`; amount = **20** USD (monthly); alert conditions = **50 %, 90 %, 100 %** of actual cost, recipient = your e-mail. *Why:* the SQL stack alone is ~$2.50/h. If you still have the `lesson-4-2-budget` of the SQL guide, a second one is optional.
   ✅ Check: the budget appears in the *Budgets* list.
4. **Your public IP** for the ingress allow-list of step 10:
   ```bash
   curl -s https://ifconfig.me; echo
   ```
   ✅ Check: prints one IPv4 address. Note it; call it `<your-ip>`. If your IP changes later, update the allow-list (troubleshooting).
5. **Evidence folder** (from `job-scheduler/`):
   ```bash
   cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"
   mkdir -p "../06_application_scaling/evidence"
   ```
   ✅ Check: `ls ../06_application_scaling/evidence` runs without error.

### 1. Service Bus namespace

1. *Service Bus → + Create*.
2. *Basics*: **Resource group** = `rg-jobscheduler-repl-eus` · **Namespace name** = `sb-jobscheduler-<suffix>-eus` · **Location** = `East US` · **Pricing tier** = **Standard**. *Why:* Standard is the cheapest tier with topics, duplicate detection and scheduled messages. Premium (private endpoints, bigger messages) is out of scope.
3. *Networking*: **Public access** (Standard has no private endpoints). *Tags*: `project=job-scheduler`, `lesson=6-app-scaling`. *Review + create → Create*.
4. After it is created: *namespace → Settings → Configuration* (older Portal: *Local Authentication*) → **Local Authentication** = **Disabled** → *Save*. *Why:* SAS keys cannot be used at all, so the only way in is Entra ID, and nothing in the apps needs a key.
5. 📸 Screenshot: the namespace *Overview* (Standard) next to the Configuration blade with local authentication disabled → `portal_sb_namespace.png`.

✅ Check: the namespace is *Active*; the Configuration blade shows **Local Authentication = Disabled**. Read-only CLI check:
```bash
az servicebus namespace show -g "$RG" -n "$SB_NS" --query "{sku:sku.name, location:location, localAuth:disableLocalAuth}" -o table
```
prints `Standard`, `eastus`, `True`.

### 2. Entities

> **Duplicate detection cannot be changed later.** Tick it and set the window in the create dialog, or delete and recreate the entity. Take the values from the table in [Reference 2](#2-service-bus-entities).

Open the namespace → *Entities*. Time fields are entered as **Days / Hours / Minutes / Seconds**. Leave every field not named below at the default (max size 1 GB, batched operations on, auto-delete on idle = never).

**2a. Topic `job-events`:** *Topics → + Topic*.
- **Name** = `job-events` · **Message time to live** = `14` days · **Enable duplicate detection** = ✔, **Duplicate detection window** = `0` days `0` hours `10` minutes `0` seconds · **Enable partitioning** = off. *Create*.
- *Why:* the job outbox relay sends `JobCreated` with `MessageId = JobOutbox.Id`; a retry of the same row within 10 minutes is dropped by the broker.

**2b. Subscription `job-events` / `orchestrator`:** *job-events → Subscriptions → + Subscription*.
- **Name** = `orchestrator` · **Max delivery count** = `10` · **Message lock duration** = `0 days 0 hours 1 minute 0 seconds` · **Message time to live** = `14` days · **Enable dead lettering on message expiration** = ✔ · **Enable sessions** = off · no filter (the Portal creates the default rule that matches every message). *Create*.
- *Why:* one subscription = one reader (the Orchestrator's snapshot consumer). A one-minute lock covers the SQL write with its retries.

**2c. Queue `job-execution`:** *Queues → + Queue*.
- **Name** = `job-execution` · **Max delivery count** = `5` · **Message time to live** = `0` days `0` hours `6` minutes `0` seconds · **Message lock duration** = `0 days 0 hours 0 minutes 30 seconds` · **Enable dead lettering on message expiration** = ✔ · **Enable duplicate detection** = ✔, window = `0` days **`1` hour** `0` minutes `0` seconds · **Enable sessions** = off · **Enable partitioning** = off. *Create*.
- *Why:* a message that nobody picked up within 6 minutes of becoming due is stale; the broker expires it and the stuck-run loop owns the `TimedOut` status. `MessageId = runId` plus a 1 h window makes a re-schedule of the same run harmless.

**2d. Queue `job-status`:** *Queues → + Queue*.
- **Name** = `job-status` · **Max delivery count** = `10` · **Message time to live** = `1` day · **Message lock duration** = `0 days 0 hours 0 minutes 30 seconds` · **Enable dead lettering on message expiration** = ✔ · **Enable duplicate detection** = ✔, window = `0` days `0` hours `10` minutes `0` seconds · **Enable sessions** = off · **Enable partitioning** = off. *Create*.
- *Why:* `MessageId = {runId}:started` / `{runId}:completed`, so a resent status event within 10 minutes is dropped; the status consumer is idempotent anyway.

**2e. Topic `job-run-events`:** *Topics → + Topic*.
- **Name** = `job-run-events` · **Message time to live** = `7` days · **Enable duplicate detection** = ✔, window = `0` days `0` hours `10` minutes `0` seconds · **Enable partitioning** = off. *Create*.

**2f. Subscription `job-run-events` / `notification-manager`:** *job-run-events → Subscriptions → + Subscription*.
- **Name** = `notification-manager` · **Max delivery count** = `10` · **Message lock duration** = `0 days 0 hours 1 minute 0 seconds` · **Message time to live** = `7` days · **Enable dead lettering on message expiration** = ✔ · **Enable sessions** = off · no filter. *Create*.
- *Why:* the Notification Manager is out of scope; the failure messages accumulate here (7 days) and you only peek at them as evidence.

✅ Check: *namespace → Overview* lists **2 queues and 2 topics**; each topic shows its subscription under *Subscriptions*. Read-only CLI check (the full export is step 3):
```bash
az servicebus queue list -g "$RG" --namespace-name "$SB_NS" --query "[].{name:name, dup:requiresDuplicateDetection, maxDelivery:maxDeliveryCount}" -o table
az servicebus topic list -g "$RG" --namespace-name "$SB_NS" --query "[].{name:name, dup:requiresDuplicateDetection}" -o table
```
prints `job-execution` (dup `True`, 5) and `job-status` (`True`, 10); `job-events` and `job-run-events` (`True`).

### 3. Export the configuration as evidence

Task step 2 asks for the configuration of the messaging infrastructure. Export it from the broker itself (read-only commands), from `job-scheduler/`:

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"
EV="../06_application_scaling/evidence"

az servicebus topic show              -g "$RG" --namespace-name "$SB_NS" -n job-events                                      -o json > "$EV/servicebus-job-events.json"
az servicebus topic subscription show -g "$RG" --namespace-name "$SB_NS" --topic-name job-events     -n orchestrator         -o json > "$EV/servicebus-job-events-orchestrator.json"
az servicebus queue show              -g "$RG" --namespace-name "$SB_NS" -n job-execution                                   -o json > "$EV/servicebus-job-execution.json"
az servicebus queue show              -g "$RG" --namespace-name "$SB_NS" -n job-status                                      -o json > "$EV/servicebus-job-status.json"
az servicebus topic show              -g "$RG" --namespace-name "$SB_NS" -n job-run-events                                  -o json > "$EV/servicebus-job-run-events.json"
az servicebus topic subscription show -g "$RG" --namespace-name "$SB_NS" --topic-name job-run-events -n notification-manager -o json > "$EV/servicebus-job-run-events-notification-manager.json"
```

Then compare the key fields with the table of [Reference 2](#2-service-bus-entities):

```bash
az servicebus queue show -g "$RG" --namespace-name "$SB_NS" -n job-execution \
  --query "{lock:lockDuration, maxDelivery:maxDeliveryCount, ttl:defaultMessageTimeToLive, dlqOnExpiry:deadLetteringOnMessageExpiration, dup:requiresDuplicateDetection, dupWindow:duplicateDetectionHistoryTimeWindow, sessions:requiresSession, partitioned:enablePartitioning}" -o table
```
For `job-execution` it prints `PT30S`, `5`, `PT6M`, `True`, `True`, `PT1H`, `False`, `False` (the CLI may show the TTL as `00:06:00` and the window as `01:00:00`). Run the same `--query` on the others to check their rows; subscriptions have no `requiresDuplicateDetection` or `enablePartitioning`.

📸 Screenshots: for each of the 6 entities open its *Overview/Properties* (the blade that lists lock duration, max delivery, TTL, duplicate detection) → `portal_sb_job-events_properties.png`, `portal_sb_job-events-orchestrator_properties.png`, `portal_sb_job-execution_properties.png`, `portal_sb_job-status_properties.png`, `portal_sb_job-run-events_properties.png`, `portal_sb_job-run-events-notification-manager_properties.png`.

✅ Check: `ls ../06_application_scaling/evidence/servicebus-*.json` lists 6 files, none empty, and the values match the table. If one is wrong and it is a creation-time setting (duplicate detection), delete the entity and redo its sub-step of step 2.

### 4. Managed identity

1. *Managed Identities → + Create*.
2. **Resource group** = `rg-jobscheduler-repl-eus` · **Region** = `East US` · **Name** = `id-jobscheduler-apps`. *Tags*: `project=job-scheduler`, `lesson=6-app-scaling`. *Review + create → Create*.
3. Open it → *Overview*: copy the **Client ID** (a GUID). Then define it in the shell:
   ```bash
   export ID_CLIENT_ID="<client id>"
   ```
   *Why:* one identity for the three apps keeps the demo's permissions in one place (SQL user, Service Bus roles, AcrPull). `AZURE_CLIENT_ID` tells `DefaultAzureCredential` which user-assigned identity to use; without it the apps look for a system-assigned one and fail.

✅ Check: the identity exists in the group. Read-only CLI check:
```bash
az identity show -g "$RG" -n id-jobscheduler-apps --query "{name:name, clientId:clientId, principalId:principalId}" -o table
```
prints the name and the two ids; the `clientId` equals `$ID_CLIENT_ID`.

### 5. RBAC

1. *Service Bus namespace → Access control (IAM) → + Add → Add role assignment*.
2. Role = **Azure Service Bus Data Sender** → *Members*: **Assign access to** = `Managed identity` → *+ Select members* → subscription, **Managed identity** = `User-assigned managed identity` → `id-jobscheduler-apps` → *Review + assign*.
3. Repeat with role = **Azure Service Bus Data Receiver**, same member.
4. Repeat once more with role = **Azure Service Bus Data Owner**, **Assign access to** = `User, group, or service principal` → select **yourself**. *Why:* you need it for local runs (step 12) and for Service Bus Explorer in the Portal (peeking at the queues, the dead-letter queues and `notification-manager`). The apps do not get it: Sender plus Receiver is all they use.
5. 📸 Screenshot: *Access control (IAM) → Role assignments* filtered to the three assignments → `portal_sb_roles.png`.

> **RBAC can take 5–10 minutes to apply.** A 401/403 from Service Bus right after this step is normal; wait before debugging.

✅ Check: *Role assignments* lists the identity twice (Sender, Receiver) and you once (Data Owner). Read-only CLI check:
```bash
az role assignment list --scope "$(az servicebus namespace show -g "$RG" -n "$SB_NS" --query id -o tsv)" --query "[].{role:roleDefinitionName, type:principalType, principalId:principalId}" -o table
```

### 6. SQL access

**6a. Networking.** *SQL server `sql-jobscheduler-<suffix>-eus` → Security → Networking → Exceptions* → tick **Allow Azure services and resources to access this server** → *Save*.
*Why:* the Container Apps Consumption plan has no fixed outbound IPs, so a firewall rule per app is not possible. The trade-off: any Azure resource, in any tenant, may now *reach* the server's endpoint. It still cannot log in without an Entra identity that has a user in the database, and TLS plus Entra-only authentication stay on. This is a demo setting; production would use a VNet-integrated environment with a private endpoint. The SQL guide's step 2 had this set to **No**: step 14 sets it back.
✅ Check: the toggle is ticked and saved. Read-only CLI check (the firewall rule `AllowAllWindowsAzureIps` appears, with `0.0.0.0` as start and end):
```bash
az sql server firewall-rule list -g "$RG" -s "sql-jobscheduler-${SUFFIX}-eus" --query "[].{name:name, start:startIpAddress, end:endIpAddress}" -o table
```

**6b. Contained user.** Run [`db/grant-app-identity.sql`](../../db/grant-app-identity.sql) on the primary of **each** of the three databases. It creates a contained database user named like the identity (`CREATE USER … FROM EXTERNAL PROVIDER`) and adds it to `db_datareader` and `db_datawriter`. The script is idempotent. The named replica `job-orchestrator-reporting` inherits the user from `job-orchestrator`, so it is not run there. Run it as the Entra admin of the server (you), from `job-scheduler/`:

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"

{
  for DB in job-details job-orchestrator job-orchestrator-shard-1; do
    echo "### $DB"
    sqlcmd -S "tcp:$EUS_FQDN,1433" -d "$DB" --authentication-method ActiveDirectoryDefault -b -v IdentityName=id-jobscheduler-apps -i "db/grant-app-identity.sql"
  done
} 2>&1 | tee "../06_application_scaling/evidence/grant-app-identity-$(date -u +%Y%m%dT%H%M%SZ).txt"
```

*Why:* a managed identity cannot sign in to a database until a user exists for it; the Entra-only server has no SQL logins. Reader and writer are enough: the apps only run DML through the DAL, and the schema comes from the scripts you ran in the SQL guide. Run the loop a **second time** to see that the script is idempotent (same output, no error).

✅ Check: each database prints 2 rows: `id-jobscheduler-apps` with `db_datareader` and with `db_datawriter`.

### 7. Container registry

1. *Container registries → + Create*.
2. **Resource group** = `rg-jobscheduler-repl-eus` · **Registry name** = `acrjobscheduler<suffix>` · **Location** = `East US` · **Pricing plan** = **Basic**. *Tags* as before. *Review + create → Create*. *Why:* Basic is the cheapest plan and enough for 3 small images; the name is a global DNS name, so it carries the suffix.
3. Open it → *Settings → Properties* (older Portal: *Access keys*): **Admin user** = **Disabled** (it is off by default). *Why:* no shared registry password; the apps pull with the managed identity.
4. *Access control (IAM) → + Add → Add role assignment*: role = **AcrPull** → member = **Managed identity** → `id-jobscheduler-apps` → *Review + assign*.

✅ Check: *Access control → Role assignments* shows `id-jobscheduler-apps` with **AcrPull**; *Properties* shows admin user disabled. Read-only CLI check:
```bash
az acr show -n "$ACR" --query "{sku:sku.name, adminUser:adminUserEnabled, server:loginServer}" -o table
```
prints `Basic`, `False` and `acrjobscheduler<suffix>.azurecr.io`.

### 8. Build images

The one place `az` does work. `az acr build` uploads the source, builds in the registry (no local Docker needed) and pushes. Run it from `job-scheduler/` (the Docker build context is the whole solution; the Dockerfiles are in the project folders):

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"

az acr build -r "$ACR" -t job-manager:v1      -f src/JobScheduler.JobManager.Api/Dockerfile .
az acr build -r "$ACR" -t job-orchestrator:v1 -f src/JobScheduler.JobOrchestrator.Api/Dockerfile .
az acr build -r "$ACR" -t runner:v1           -f src/JobScheduler.Runner/Dockerfile .
```

*Why:* `v1` is a fixed tag. A Container App revision pins to a tag, so a new version (step 13) needs a new tag and a new revision.
📸 Screenshot: *registry → Services → Repositories* listing `job-manager`, `job-orchestrator`, `runner` → `portal_acr_repositories.png`.

✅ Check: each command ends with `Run ID: … was successful`. Read-only CLI check:
```bash
az acr repository list -n "$ACR" -o tsv
az acr repository show-tags -n "$ACR" --repository runner -o tsv
```
prints the three repositories and `v1`.

### 9. Log Analytics and Container Apps environment

**9a. Log Analytics workspace.** *Log Analytics workspaces → + Create* → **Resource group** = `rg-jobscheduler-repl-eus` · **Name** = `log-jobscheduler-eus` · **Region** = `East US` → tags → *Create*. *Why:* the environment sends the console logs of every app here; all demo evidence queries (KQL) run against it.

**9b. Environment.** *Container Apps Environments → + Create*.
- *Basics*: **Resource group** = `rg-jobscheduler-repl-eus` · **Environment name** = `cae-jobscheduler-eus` · **Region** = `East US` · **Zone redundancy** = Disabled.
- **Environment type** / **Plan** = **Consumption only** (not *Workload profiles*). *Why:* pay per second of vCPU and memory used, no dedicated nodes.
- *Monitoring*: **Logs Destination** = `Azure Log Analytics` → **Log Analytics workspace** = `log-jobscheduler-eus`. (Do not use Application Insights: it is out of scope.)
- *Networking*: defaults (public network access enabled, no custom VNet). *Tags* as before. *Review + create → Create*.

✅ Check: the environment shows *Succeeded*; *Monitoring → Logging options* names `log-jobscheduler-eus`. Read-only CLI check:
```bash
az containerapp env show -g "$RG" -n cae-jobscheduler-eus --query "{state:properties.provisioningState, location:location}" -o table
```
(needs the `containerapp` CLI extension; if `az` offers to install it, say yes, or skip this check) prints `Succeeded`, `eastus`.

### 10. Container apps

Create the three apps in this order: **`ca-job-manager`**, **`ca-job-orchestrator`**, **`ca-runner`**. Every app uses the **same recipe** for image and identity; the sub-steps list only what differs. Use the environment variables of [Reference 3](#3-configuration-of-the-apps); copy values carefully, a typo in a key is a silent default.

**Common to all three** (*Container Apps → + Create → Container App*):
1. *Basics*: **Resource group** = `rg-jobscheduler-repl-eus` · **Container app name** = the app's name · **Deployment source** = `Container image` · **Region** = `East US` · **Container Apps environment** = `cae-jobscheduler-eus`.
2. *Container* tab: **Image source** = `Azure Container Registry` · **Registry** = `acrjobscheduler<suffix>.azurecr.io` · **Image** = the repository of the app · **Image tag** = `v1` · **Authentication** = **Managed identity** → `id-jobscheduler-apps` · **CPU and memory** = **0.5** cores / **1 Gi**. *Environment variables* → the rows for this app, each as **Source** = `Manual entry`.
   *Why:* the registry has no admin user, so the pull must use the identity from step 7 (AcrPull). If the dropdown does not list the identity (some Portal versions attach identities only after creation), create the app with the default *quickstart* image, then *Settings → Identity → User assigned → + Add* `id-jobscheduler-apps`, and then *Application → Containers → Edit and deploy* to switch to the registry image with that identity.
3. *Tags*: `project=job-scheduler`, `lesson=6-app-scaling`. *Review + create → Create*.
4. After creation, make sure the identity is attached: *Settings → Identity → User assigned* lists `id-jobscheduler-apps`.

**10a. `ca-job-manager`**
- Image repository = `job-manager`. Variables: the **Job Manager** column of Reference 3 (`ASPNETCORE_ENVIRONMENT`, `AZURE_CLIENT_ID`, `Messaging__Enabled`, `Messaging__FullyQualifiedNamespace`, `JobSchedulerDal__JobDetails__ConnectionString`).
- *Ingress* tab: **Ingress** = ✔ enabled · **Ingress traffic** = `Accepting traffic from anywhere` · **Ingress type** = HTTP · **Target port** = `8080`.
- After creation: *Settings → Ingress* (or *Networking → Ingress → IP Restrictions*) → **IP Restrictions** = **Allow** → rule name `allow-me`, **IP address range** = `<your-ip>/32` → *Add* → *Save*. *Why:* the URL is public, and the API has no authentication in this round; only your IP may call it.
- *Application → Scale* → **Min replicas** = `1`, **Max replicas** = `1` (no scale rules). *Why:* a single replica runs the job outbox relay; it has no leader election in this round (spec §1.1).

**10b. `ca-job-orchestrator`**
- Image repository = `job-orchestrator`. Variables: the **Orchestrator** column of Reference 3 (13 variables: the 4 general ones, 5 for shard 0 including `ReportingDatabase`, 4 for shard 1, which has no reporting database).
- Ingress, IP restriction `allow-me` and scale exactly as for the Job Manager: external, target port `8080`, allow only `<your-ip>/32`, **min = max = 1**. *Why:* one replica runs the claim loop and run outbox relay of **every** shard, the consumers and the stuck-run loop. Two replicas would still be correct (row locks, unique keys, duplicate detection), but this round has no failover demo and the single replica keeps the logs readable.

**10c. `ca-runner`**
- Image repository = `runner`. Variables: the **Runner** column of Reference 3 (`DOTNET_ENVIRONMENT`, `AZURE_CLIENT_ID`, `Messaging__Enabled`, `Messaging__FullyQualifiedNamespace`). No DAL keys.
- *Ingress* tab: **Ingress** = **disabled**. *Why:* the Runner only talks outward (Service Bus, the job's HTTP endpoint).
- *Application → Scale*: **Min replicas** = `1` · **Max replicas** = `3` → *+ Add rule*:
  - **Rule name** = `job-execution-queue` · **Type** = `Custom`
  - **Custom rule type** = `azure-servicebus`
  - **Metadata**: `queueName` = `job-execution` · `namespace` = `sb-jobscheduler-<suffix>-eus` · `messageCount` = `20`
  - **Authentication**: **Managed identity** = `id-jobscheduler-apps` (the identity is passed to the scaler; no connection string, no secret).
  - *Why:* KEDA adds a replica per ~20 waiting messages, up to 3. The metric sees only the *active* messages of the queue, so a burst of scheduled messages scales the Runner shortly before they become due.
  - **If the Portal cannot set identity authentication on the rule** (the *Authentication* section only offers secret references), do not use a connection string: delete the rule and set **Min replicas = Max replicas = 1**. The demo works the same with one replica (the Runner's `MaxConcurrentCalls` is 16), only the scale-out scenario is lost. Note the fallback in your evidence.
- 📸 Screenshot: the *Scale* blade with the rule → `portal_runner_scale_rule.png`.

📸 Screenshot: *Container Apps* list or the environment's *Apps* blade showing the three apps → `portal_container_apps.png`.

✅ Check: each app shows *Running* under *Application → Revisions and replicas* (revision *Active*, replica *Running*). `ca-job-manager` and `ca-job-orchestrator` have an *Application Url* (`https://ca-….<region>.azurecontainerapps.io`); `ca-runner` has none. Read-only CLI check:
```bash
az containerapp list -g "$RG" --query "[].{name:name, state:properties.runningStatus, fqdn:properties.configuration.ingress.fqdn}" -o table
```

### 11. Verify

1. **Revisions are Running.** For each app: *Application → Revisions and replicas* → the revision is *Active*, **Running status** = `Running`, replicas = 1 (Runner: 1–3). *Why:* a revision that is stuck in *Activating* or *Failed* means the container crashed or the image could not be pulled (see [troubleshooting](#15-troubleshooting)).
2. **Startup in the log stream.** For each app: *Monitoring → Log stream* → *Console*. Expect the .NET host banner (`Now listening on: http://[::]:8080` for the two APIs, `Application started` / `Hosting environment: Development` for all three) and no exception stack. 📸 Screenshot each → `portal_log_stream_ca-job-manager.png`, `portal_log_stream_ca-job-orchestrator.png`, `portal_log_stream_ca-runner.png`.
3. **The API answers.** Copy the *Application Url* of `ca-job-manager`, then:
   ```bash
   export JM_FQDN="<ca-job-manager fqdn, no https://>"
   curl -i "https://${JM_FQDN}/openapi/v1.json" | tee "../06_application_scaling/evidence/openapi-job-manager.txt" | head -5
   ```
   ✅ Check: the first line is `HTTP/2 200`. A `403` means your IP is not on the allow-list (troubleshooting).
4. **The Orchestrator is healthy for a minute.** Open *`log-jobscheduler-eus` → Logs* (or the app's *Monitoring → Logs*) and run, after at least 2 minutes of uptime (the first log lines can take 2–5 minutes to appear in Log Analytics):
   ```kusto
   ContainerAppConsoleLogs_CL
   | where ContainerAppName_s == "ca-job-orchestrator" and TimeGenerated > ago(15m)
   | project TimeGenerated, Log_s
   | order by TimeGenerated asc
   ```
   Export the result (or copy the lines) to `06_application_scaling/evidence/kql-orchestrator-startup.txt`.
   Then check for failed loop iterations:
   ```kusto
   ContainerAppConsoleLogs_CL
   | where ContainerAppName_s == "ca-job-orchestrator" and TimeGenerated > ago(15m)
   | where Log_s has "[4203]"
   | project TimeGenerated, Log_s
   ```

✅ Check: the log of the Orchestrator shows the host started, the Service Bus consumers (snapshot and status) started and the loops running (Debug lines from `JobScheduler.*` categories), and the second query returns **no rows** (no `[4203]` *Loop … iteration failed* warning) over at least one minute. A 4203 with a SQL login error means a missing grant (step 6); one with a Service Bus 401/403 means RBAC (step 5) is not applied yet.

### 12. Local development

The apps also run on your machine against the **same** Service Bus namespace and SQL databases: `dotnet run` plus `az login` (`DefaultAzureCredential` takes your Entra identity). You need **Azure Service Bus Data Owner** on the namespace (step 5) and your IP on the SQL firewall (SQL guide). Set the user secrets once, from `job-scheduler/`; the secret ids are `job-scheduler-job-manager-api`, `job-scheduler-job-orchestrator-api` and `job-scheduler-runner` (already declared in the csproj files):

```bash
cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"

for P in src/JobScheduler.JobManager.Api src/JobScheduler.JobOrchestrator.Api src/JobScheduler.Runner; do
  dotnet user-secrets set --project "$P" "Messaging:Enabled" "true"
  dotnet user-secrets set --project "$P" "Messaging:FullyQualifiedNamespace" "$SB_FQDN"
done
```

The two APIs also need the DAL keys (the same values as in the table of Reference 3 and [step 9 of the SQL guide](../azure-sql/README.md#9-configure-the-dal), now set on the API projects instead of the integration tests):

```bash
CS="Encrypt=True;TrustServerCertificate=False;Connect Timeout=30;"
SRV="Server=tcp:${EUS_FQDN},1433"

dotnet user-secrets set --project src/JobScheduler.JobManager.Api "JobSchedulerDal:JobDetails:ConnectionString" "${SRV};Database=job-details;${CS}"

O=src/JobScheduler.JobOrchestrator.Api
dotnet user-secrets set --project $O "JobSchedulerDal:JobOrchestratorShards:0:ShardId" "0"
dotnet user-secrets set --project $O "JobSchedulerDal:JobOrchestratorShards:0:ConnectionString" "${SRV};Database=job-orchestrator;${CS}"
dotnet user-secrets set --project $O "JobSchedulerDal:JobOrchestratorShards:0:ReportingDatabase" "job-orchestrator-reporting"
dotnet user-secrets set --project $O "JobSchedulerDal:JobOrchestratorShards:0:FirstBucket" "0"
dotnet user-secrets set --project $O "JobSchedulerDal:JobOrchestratorShards:0:LastBucket" "31"
dotnet user-secrets set --project $O "JobSchedulerDal:JobOrchestratorShards:1:ShardId" "1"
dotnet user-secrets set --project $O "JobSchedulerDal:JobOrchestratorShards:1:ConnectionString" "${SRV};Database=job-orchestrator-shard-1;${CS}"
dotnet user-secrets set --project $O "JobSchedulerDal:JobOrchestratorShards:1:FirstBucket" "32"
dotnet user-secrets set --project $O "JobSchedulerDal:JobOrchestratorShards:1:LastBucket" "63"
```

Then run each service in its own terminal: `dotnet run --project src/JobScheduler.JobManager.Api`, `… JobScheduler.JobOrchestrator.Api`, `… JobScheduler.Runner`.

> **Do not run a local copy and its Container App at the same time** unless you want to: both would read the same subscription or queue (correct, but each log shows only half of the messages) and both would claim the same shard. Stop the cloud app first (*Application → Revisions → Deactivate*, or just run the demo on one side).

*Why:* the same namespace and databases mean a job created through the local Job Manager can be run by the cloud Runner and vice versa. `Messaging:Enabled` is `false` by default, so without these secrets the APIs behave as before the messaging work.
✅ Check: `dotnet user-secrets list --project src/JobScheduler.Runner` shows both `Messaging:*` keys; the local Runner prints no authorization error after it starts (a 401/403 means step 5 is not applied yet or you lack Data Owner).

### 13. Ship a new image

A new version of an app is a new tag and a new revision.

1. Build and push the new tag (from `job-scheduler/`), e.g. for the Runner; use `job-manager` / `job-orchestrator` with their Dockerfiles for the other two:
   ```bash
   cd "/Users/oabdullaev/Documents/GitHubEpam/mentoring_advanced+/job-scheduler"
   az acr build -r "$ACR" -t runner:v2 -f src/JobScheduler.Runner/Dockerfile .
   ```
2. *Container App `ca-runner` → Application → Revisions and replicas → + Create new revision* (this is *Edit and deploy*). In the *Container* tab select the container → **Image tag** = `v2` → *Save → Create*. Environment variables and scale rules carry over. *Why:* the Portal keeps the app in *single revision mode*: when the new revision is healthy it takes all traffic and the old one is deactivated, so there is no manual switch.

✅ Check: the new revision (`ca-runner--<suffix>`) is *Active* and *Running*, and the old one is *Inactive*; the log stream shows the startup of the new version. `az acr repository show-tags -n "$ACR" --repository runner -o tsv` lists `v1` and `v2`.

### 14. Teardown

Collect all screenshots, the exported JSON and the KQL output **before** deleting: the evidence folder is the only thing that survives.

1. **Everything, including the SQL stack** (the same group): *Resource groups → `rg-jobscheduler-repl-eus` → Delete resource group* → type the name → *Delete*. This also removes the Container Apps resources, the registry, the identity, the namespace and the workspace; it stops all meters (SQL ~$2.50/h plus ≈ $0.07/h from this guide).
2. **Or only what this guide created** (you keep the SQL stack for another session). In this order, from the group's resource list or filtered by tag `lesson` = `6-app-scaling`: delete `ca-runner`, `ca-job-orchestrator`, `ca-job-manager` → `cae-jobscheduler-eus` (it may also remove an auto-created `ME_…` resource group) → `log-jobscheduler-eus` → `acrjobscheduler<suffix>` → `id-jobscheduler-apps` → `sb-jobscheduler-<suffix>-eus` (the topics, queues and any unread messages go with it). Then, if the SQL stack stays: *SQL server → Security → Networking → Exceptions* → untick **Allow Azure services and resources to access this server** → *Save* (back to the SQL guide's setting). The contained user `id-jobscheduler-apps` stays in the three databases but is harmless (its identity no longer exists).
3. Verify:
   ```bash
   az group exists -n "$RG"
   az resource list -g "$RG" --tag lesson=6-app-scaling --query "[].{name:name, type:type}" -o table
   ```
   ✅ Check: after option 1, `az group exists` prints `false`. After option 2 it prints `true` (the SQL stack is still there) and the second command lists **no** resources. **Also open *Cost Management → Cost analysis* the next day** (filter by tag `lesson` = `6-app-scaling`) and confirm the daily cost dropped to ~$0.

### 15. Troubleshooting

| Symptom | Fix |
|---|---|
| 401 / 403 from Service Bus (`Unauthorized`, `The messaging entity … does not have the claim`) | The RBAC of step 5 is not applied yet (wait 5–10 min), or `AZURE_CLIENT_ID` is missing or wrong on the app (it must be the **client id** of `id-jobscheduler-apps`, not the principal id or the resource id). Locally, check that you have *Azure Service Bus Data Owner* and `az login` is on the right tenant. |
| SQL `Login failed for user '<token-identified principal>'` | The grant script was not run on **that** database (step 6b), or it ran on a different identity name. Re-run it for each of the three databases. The named replica needs nothing (it inherits). |
| `CREATE USER … FROM EXTERNAL PROVIDER` fails (`Failed to obtain Microsoft Entra ID information`, or *Principal … could not be resolved*) | Run the script as the **Entra admin** of the server (not a SQL login). If the server cannot resolve the identity by name, create the user from its SID instead (run on each of the three databases, then run the two `ALTER ROLE` lines of the script): `SELECT CONVERT(VARCHAR(64), CAST(CAST('<client id>' AS UNIQUEIDENTIFIER) AS VARBINARY(16)), 1);` gives `<sid>`, then `CREATE USER [id-jobscheduler-apps] WITH SID = <sid>, TYPE = E;`. |
| SQL error 40615 / *Client with IP address … is not allowed* from an app | **Allow Azure services and resources to access this server** is not ticked (step 6a), or the change was not saved. |
| Image pull failure (`ImagePullBackOff`, *unauthorized*, *failed to pull image*) in the revision or system logs | **AcrPull** is missing on the registry for `id-jobscheduler-apps` (step 7), or the identity is not attached to the app / not selected as the registry identity, or the repository or tag is misspelled (`az acr repository show-tags`). Wait a few minutes after assigning AcrPull. |
| `ca-runner` restarts in a loop (`CrashLoopBackOff`, revision *Failed*) | `Messaging__Enabled` is not `true` (or the key is misspelled: double underscore), or `Messaging__FullyQualifiedNamespace` is empty. Read the *Log stream*; the options class names the missing key. |
| An API revision stays *Activating* | The container did not listen on **8080** (the ingress target port) or crashed at startup; open the *Log stream* and the *System* logs. A missing DAL key makes the DAL options validation throw at start. |
| `curl` to the API returns **403** | The IP allow-list does not contain your current address (`curl -s https://ifconfig.me`). Update the rule `allow-me` in *Ingress → IP Restrictions*. |
| `ca-runner` never scales beyond 1 replica | The KEDA rule cannot read the queue length: check the rule (`queueName` = `job-execution`, `namespace` = `sb-jobscheduler-<suffix>-eus`, `messageCount`), that identity authentication is set on it, and the *System* logs of the app. Fall back to a fixed 1 replica (step 10c). |
| The Orchestrator log has `[4203]` warnings | Read the exception under the warning. SQL login → step 6; Service Bus 401/403 → step 5; a timeout from `*.database.windows.net` → step 6a. |
| No rows in `ContainerAppConsoleLogs_CL` | Logs reach Log Analytics after 2–5 minutes. If still empty, check the environment's *Logging options* (step 9b). The *Log stream* of the app shows the same lines live. |
| New entity setting is wrong and it is duplicate detection, sessions or partitioning | These are creation-time only: delete the entity and recreate it (step 2). |
