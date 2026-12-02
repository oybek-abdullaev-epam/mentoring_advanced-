using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobDetails;
using Microsoft.Extensions.Logging;

namespace JobScheduler.JobManager;

internal sealed class JobService(IJobRepository repository, ILogger<JobService> logger) : IJobService
{
    public async Task<JobResult> CreateJobAsync(Guid userId, CreateJobCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        JobValidator.ThrowIfInvalid(command);

        var view = await repository.CreateJobAsync(JobMapper.ToNewJob(userId, command), ct).ConfigureAwait(false);
        return JobMapper.ToResult(view);
    }

    public async Task<JobResult?> GetJobAsync(Guid userId, Guid jobId, CancellationToken ct)
    {
        JobManagerLog.Read(logger, nameof(GetJobAsync), userId, jobId, JobManagerConsistency.GetJob);

        var view = await repository.GetJobAsync(jobId, JobManagerConsistency.GetJob, ct).ConfigureAwait(false);
        return view is null || view.UserId != userId || view.Status == JobStatus.Deleted
            ? null
            : JobMapper.ToResult(view);
    }

    public async Task<IReadOnlyList<JobResult>> ListJobsAsync(Guid userId, CancellationToken ct)
    {
        JobManagerLog.Read(logger, nameof(ListJobsAsync), userId, null, JobManagerConsistency.ListJobs);

        var views = await repository.ListJobsByUserAsync(userId, JobManagerConsistency.ListJobs, ct).ConfigureAwait(false);
        return views.Select(JobMapper.ToResult).ToList();
    }
}
