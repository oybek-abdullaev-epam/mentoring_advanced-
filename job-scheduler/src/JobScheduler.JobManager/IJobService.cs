namespace JobScheduler.JobManager;

public interface IJobService
{
    Task<JobResult> CreateJobAsync(Guid userId, CreateJobCommand command, CancellationToken ct);

    // Null when the job is missing, belongs to another user, or is deleted.
    Task<JobResult?> GetJobAsync(Guid userId, Guid jobId, CancellationToken ct);

    Task<IReadOnlyList<JobResult>> ListJobsAsync(Guid userId, CancellationToken ct);
}
