using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Contracts;

namespace JobScheduler.Dal.JobOrchestrator;

public interface IJobRunRepository
{
    // Claims on one shard, so there is one claimer per shard. One primary transaction: picks due snapshots,
    // advances them, takes Singleton locks and writes the runs plus their outbox rows (ExecuteJob, or NotifyFailure
    // for a LockFailed run). Parallel claimers skip each other's rows and never claim the same one.
    // The window is NextRunAt <= utcNow + lookAhead (zero: only runs due now). A Singleton ahead of its time is claimed
    // early only when its lock is free or expired; once due it is always claimed, as LockFailed if the lock is held.
    // Deadline = max(ScheduledFor, utcNow) + runLease.
    // After a transient error the transaction is re-run: the returned list may miss runs committed by an attempt
    // whose acknowledgement was lost. The run outbox is the record of what was claimed, not this list.
    Task<IReadOnlyList<ClaimedRun>> ClaimDueJobsAsync(int shardId, DateTime utcNow, TimeSpan lookAhead, int batchSize, TimeSpan runLease, CancellationToken ct);

    // The RunKey routes the call to the job's shard and to the run's partition. Compare-and-set: false means someone
    // else moved the run to a status other than next. True also when the run is already in next, so repeating the call is a success.
    // Moving a run to Failed or TimedOut also enqueues a NotifyFailure outbox row in the same transaction; a repeated
    // call that finds the run already there writes nothing more.
    Task<bool> TryUpdateStatusAsync(RunKey run, JobRunStatus expected, JobRunStatus next, DateTime utcNow, string? errorSummary, CancellationToken ct);

    // Only the run that owns the lock can clear it. Releasing a lock that runId no longer holds is a no-op.
    // The lock lives on the snapshot, so jobId alone finds the shard.
    Task ReleaseLockAsync(Guid jobId, Guid runId, CancellationToken ct);

    Task SetServiceBusSequenceNumberAsync(RunKey run, long sequenceNumber, CancellationToken ct);

    // Primary on purpose, same reasoning as the job-details outbox. One relay per shard: each message carries its ShardId.
    Task<IReadOnlyList<RunOutboxMessage>> GetPendingRunOutboxAsync(int shardId, int batchSize, CancellationToken ct);

    // createdAt is the partition key of the outbox row: pass the message's CreatedAt.
    Task MarkRunOutboxProcessedAsync(int shardId, Guid outboxId, DateTime createdAt, CancellationToken ct);

    // Eventual reads the HA replica (lag); Strong reads the primary. ReadAfterWrite throws, as for snapshots.
    Task<JobRunView?> GetRunAsync(RunKey run, ConsistencyLevel consistency, CancellationToken ct = default);

    // Always the named reporting replica, so history queries never compete with the claimers on the primary.
    // A shard without a reporting database falls back to its HA replica.
    // before is a keyset cursor (strict upper bound on ScheduledFor, UTC): ScheduledFor is unique per job (UQ_JobRun_JobId_ScheduledFor).
    Task<IReadOnlyList<JobRunView>> GetRunHistoryAsync(Guid jobId, int take, DateTime? before, CancellationToken ct);

    // Asks every shard in parallel and merges by Deadline. Always the HA replica (ReadOnly), so it can be stale: a
    // candidate list only. Callers confirm each run with TryUpdateStatusAsync on the primary. Pending or Running runs
    // whose Deadline has passed, oldest first. A shard that fails (after its retries) is logged and skipped, so the
    // list can be missing that shard's runs; it throws only when every shard fails.
    Task<IReadOnlyList<JobRunView>> GetOverdueRunsAsync(DateTime utcNow, int limit, CancellationToken ct);
}
