using System.Text.Json;
using Dapper;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Consistency;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.Sharding;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace JobScheduler.Dal.JobOrchestrator;

public sealed class JobRunRepository(IShardedSqlConnectionFactory connections, TimeProvider timeProvider, ILogger<JobRunRepository> logger) : IJobRunRepository
{
    private const int MaxClaimBatchSize = 1000;
    private const int MaxHistoryTake = 1000;
    private const int MaxOverdueLimit = 1000;

    // UPDLOCK keeps the selected rows locked until commit, so no other claimer can pick (or update) them meanwhile.
    // READPAST makes a parallel claimer skip rows locked by someone else instead of blocking on them or claiming
    // them twice. ROWLOCK keeps the lock granularity at single rows, so claimers do not block each other on pages.
    // Rows due within the look-ahead window are claimed early. A Singleton whose lock is held by a live run is claimed
    // only once it is actually due (then it becomes LockFailed), never early: an early claim would fail for a window
    // that may still turn out free.
    private const string SelectDueSql = """
        SELECT TOP (@BatchSize) JobId, UserId, ConcurrencyMode, ScheduleType, RepeatStepSize, RepeatStepUnit,
               NextRunAt, LaunchDetails, CurrentRunId, LockedUntil
        FROM dbo.JobScheduleSnapshot WITH (UPDLOCK, READPAST, ROWLOCK)
        WHERE Status = N'Active'
          AND NextRunAt <= @Horizon
          AND (NextRunAt <= @UtcNow
               OR ConcurrencyMode = N'Concurrent'
               OR CurrentRunId IS NULL
               OR LockedUntil < @UtcNow)
        ORDER BY NextRunAt;
        """;

    private const string DeactivateSnapshotSql = """
        UPDATE dbo.JobScheduleSnapshot SET Status = N'Inactive' WHERE JobId = @JobId;
        """;

    private const string AdvanceNextRunSql = """
        UPDATE dbo.JobScheduleSnapshot SET NextRunAt = @NextRunAt WHERE JobId = @JobId;
        """;

    // Free, or held by a run whose lease has expired (the owner crashed without releasing).
    private const string TakeLockSql = """
        UPDATE dbo.JobScheduleSnapshot
        SET CurrentRunId = @RunId, LockedUntil = @LockedUntil
        WHERE JobId = @JobId AND (CurrentRunId IS NULL OR LockedUntil < @UtcNow);
        """;

    private const string InsertRunSql = """
        INSERT INTO dbo.JobRun (Id, JobId, ScheduledFor, Status, Deadline, CreatedAt)
        SELECT @Id, @JobId, @ScheduledFor, N'Pending', @Deadline, @CreatedAt
        WHERE NOT EXISTS (SELECT 1 FROM dbo.JobRun WHERE JobId = @JobId AND ScheduledFor = @ScheduledFor);
        """;

    // Point lookups on JobRun carry ScheduledFor: the primary key is (Id, ScheduledFor), and without the partition
    // column a seek has to probe every partition.
    private const string MarkLockFailedSql = """
        UPDATE dbo.JobRun
        SET Status = N'LockFailed', Deadline = NULL, FinishedAt = @UtcNow, ErrorSummary = @ErrorSummary
        WHERE Id = @RunId AND ScheduledFor = @ScheduledFor;
        """;

    private const string InsertRunOutboxSql = """
        INSERT INTO dbo.JobRunOutbox (Id, RunId, EventType, Payload, ScheduledEnqueueAt, CreatedAt)
        VALUES (@Id, @RunId, @EventType, @Payload, @ScheduledEnqueueAt, @CreatedAt);
        """;

    private const string UpdateStatusSql = """
        UPDATE dbo.JobRun
        SET Status = @Next,
            StartedAt = CASE WHEN @Next = N'Running' THEN @UtcNow ELSE StartedAt END,
            FinishedAt = CASE WHEN @Next IN (N'Succeeded', N'Failed', N'TimedOut', N'Cancelled') THEN @UtcNow ELSE FinishedAt END,
            ErrorSummary = COALESCE(@ErrorSummary, ErrorSummary)
        WHERE Id = @RunId AND ScheduledFor = @ScheduledFor AND Status = @Expected;
        """;

    // Read after UpdateStatusSql in the same transaction, so ErrorSummary is already COALESCE(new, stored).
    private const string GetFailureContextSql = """
        SELECT (SELECT UserId FROM dbo.JobScheduleSnapshot WHERE JobId = @JobId) AS UserId,
               (SELECT ErrorSummary FROM dbo.JobRun WHERE Id = @RunId AND ScheduledFor = @ScheduledFor) AS ErrorSummary;
        """;

    private const string GetRunStatusSql = """
        SELECT Status FROM dbo.JobRun WHERE Id = @RunId AND ScheduledFor = @ScheduledFor;
        """;

    private const string ReleaseLockSql = """
        UPDATE dbo.JobScheduleSnapshot SET CurrentRunId = NULL, LockedUntil = NULL
        WHERE JobId = @JobId AND CurrentRunId = @RunId;
        """;

    private const string SetSequenceNumberSql = """
        UPDATE dbo.JobRun SET ServiceBusSequenceNumber = @SequenceNumber WHERE Id = @RunId AND ScheduledFor = @ScheduledFor;
        """;

    private const string GetPendingRunOutboxSql = """
        SELECT TOP (@BatchSize) Id, RunId, EventType, Payload, ScheduledEnqueueAt, CreatedAt, ProcessedAt, Attempts
        FROM dbo.JobRunOutbox
        WHERE ProcessedAt IS NULL
        ORDER BY CreatedAt;
        """;

    private const string MarkRunOutboxProcessedSql = """
        UPDATE dbo.JobRunOutbox SET ProcessedAt = @UtcNow, Attempts = Attempts + 1 WHERE Id = @Id AND CreatedAt = @CreatedAt AND ProcessedAt IS NULL;
        """;

    private const string SelectRunSql = """
        SELECT Id, JobId, ScheduledFor, Status, ServiceBusSequenceNumber, Deadline, StartedAt, FinishedAt, ErrorSummary, CreatedAt
        FROM dbo.JobRun
        """;

    private const string GetRunSql = SelectRunSql + "\nWHERE Id = @RunId AND ScheduledFor = @ScheduledFor;";

    private const string GetRunHistorySql = """
        SELECT TOP (@Take) Id, JobId, ScheduledFor, Status, ServiceBusSequenceNumber, Deadline, StartedAt, FinishedAt, ErrorSummary, CreatedAt
        FROM dbo.JobRun
        WHERE JobId = @JobId AND (@Before IS NULL OR ScheduledFor < @Before)
        ORDER BY ScheduledFor DESC;
        """;

    // LockFailed runs have no Deadline, so they never match. Served by IX_JobRun_Overdue.
    private const string GetOverdueRunsSql = """
        SELECT TOP (@Limit) Id, JobId, ScheduledFor, Status, ServiceBusSequenceNumber, Deadline, StartedAt, FinishedAt, ErrorSummary, CreatedAt
        FROM dbo.JobRun
        WHERE Status IN (N'Pending', N'Running') AND Deadline < @UtcNow
        ORDER BY Deadline;
        """;

    static JobRunRepository() => DapperConfig.EnsureConfigured();

    public async Task<IReadOnlyList<ClaimedRun>> ClaimDueJobsAsync(int shardId, DateTime utcNow, TimeSpan lookAhead, int batchSize, TimeSpan runLease, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lookAhead, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, MaxClaimBatchSize);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(runLease, TimeSpan.Zero);
        DateTimeGuard.ThrowIfLocal(utcNow, nameof(utcNow));
        RequireShard(shardId);

        // CreatedAt is part of the outbox primary key, so it must survive DATETIME2(3) unchanged.
        var createdAt = PartitionKeys.TruncateToMilliseconds(utcNow);

        var claimed = await connections.ForShard(shardId).ExecuteAsync<IReadOnlyList<ClaimedRun>>(DbRole.ReadWrite, async (connection, _, token) =>
        {
            await using var transaction = connection.BeginTransaction();

            var due = (await connection.QueryAsync<DueSnapshot>(
                new CommandDefinition(SelectDueSql, new { BatchSize = batchSize, UtcNow = utcNow, Horizon = utcNow + lookAhead }, transaction, cancellationToken: token)).ConfigureAwait(false)).AsList();

            var runs = new List<ClaimedRun>(due.Count);
            foreach (var row in due)
            {
                if (await ClaimAsync(connection, transaction, row, utcNow, createdAt, runLease, token).ConfigureAwait(false) is { } run)
                {
                    runs.Add(run);
                }
            }

            await transaction.CommitAsync(token).ConfigureAwait(false);
            return runs;
        }, ct).ConfigureAwait(false);

        LogClaimed(shardId, claimed, createdAt);
        return claimed;
    }

    public async Task<bool> TryUpdateStatusAsync(RunKey run, JobRunStatus expected, JobRunStatus next, DateTime utcNow, string? errorSummary, CancellationToken ct)
    {
        if (!JobRunStatusTransitions.IsAllowed(expected, next))
        {
            throw new InvalidOperationException($"Run status transition {expected} -> {next} is not allowed.");
        }

        DateTimeGuard.ThrowIfLocal(run.ScheduledFor, nameof(run));

        var parameters = new
        {
            RunId = run.RunId,
            ScheduledFor = run.ScheduledFor,
            Expected = expected.ToString(),
            Next = next.ToString(),
            UtcNow = utcNow,
            ErrorSummary = errorSummary,
        };

        var notifyFailure = next is JobRunStatus.Failed or JobRunStatus.TimedOut;

        // The outbox partition key must come from the repository's clock, not the caller's.
        var createdAt = PartitionKeys.TruncateToMilliseconds(timeProvider.GetUtcNow().UtcDateTime);

        var route = connections.Resolve(run.JobId);
        var updated = await connections.ForShard(route.ShardId).ExecuteAsync(DbRole.ReadWrite, async (connection, _, token) =>
        {
            // Only failure transitions need a transaction: the status change and its notification commit together.
            await using var transaction = notifyFailure ? connection.BeginTransaction() : null;

            var rows = await connection.ExecuteAsync(new CommandDefinition(UpdateStatusSql, parameters, transaction, cancellationToken: token)).ConfigureAwait(false);
            if (rows == 1)
            {
                if (transaction is not null)
                {
                    await InsertFailureOutboxAsync(connection, transaction, run, next, utcNow, createdAt, token).ConfigureAwait(false);
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                }

                return true;
            }

            // 0 rows: someone else moved the run, or an earlier attempt of ours committed before the connection dropped.
            // Nothing is inserted here, so a retry after a lost commit acknowledgement never writes a second outbox row.
            // This is a ReadWrite connection, so the re-read hits the primary and cannot be stale.
            var current = await connection.QuerySingleOrDefaultAsync<string>(
                new CommandDefinition(GetRunStatusSql, new { run.RunId, run.ScheduledFor }, transaction, cancellationToken: token)).ConfigureAwait(false);
            return current == parameters.Next;
        }, ct).ConfigureAwait(false);

        var partition = notifyFailure
            ? $"{PartitionKeys.JobRun(run.ScheduledFor)},{PartitionKeys.JobRunOutbox(createdAt)}"
            : PartitionKeys.JobRun(run.ScheduledFor);
        OrchestratorLog.Operation(logger, nameof(TryUpdateStatusAsync), route, run.JobId, partition, DbRole.ReadWrite);
        return updated;
    }

    public async Task ReleaseLockAsync(Guid jobId, Guid runId, CancellationToken ct)
    {
        var route = connections.Resolve(jobId);

        // 0 rows means runId no longer holds the lock (released by us, an earlier attempt, or taken over after the lease expired).
        await connections.ForShard(route.ShardId).ExecuteAsync(DbRole.ReadWrite,
            (connection, _, token) => connection.ExecuteAsync(new CommandDefinition(ReleaseLockSql, new { JobId = jobId, RunId = runId }, cancellationToken: token)),
            ct).ConfigureAwait(false);

        OrchestratorLog.Operation(logger, nameof(ReleaseLockAsync), route, jobId, PartitionKeys.None, DbRole.ReadWrite);
    }

    public async Task SetServiceBusSequenceNumberAsync(RunKey run, long sequenceNumber, CancellationToken ct)
    {
        DateTimeGuard.ThrowIfLocal(run.ScheduledFor, nameof(run));

        var route = connections.Resolve(run.JobId);
        await connections.ForShard(route.ShardId).ExecuteAsync(DbRole.ReadWrite,
            (connection, _, token) => connection.ExecuteAsync(new CommandDefinition(SetSequenceNumberSql, new { run.RunId, run.ScheduledFor, SequenceNumber = sequenceNumber }, cancellationToken: token)),
            ct).ConfigureAwait(false);

        OrchestratorLog.Operation(logger, nameof(SetServiceBusSequenceNumberAsync), route, run.JobId, PartitionKeys.JobRun(run.ScheduledFor), DbRole.ReadWrite);
    }

    public async Task<IReadOnlyList<RunOutboxMessage>> GetPendingRunOutboxAsync(int shardId, int batchSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(batchSize, 0);
        RequireShard(shardId);

        ConsistencyLog.Decision(logger, nameof(GetPendingRunOutboxAsync), ConsistencyResolver.Fixed(DbRole.ReadWrite));

        var messages = await connections.ForShard(shardId).ExecuteAsync<IReadOnlyList<RunOutboxMessage>>(DbRole.ReadWrite, async (connection, _, token) =>
        {
            var rows = await connection.QueryAsync<RunOutboxMessage>(new CommandDefinition(GetPendingRunOutboxSql, new { BatchSize = batchSize }, cancellationToken: token)).ConfigureAwait(false);
            return rows.Select(row => row with { ShardId = shardId }).ToList();
        }, ct).ConfigureAwait(false);

        OrchestratorLog.ShardOperation(logger, nameof(GetPendingRunOutboxAsync), messages.Count, shardId, OrchestratorLog.AllJobRunOutboxDays, DbRole.ReadWrite);
        return messages;
    }

    public async Task MarkRunOutboxProcessedAsync(int shardId, Guid outboxId, DateTime createdAt, CancellationToken ct)
    {
        DateTimeGuard.ThrowIfLocal(createdAt, nameof(createdAt));
        RequireShard(shardId);

        var key = PartitionKeys.TruncateToMilliseconds(createdAt);
        var utcNow = timeProvider.GetUtcNow().UtcDateTime;
        await connections.ForShard(shardId).ExecuteAsync(DbRole.ReadWrite,
            (connection, _, token) => connection.ExecuteAsync(new CommandDefinition(MarkRunOutboxProcessedSql, new { Id = outboxId, CreatedAt = key, UtcNow = utcNow }, cancellationToken: token)),
            ct).ConfigureAwait(false);

        OrchestratorLog.Operation(logger, nameof(MarkRunOutboxProcessedAsync), Guid.Empty, OrchestratorLog.NoBucket, shardId, PartitionKeys.JobRunOutbox(key), DbRole.ReadWrite);
    }

    public async Task<JobRunView?> GetRunAsync(RunKey run, ConsistencyLevel consistency, CancellationToken ct = default)
    {
        var decision = ConsistencyResolver.ResolveUntracked(consistency, DbRole.ReadOnly);
        var role = decision.Role;
        DateTimeGuard.ThrowIfLocal(run.ScheduledFor, nameof(run));
        ConsistencyLog.Decision(logger, nameof(GetRunAsync), decision);

        var route = connections.Resolve(run.JobId);
        var view = await connections.ForShard(route.ShardId).ExecuteAsync(role,
            (connection, _, token) => connection.QuerySingleOrDefaultAsync<JobRunView>(new CommandDefinition(GetRunSql, new { run.RunId, run.ScheduledFor }, cancellationToken: token)),
            ct).ConfigureAwait(false);

        OrchestratorLog.Operation(logger, nameof(GetRunAsync), route, run.JobId, PartitionKeys.JobRun(run.ScheduledFor), role);
        return view;
    }

    public async Task<IReadOnlyList<JobRunView>> GetRunHistoryAsync(Guid jobId, int take, DateTime? before, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(take, MaxHistoryTake);
        if (before is { } cursor)
        {
            DateTimeGuard.ThrowIfLocal(cursor, nameof(before));
        }

        ConsistencyLog.Decision(logger, nameof(GetRunHistoryAsync), ConsistencyResolver.Fixed(DbRole.Reporting));

        var route = connections.Resolve(jobId);
        var history = await connections.ForShard(route.ShardId).ExecuteAsync<IReadOnlyList<JobRunView>>(DbRole.Reporting, async (connection, _, token) =>
        {
            var rows = await connection.QueryAsync<JobRunView>(new CommandDefinition(GetRunHistorySql, new { JobId = jobId, Take = take, Before = before }, cancellationToken: token)).ConfigureAwait(false);
            return rows.AsList();
        }, ct).ConfigureAwait(false);

        OrchestratorLog.Operation(logger, nameof(GetRunHistoryAsync), route, jobId, OrchestratorLog.AllJobRunDays, DbRole.Reporting);
        return history;
    }

    public async Task<IReadOnlyList<JobRunView>> GetOverdueRunsAsync(DateTime utcNow, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxOverdueLimit);

        ConsistencyLog.Decision(logger, nameof(GetOverdueRunsAsync), ConsistencyResolver.Fixed(DbRole.ReadOnly));

        return await OverdueFanOut.RunAsync(
            connections.Map.ShardIds,
            limit,
            async (shardId, token) =>
            {
                var rows = await connections.ForShard(shardId).ExecuteAsync<IReadOnlyList<JobRunView>>(DbRole.ReadOnly, async (connection, _, attemptToken) =>
                {
                    var found = await connection.QueryAsync<JobRunView>(new CommandDefinition(GetOverdueRunsSql, new { Limit = limit, UtcNow = utcNow }, cancellationToken: attemptToken)).ConfigureAwait(false);
                    return found.AsList();
                }, token).ConfigureAwait(false);

                OrchestratorLog.ShardOperation(logger, nameof(GetOverdueRunsAsync), rows.Count, shardId, OrchestratorLog.AllJobRunDays, DbRole.ReadOnly);
                return rows;
            },
            (shardId, exception) => OrchestratorLog.OverdueShardFailed(logger, shardId, exception),
            ct).ConfigureAwait(false);
    }

    private void RequireShard(int shardId)
    {
        if (!connections.Map.ShardIds.Contains(shardId))
        {
            throw new ArgumentOutOfRangeException(nameof(shardId), shardId, "Unknown shard id.");
        }
    }

    // One line per claimed run. Every claimed run, LockFailed included, touches a JobRun and a JobRunOutbox partition.
    private void LogClaimed(int shardId, IReadOnlyList<ClaimedRun> claimed, DateTime createdAt)
    {
        foreach (var run in claimed)
        {
            var route = connections.Resolve(run.JobId);
            if (route.ShardId != shardId)
            {
                OrchestratorLog.MisplacedClaim(logger, run.JobId, route.Bucket, route.ShardId, shardId);
            }

            if (logger.IsEnabled(LogLevel.Debug))
            {
                var partition = $"{PartitionKeys.JobRun(run.ScheduledFor)},{PartitionKeys.JobRunOutbox(createdAt)}";
                OrchestratorLog.Operation(logger, nameof(ClaimDueJobsAsync), run.JobId, route.Bucket, shardId, partition, DbRole.ReadWrite);
            }
        }
    }

    // Claims one locked snapshot row: advance (or deactivate) its schedule, record the run as Pending, then take the
    // Singleton lock for it and, unless the lock was lost, write its ExecuteJob outbox message. All on the claim transaction.
    // The lock is taken only after the run exists, so a run skipped as already claimed never leaves a lock behind.
    // Returns null when a run for this window already exists: one bad row must not fail the whole batch.
    private static async Task<ClaimedRun?> ClaimAsync(
        SqlConnection connection, SqlTransaction transaction, DueSnapshot row, DateTime utcNow, DateTime createdAt, TimeSpan runLease, CancellationToken ct)
    {
        var runId = Ids.NewId();
        var scheduledFor = row.NextRunAt;

        // Recurring jobs jump to the first occurrence after now: missed windows are skipped, not back-filled.
        DateTime? nextRunAt = null;
        if (row.ScheduleType == ScheduleType.OneTime)
        {
            await Execute(connection, transaction, DeactivateSnapshotSql, new { row.JobId }, ct).ConfigureAwait(false);
        }
        else
        {
            if (row.RepeatStepSize is not { } step || row.RepeatStepUnit is not { } unit)
            {
                throw new InvalidOperationException($"Recurring snapshot {row.JobId} has no repeat step.");
            }

            nextRunAt = NextRunCalculator.Next(scheduledFor, step, unit, utcNow);
            await Execute(connection, transaction, AdvanceNextRunSql, new { row.JobId, NextRunAt = nextRunAt }, ct).ConfigureAwait(false);
        }

        // Counted from the run time, not the claim time: a run claimed ahead gets its full lease after ScheduledFor,
        // and a missed slot (ScheduledFor in the past) must not be born overdue.
        var deadline = (scheduledFor > utcNow ? scheduledFor : utcNow) + runLease;
        var inserted = await Execute(connection, transaction, InsertRunSql, new
        {
            Id = runId,
            row.JobId,
            ScheduledFor = scheduledFor,
            Deadline = deadline,
            CreatedAt = createdAt,
        }, ct).ConfigureAwait(false);

        if (inserted == 0)
        {
            return null;
        }

        var status = JobRunStatus.Pending;
        if (row.ConcurrencyMode == ConcurrencyMode.Singleton)
        {
            var locked = await Execute(connection, transaction, TakeLockSql, new { row.JobId, RunId = runId, LockedUntil = deadline, UtcNow = utcNow }, ct).ConfigureAwait(false);
            if (locked == 0)
            {
                status = JobRunStatus.LockFailed;
                var errorSummary = $"Singleton lock held by run {row.CurrentRunId}";
                await Execute(connection, transaction, MarkLockFailedSql, new
                {
                    RunId = runId,
                    ScheduledFor = scheduledFor,
                    UtcNow = utcNow,
                    ErrorSummary = errorSummary,
                }, ct).ConfigureAwait(false);

                var failure = new JobRunFailedPayload
                {
                    RunId = runId,
                    JobId = row.JobId,
                    UserId = row.UserId,
                    ScheduledFor = scheduledFor,
                    Status = JobRunStatus.LockFailed,
                    ErrorSummary = errorSummary,
                    OccurredAt = utcNow,
                };

                await Execute(connection, transaction, InsertRunOutboxSql, new
                {
                    Id = Ids.NewId(),
                    RunId = runId,
                    EventType = RunOutboxEventType.NotifyFailure.ToString(),
                    Payload = JsonSerializer.Serialize(failure, Json.Default),
                    ScheduledEnqueueAt = utcNow,
                    CreatedAt = createdAt,
                }, ct).ConfigureAwait(false);
            }
        }

        if (status == JobRunStatus.Pending)
        {
            var launchDetails = JsonSerializer.Deserialize<LaunchDetailsPayload>(row.LaunchDetails, Json.Default)
                ?? throw new InvalidOperationException($"Snapshot {row.JobId} has empty launch details.");
            var payload = new ExecuteJobPayload
            {
                RunId = runId,
                JobId = row.JobId,
                ScheduledFor = scheduledFor,
                Deadline = deadline,
                LaunchDetails = launchDetails,
            };

            await Execute(connection, transaction, InsertRunOutboxSql, new
            {
                Id = Ids.NewId(),
                RunId = runId,
                EventType = RunOutboxEventType.ExecuteJob.ToString(),
                Payload = JsonSerializer.Serialize(payload, Json.Default),
                ScheduledEnqueueAt = scheduledFor,
                CreatedAt = createdAt,
            }, ct).ConfigureAwait(false);
        }

        return new ClaimedRun
        {
            RunId = runId,
            JobId = row.JobId,
            ScheduledFor = scheduledFor,
            Status = status,
            NextRunAt = nextRunAt,
        };
    }

    private static async Task InsertFailureOutboxAsync(
        SqlConnection connection, SqlTransaction transaction, RunKey run, JobRunStatus status, DateTime utcNow, DateTime createdAt, CancellationToken ct)
    {
        var context = await connection.QuerySingleAsync<FailureContext>(
            new CommandDefinition(GetFailureContextSql, new { run.JobId, run.RunId, run.ScheduledFor }, transaction, cancellationToken: ct)).ConfigureAwait(false);

        // A run is always claimed from a snapshot on the same shard. Failing loudly rolls the status change back
        // rather than losing the notification.
        var userId = context.UserId
            ?? throw new InvalidOperationException($"Snapshot {run.JobId} not found; cannot notify the failure of run {run.RunId}.");

        var payload = new JobRunFailedPayload
        {
            RunId = run.RunId,
            JobId = run.JobId,
            UserId = userId,
            ScheduledFor = run.ScheduledFor,
            Status = status,
            ErrorSummary = context.ErrorSummary,
            OccurredAt = utcNow,
        };

        await Execute(connection, transaction, InsertRunOutboxSql, new
        {
            Id = Ids.NewId(),
            run.RunId,
            EventType = RunOutboxEventType.NotifyFailure.ToString(),
            Payload = JsonSerializer.Serialize(payload, Json.Default),
            ScheduledEnqueueAt = utcNow,
            CreatedAt = createdAt,
        }, ct).ConfigureAwait(false);
    }

    private static Task<int> Execute(SqlConnection connection, SqlTransaction transaction, string sql, object parameters, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));

    private sealed class FailureContext
    {
        public Guid? UserId { get; init; }
        public string? ErrorSummary { get; init; }
    }

    private sealed class DueSnapshot
    {
        public Guid JobId { get; init; }
        public Guid UserId { get; init; }
        public ConcurrencyMode ConcurrencyMode { get; init; }
        public ScheduleType ScheduleType { get; init; }
        public int? RepeatStepSize { get; init; }
        public RepeatStepUnit? RepeatStepUnit { get; init; }
        public DateTime NextRunAt { get; init; }
        public string LaunchDetails { get; init; } = "";
        public Guid? CurrentRunId { get; init; }
        public DateTime? LockedUntil { get; init; }
    }
}
