using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using Microsoft.Extensions.Logging;

namespace JobScheduler.JobOrchestrator;

internal sealed class RunService(IJobRunRepository runs, TimeProvider timeProvider, ILogger<RunService> logger) : IRunService
{
    // The DAL rejects values above these; checking here turns them into a 400 instead of a 500.
    private const int MaxHistoryTake = 1000;
    private const int MaxOverdueLimit = 1000;

    public async Task<StatusReportResult> ReportStatusAsync(RunKey run, JobRunStatus next, string? errorSummary, DateTime? occurredAt, CancellationToken ct)
    {
        var current = await ReadForDecisionAsync(run, nameof(ReportStatusAsync), ct).ConfigureAwait(false);
        if (current is null)
        {
            return new StatusReportResult(StatusReportOutcome.NotFound, null);
        }

        if (current.Status == next)
        {
            // Releasing is idempotent, so a repeated terminal report also heals a lock the first attempt did not release.
            if (JobRunStatusTransitions.IsTerminal(next))
            {
                await runs.ReleaseLockAsync(run.JobId, run.RunId, ct).ConfigureAwait(false);
            }

            return new StatusReportResult(StatusReportOutcome.AlreadyInState, current.Status);
        }

        if (!JobRunStatusTransitions.IsAllowed(current.Status, next))
        {
            return new StatusReportResult(StatusReportOutcome.InvalidTransition, current.Status);
        }

        var updated = await runs.TryUpdateStatusAsync(run, current.Status, next, occurredAt ?? Now(), errorSummary, ct).ConfigureAwait(false);
        if (!updated)
        {
            var latest = await ReadForDecisionAsync(run, nameof(ReportStatusAsync), ct).ConfigureAwait(false);
            return latest is null
                ? new StatusReportResult(StatusReportOutcome.NotFound, null)
                : new StatusReportResult(StatusReportOutcome.Conflict, latest.Status);
        }

        if (JobRunStatusTransitions.IsTerminal(next))
        {
            await runs.ReleaseLockAsync(run.JobId, run.RunId, ct).ConfigureAwait(false);
        }

        return new StatusReportResult(StatusReportOutcome.Updated, next);
    }

    public async Task<StatusEventOutcome> ApplyStatusEventAsync(
        RunKey run, JobRunStatus status, DateTime startedAt, DateTime? finishedAt, string? errorSummary, CancellationToken ct)
    {
        ValidateStatusEvent(run, status, startedAt, finishedAt);

        // Events can arrive in any order, and Pending -> terminal is not a valid transition. So every event first
        // moves the run to Running at startedAt (a no-op when it already is, or already past it), then applies its own status.
        var started = await ReportStatusAsync(run, JobRunStatus.Running, null, startedAt, ct).ConfigureAwait(false);
        switch (started.Outcome)
        {
            case StatusReportOutcome.NotFound:
                return StatusEventOutcome.NotFound;
            case StatusReportOutcome.Conflict:
                return StatusEventOutcome.Retry;
        }

        if (status == JobRunStatus.Running)
        {
            return ToEventOutcome(started.Outcome);
        }

        var finished = await ReportStatusAsync(run, status, errorSummary, finishedAt, ct).ConfigureAwait(false);
        return ToEventOutcome(finished.Outcome);
    }

    public async Task<JobRunView?> GetRunAsync(RunKey run, CancellationToken ct)
    {
        OrchestratorLog.Read(logger, nameof(GetRunAsync), run.JobId, run.RunId, OrchestratorConsistency.RunDisplay);

        return await runs.GetRunAsync(run, OrchestratorConsistency.RunDisplay, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<JobRunView>> GetHistoryAsync(Guid jobId, int take, DateTime? before, CancellationToken ct)
    {
        if (take is < 1 or > MaxHistoryTake)
        {
            throw new OrchestratorValidationException("take", $"take must be between 1 and {MaxHistoryTake}.");
        }

        OrchestratorLog.Read(logger, nameof(GetHistoryAsync), jobId, null, OrchestratorConsistency.RunHistory);

        return await runs.GetRunHistoryAsync(jobId, take, before, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<JobRunView>> GetOverdueAsync(int limit, CancellationToken ct)
    {
        ThrowIfLimitInvalid(limit);
        OrchestratorLog.Read(logger, nameof(GetOverdueAsync), null, null, OrchestratorConsistency.OverdueScan);

        return await runs.GetOverdueRunsAsync(Now(), limit, ct).ConfigureAwait(false);
    }

    // Eventual nominates, Strong confirms: the candidates come from HA replicas, and the compare-and-set on the primary decides.
    public async Task<TimeOutSummary> TimeOutOverdueAsync(int limit, CancellationToken ct)
    {
        ThrowIfLimitInvalid(limit);
        OrchestratorLog.Read(logger, nameof(TimeOutOverdueAsync), null, null, OrchestratorConsistency.OverdueScan);

        var candidates = await runs.GetOverdueRunsAsync(Now(), limit, ct).ConfigureAwait(false);

        var timedOut = 0;
        foreach (var candidate in candidates)
        {
            // A replica that lags behind the real status makes the compare-and-set fail. The run is skipped now
            // and caught by a later scan. That is accepted: a skipped run is never wrongly timed out.
            var applied = JobRunStatusTransitions.IsAllowed(candidate.Status, JobRunStatus.TimedOut)
                && await runs.TryUpdateStatusAsync(candidate.Key, candidate.Status, JobRunStatus.TimedOut, Now(), null, ct).ConfigureAwait(false);

            if (applied)
            {
                await runs.ReleaseLockAsync(candidate.JobId, candidate.Id, ct).ConfigureAwait(false);
                timedOut++;
            }

            OrchestratorLog.TimeOut(logger, candidate.Id, applied);
        }

        return new TimeOutSummary(candidates.Count, timedOut, candidates.Count - timedOut);
    }

    private async Task<JobRunView?> ReadForDecisionAsync(RunKey run, string operation, CancellationToken ct)
    {
        OrchestratorLog.Read(logger, operation, run.JobId, run.RunId, OrchestratorConsistency.RunDecision);

        return await runs.GetRunAsync(run, OrchestratorConsistency.RunDecision, ct).ConfigureAwait(false);
    }

    private static void ThrowIfLimitInvalid(int limit)
    {
        if (limit is < 1 or > MaxOverdueLimit)
        {
            throw new OrchestratorValidationException("limit", $"limit must be between 1 and {MaxOverdueLimit}.");
        }
    }

    private static StatusEventOutcome ToEventOutcome(StatusReportOutcome outcome) => outcome switch
    {
        StatusReportOutcome.Updated => StatusEventOutcome.Applied,
        StatusReportOutcome.AlreadyInState => StatusEventOutcome.AlreadyApplied,
        StatusReportOutcome.InvalidTransition => StatusEventOutcome.Late,
        StatusReportOutcome.Conflict => StatusEventOutcome.Retry,
        _ => StatusEventOutcome.NotFound,
    };

    private static void ValidateStatusEvent(RunKey run, JobRunStatus status, DateTime startedAt, DateTime? finishedAt)
    {
        if (status is not (JobRunStatus.Running or JobRunStatus.Succeeded or JobRunStatus.Failed))
        {
            throw new OrchestratorValidationException("status", "status must be Running, Succeeded or Failed.");
        }

        if (status != JobRunStatus.Running && finishedAt is null)
        {
            throw new OrchestratorValidationException("finishedAt", "finishedAt is required for a terminal status.");
        }

        RequireUtc("scheduledFor", run.ScheduledFor);
        RequireUtc("startedAt", startedAt);
        if (finishedAt is { } finished)
        {
            RequireUtc("finishedAt", finished);
        }
    }

    private static void RequireUtc(string field, DateTime value)
    {
        if (value.Kind != DateTimeKind.Utc)
        {
            throw new OrchestratorValidationException(field, $"{field} must be UTC.");
        }
    }

    private DateTime Now() => timeProvider.GetUtcNow().UtcDateTime;
}
