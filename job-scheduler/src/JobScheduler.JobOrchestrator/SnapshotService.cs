using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using Microsoft.Extensions.Logging;

namespace JobScheduler.JobOrchestrator;

internal sealed class SnapshotService(
    IJobScheduleSnapshotRepository repository,
    TimeProvider timeProvider,
    ILogger<SnapshotService> logger) : ISnapshotService
{
    public async Task<SnapshotUpsertResult> UpsertAsync(JobSnapshotPayload payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);

        JobScheduleSnapshot snapshot;
        try
        {
            snapshot = JobSnapshotMapper.ToSnapshot(payload, timeProvider.GetUtcNow().UtcDateTime);
        }
        catch (ArgumentException ex)
        {
            throw new OrchestratorValidationException("payload", ex.Message);
        }

        return await repository.UpsertAsync(snapshot, ct).ConfigureAwait(false);
    }

    public async Task<JobScheduleSnapshot?> GetAsync(Guid jobId, CancellationToken ct)
    {
        OrchestratorLog.Read(logger, nameof(GetAsync), jobId, null, OrchestratorConsistency.SnapshotGet);

        return await repository.GetAsync(jobId, OrchestratorConsistency.SnapshotGet, ct).ConfigureAwait(false);
    }
}
