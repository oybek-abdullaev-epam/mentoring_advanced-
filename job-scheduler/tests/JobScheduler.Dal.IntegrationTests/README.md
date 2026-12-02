# JobScheduler.Dal.IntegrationTests

Integration tests of the DAL against the **real Azure SQL databases** from the Portal guide ([`../../infra/azure-sql/README.md`](../../infra/azure-sql/README.md)). They cover read/write routing (on every shard), replica write rejection, replication lag, both repositories, the claim algorithm, shard placement, day partitions and ReadAfterWrite resolution. Without configuration every test is **skipped**, not failed.

## Configure
The tests read these keys (user-secrets of this project, or environment variables). Exact values are in step 9 of the Portal guide.

| User-secrets key | Environment variable | Required |
|---|---|---|
| `JobSchedulerDal:JobDetails:ConnectionString` | `JobSchedulerDal__JobDetails__ConnectionString` | yes |
| `JobSchedulerDal:JobOrchestratorShards:0:ShardId`, `:ConnectionString`, `:ReportingDatabase`, `:FirstBucket`, `:LastBucket` | `JobSchedulerDal__JobOrchestratorShards__0__…` | shard 0: `ConnectionString` is required; `ReportingDatabase` only for the named-replica tests |
| `JobSchedulerDal:JobOrchestratorShards:1:…` (same fields, no `ReportingDatabase`) | `JobSchedulerDal__JobOrchestratorShards__1__…` | only for the two-shard tests |
| `JobSchedulerDal:JobOrchestrator:ConnectionString`, `:ReportingDatabase` (legacy) | `JobSchedulerDal__JobOrchestrator__…` | alternative to the shard keys |

The default shard map is shard 0 = buckets 0–31 and shard 1 = buckets 32–63. With only the legacy `JobOrchestrator` keys the DAL runs one shard (id 0, buckets 0–63), so every test except the two-shard ones still runs. Setting the legacy key **and** `JobOrchestratorShards` is a configuration error and fails the whole run.

If the job-details or the first orchestrator connection string is missing, all tests skip. If shard 0 has no `ReportingDatabase`, only the named-replica tests skip. Without shard 1, only `ShardingTests` skips.

Authentication is your Entra identity (`az login`); there are no passwords.

## Run
From `job-scheduler/`:
```bash
dotnet test                                                          # everything
dotnet test -- --filter-class "JobScheduler.Dal.IntegrationTests.*"  # integration tests only
```
`RetryTests` (`Retry_*`) force the "commit succeeded, acknowledgement lost" case with a test-only `CommitThenFailConnectionFactory` that fails attempt 1 after it committed, so attempt 2 runs the repository's real reconciliation code. The decorator uses its own zero-delay retry options, so these tests need no waiting.

| Test class | Needs |
|---|---|
| `RoutingTests`, `ReplicationLagTests`, `JobRepositoryTests`, `SnapshotRepositoryTests`, `ClaimTests`, `RunStatusTests`, `OverdueRunsTests`, `RunHistoryTests`, `RetryTests`, `ReadAfterWriteTests` | one shard (they probe or use every configured shard) |
| `PartitioningTests` | one shard whose partition window covers today and today+7 |
| `ShardingTests` | two shards |

`PartitioningTests` uses today's date for its run partition test, unlike the other claim tests (2001–2002), because only days near today have a partition of their own. Its window check needs `dbo.usp_MaintainPartitions` to have run today on each shard; if it fails, run the procedure there. The tests never run it themselves, because it truncates whole partitions.

The DAL's Debug logs (`JobScheduler.Dal.*`) go to the output of the running test, and tests assert on them: the `bucket`, `shard` and `partition` of every orchestrator operation, and the shard of every opened connection. Use `--output Detailed` to see them, e.g. `dotnet test -- --filter-class "JobScheduler.Dal.IntegrationTests.ShardingTests" --output Detailed`.

`ReadAfterWriteTests` create a job and then read it back with `ReadAfterWrite`. They assert on the consistency log (EventId 1006): the author's own get and list log `effective=Strong reason=recent-write`, and another user's list logs `effective=Eventual reason=no-recent-write`. The logs are captured by `TestOutputLoggerProvider`.

Replication-lag and routing tests write evidence lines (server names, `Updateability`, lag in ms) to the test output; use `--output Detailed` to see them.

## Cost and cleanup
The tests add no resources and no cost beyond the databases that are already running (≈ $2.03/h idle). Each test registers the job ids it creates and deletes its rows in `DisposeAsync` (children first, on the primary of each job's shard). Claims use synthetic timestamps in 2001–2002, so they never touch the seed rows (due in 2099) or real data. Remember to tear the resource group down afterwards (guide step 10).
