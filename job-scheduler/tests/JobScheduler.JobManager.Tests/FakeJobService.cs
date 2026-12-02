using JobScheduler.Dal.Common;

namespace JobScheduler.JobManager.Tests;

internal sealed class FakeJobService : IJobService
{
    public Func<Guid, CreateJobCommand, JobResult>? OnCreate { get; set; }

    public Func<Guid, Guid, JobResult?>? OnGet { get; set; }

    public Guid? LastUserId { get; private set; }

    public Task<JobResult> CreateJobAsync(Guid userId, CreateJobCommand command, CancellationToken ct)
    {
        LastUserId = userId;
        return Task.FromResult(OnCreate!(userId, command));
    }

    public Task<JobResult?> GetJobAsync(Guid userId, Guid jobId, CancellationToken ct)
    {
        LastUserId = userId;
        return Task.FromResult(OnGet?.Invoke(userId, jobId));
    }

    public Task<IReadOnlyList<JobResult>> ListJobsAsync(Guid userId, CancellationToken ct)
    {
        LastUserId = userId;
        return Task.FromResult<IReadOnlyList<JobResult>>([]);
    }
}
