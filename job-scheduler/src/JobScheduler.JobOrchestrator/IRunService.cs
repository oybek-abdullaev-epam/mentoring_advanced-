using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.JobOrchestrator;

public interface IRunService
{
    // One status change, as reported through the HTTP endpoint. occurredAt stamps StartedAt/FinishedAt; null means now.
    Task<StatusReportResult> ReportStatusAsync(RunKey run, JobRunStatus next, string? errorSummary, DateTime? occurredAt, CancellationToken ct);

    // The status-queue consumer's entry point: applies a Runner event (Running, Succeeded or Failed) whatever order
    // the events arrive in. finishedAt is required for Succeeded and Failed.
    Task<StatusEventOutcome> ApplyStatusEventAsync(
        RunKey run, JobRunStatus status, DateTime startedAt, DateTime? finishedAt, string? errorSummary, CancellationToken ct);

    Task<JobRunView?> GetRunAsync(RunKey run, CancellationToken ct);

    Task<IReadOnlyList<JobRunView>> GetHistoryAsync(Guid jobId, int take, DateTime? before, CancellationToken ct);

    Task<IReadOnlyList<JobRunView>> GetOverdueAsync(int limit, CancellationToken ct);

    Task<TimeOutSummary> TimeOutOverdueAsync(int limit, CancellationToken ct);
}
