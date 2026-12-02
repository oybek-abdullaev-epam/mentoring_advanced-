using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.JobOrchestrator;

public interface IRunService
{
    // The function the status-queue consumer will call in the next module.
    Task<StatusReportResult> ReportStatusAsync(RunKey run, JobRunStatus next, string? errorSummary, CancellationToken ct);

    Task<JobRunView?> GetRunAsync(RunKey run, CancellationToken ct);

    Task<IReadOnlyList<JobRunView>> GetHistoryAsync(Guid jobId, int take, CancellationToken ct);

    Task<IReadOnlyList<JobRunView>> GetOverdueAsync(int limit, CancellationToken ct);

    Task<TimeOutSummary> TimeOutOverdueAsync(int limit, CancellationToken ct);
}
