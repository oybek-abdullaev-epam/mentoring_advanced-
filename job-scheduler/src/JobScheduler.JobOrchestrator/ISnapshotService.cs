using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.JobOrchestrator;

public interface ISnapshotService
{
    // The function the job-details outbox relay will call in the next module.
    Task<SnapshotUpsertResult> UpsertAsync(JobSnapshotPayload payload, CancellationToken ct);

    Task<JobScheduleSnapshot?> GetAsync(Guid jobId, CancellationToken ct);
}
