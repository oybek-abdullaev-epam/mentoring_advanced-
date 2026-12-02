using JobScheduler.Dal.Connections;

namespace JobScheduler.Dal.JobOrchestrator;

// Both operations go to the shard that owns the JobId.
public interface IJobScheduleSnapshotRepository
{
    // Version-guarded: a snapshot older than or equal to the stored one is ignored, so out-of-order or
    // duplicate outbox deliveries are harmless. Never touches CurrentRunId / LockedUntil.
    Task<SnapshotUpsertResult> UpsertAsync(JobScheduleSnapshot snapshot, CancellationToken ct);

    // Eventual reads the HA replica (lag); Strong reads the primary. ReadAfterWrite throws: nothing here is read right after a user write.
    Task<JobScheduleSnapshot?> GetAsync(Guid jobId, ConsistencyLevel consistency, CancellationToken ct = default);
}
