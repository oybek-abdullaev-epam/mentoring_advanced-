using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.JobOrchestrator.Tests;

internal sealed class FakeSnapshotService : ISnapshotService
{
    public List<JobSnapshotPayload> Upserts { get; } = [];

    public Task<SnapshotUpsertResult> UpsertAsync(JobSnapshotPayload payload, CancellationToken ct)
    {
        Upserts.Add(payload);
        return Task.FromResult(SnapshotUpsertResult.Inserted);
    }

    public Task<JobScheduleSnapshot?> GetAsync(Guid jobId, CancellationToken ct) => Task.FromResult<JobScheduleSnapshot?>(null);
}

internal sealed class FakeSchedulerService : ISchedulerService
{
    public Task<IReadOnlyList<ClaimedRun>> ClaimAsync(int shardId, CancellationToken ct) =>
        shardId == 0 ? Task.FromResult<IReadOnlyList<ClaimedRun>>([]) : throw new ShardNotFoundException(shardId);

    public IReadOnlyList<ShardInfo> GetShards() => [new ShardInfo(0, 0, 63)];
}

internal sealed class FakeRunService : IRunService
{
    public StatusReportResult Report { get; set; } = new(StatusReportOutcome.Updated, JobRunStatus.Running);

    public RunKey? LastReported { get; private set; }

    public RunKey? LastRead { get; private set; }

    public int? LastHistoryTake { get; private set; }

    public DateTime? LastHistoryBefore { get; private set; }

    public int HistoryCalls { get; private set; }

    public IReadOnlyList<JobRunView> HistoryRuns { get; set; } = [];

    public Task<StatusReportResult> ReportStatusAsync(RunKey run, JobRunStatus next, string? errorSummary, DateTime? occurredAt, CancellationToken ct)
    {
        LastReported = run;
        return Task.FromResult(Report);
    }

    public Task<StatusEventOutcome> ApplyStatusEventAsync(
        RunKey run, JobRunStatus status, DateTime startedAt, DateTime? finishedAt, string? errorSummary, CancellationToken ct) =>
        Task.FromResult(StatusEventOutcome.Applied);

    public Task<JobRunView?> GetRunAsync(RunKey run, CancellationToken ct)
    {
        LastRead = run;
        return Task.FromResult<JobRunView?>(null);
    }

    public Task<IReadOnlyList<JobRunView>> GetHistoryAsync(Guid jobId, int take, DateTime? before, CancellationToken ct)
    {
        HistoryCalls++;
        LastHistoryTake = take;
        LastHistoryBefore = before;
        return take is < 1 or > 1000
            ? throw new OrchestratorValidationException("take", "out of range")
            : Task.FromResult(HistoryRuns);
    }

    public Task<IReadOnlyList<JobRunView>> GetOverdueAsync(int limit, CancellationToken ct) => Task.FromResult<IReadOnlyList<JobRunView>>([]);

    public Task<TimeOutSummary> TimeOutOverdueAsync(int limit, CancellationToken ct) => Task.FromResult(new TimeOutSummary(2, 1, 1));
}
