using Microsoft.Extensions.Logging;
using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace JobScheduler.JobOrchestrator.Tests;

public sealed class RunServiceTests
{
    private readonly IJobRunRepository _repository = Doubles.RunRepository();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeLogger<RunService> _logger = new();
    private readonly RunService _service;

    public RunServiceTests() => _service = new RunService(_repository, _time, _logger);

    private RunKey GivenRun(JobRunStatus status, params JobRunStatus?[] laterReads)
    {
        var key = Runs.Key();
        var later = laterReads.Select(s => s is null ? null : Runs.View(key, s.Value)).ToArray();

        // Each read returns the next item and the last one repeats, like a row that keeps its latest state.
        _repository.GetRunAsync(key, Arg.Any<ConsistencyLevel>(), Arg.Any<CancellationToken>())
            .Returns(Runs.View(key, status), later);

        return key;
    }

    private void GivenUpdateResult(Func<RunKey, bool> result) =>
        _repository.TryUpdateStatusAsync(Arg.Any<RunKey>(), Arg.Any<JobRunStatus>(), Arg.Any<JobRunStatus>(), Arg.Any<DateTime>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => result(call.Arg<RunKey>()));

    private IEnumerable<(JobRunStatus Expected, JobRunStatus Next)> Updates() =>
        _repository.ReceivedArgs(nameof(IJobRunRepository.TryUpdateStatusAsync)).Select(args => ((JobRunStatus)args[1]!, (JobRunStatus)args[2]!));

    private IEnumerable<DateTime> UpdateTimes() =>
        _repository.ReceivedArgs(nameof(IJobRunRepository.TryUpdateStatusAsync)).Select(args => (DateTime)args[3]!);

    private IEnumerable<(Guid JobId, Guid RunId)> Releases() =>
        _repository.ReceivedArgs(nameof(IJobRunRepository.ReleaseLockAsync)).Select(args => ((Guid)args[0]!, (Guid)args[1]!));

    [Fact]
    public async Task ReportStatus_ReadsStrong_BeforeTheCompareAndSet()
    {
        var key = GivenRun(JobRunStatus.Pending);

        await _service.ReportStatusAsync(key, JobRunStatus.Running, null, null, TestContext.Current.CancellationToken);

        await _repository.Received(1).GetRunAsync(key, ConsistencyLevel.Strong, Arg.Any<CancellationToken>());
        Assert.Equal([nameof(IJobRunRepository.GetRunAsync), nameof(IJobRunRepository.TryUpdateStatusAsync)], _repository.CallNames());
    }

    [Fact]
    public async Task ReportStatus_PassesTheStrongReadStatus_AsExpected()
    {
        var key = GivenRun(JobRunStatus.Running);

        await _service.ReportStatusAsync(key, JobRunStatus.Failed, "boom", null, TestContext.Current.CancellationToken);

        await _repository.Received(1).TryUpdateStatusAsync(key, JobRunStatus.Running, JobRunStatus.Failed, Arg.Any<DateTime>(), "boom", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReportStatus_UnknownRun_ReturnsNotFound_WithoutWriting()
    {
        var result = await _service.ReportStatusAsync(Runs.Key(), JobRunStatus.Running, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusReportOutcome.NotFound, result.Outcome);
        Assert.Empty(Updates());
        Assert.Empty(Releases());
    }

    [Theory]
    [InlineData(JobRunStatus.Pending, JobRunStatus.Succeeded)]
    [InlineData(JobRunStatus.Succeeded, JobRunStatus.Running)]
    [InlineData(JobRunStatus.LockFailed, JobRunStatus.Running)]
    public async Task ReportStatus_InvalidTransition_NeverCallsTheCompareAndSet(JobRunStatus current, JobRunStatus next)
    {
        var key = GivenRun(current);

        var result = await _service.ReportStatusAsync(key, next, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusReportOutcome.InvalidTransition, result.Outcome);
        Assert.Equal(current, result.Current);
        Assert.Empty(Updates());
        Assert.Empty(Releases());
    }

    [Theory]
    [InlineData(JobRunStatus.Succeeded)]
    [InlineData(JobRunStatus.Failed)]
    [InlineData(JobRunStatus.Cancelled)]
    [InlineData(JobRunStatus.TimedOut)]
    public async Task ReportStatus_TerminalStatus_ReleasesTheLock(JobRunStatus terminal)
    {
        var key = GivenRun(JobRunStatus.Running);

        var result = await _service.ReportStatusAsync(key, terminal, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusReportOutcome.Updated, result.Outcome);
        Assert.Equal(terminal, result.Current);
        Assert.Equal([(key.JobId, key.RunId)], Releases());
    }

    [Fact]
    public async Task ReportStatus_NonTerminalStatus_DoesNotReleaseTheLock()
    {
        var key = GivenRun(JobRunStatus.Pending);

        var result = await _service.ReportStatusAsync(key, JobRunStatus.Running, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusReportOutcome.Updated, result.Outcome);
        Assert.Empty(Releases());
    }

    [Fact]
    public async Task ReportStatus_CasReturnsFalse_ReturnsConflict_WithTheRereadStatus()
    {
        var key = GivenRun(JobRunStatus.Pending, JobRunStatus.TimedOut);
        GivenUpdateResult(_ => false);

        var result = await _service.ReportStatusAsync(key, JobRunStatus.Running, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusReportOutcome.Conflict, result.Outcome);
        Assert.Equal(JobRunStatus.TimedOut, result.Current);
        await _repository.Received(2).GetRunAsync(key, ConsistencyLevel.Strong, Arg.Any<CancellationToken>());
        Assert.Empty(Releases());
    }

    [Fact]
    public async Task ReportStatus_SameStatus_IsAlreadyInState_WithoutACompareAndSet()
    {
        var key = GivenRun(JobRunStatus.Running);

        var result = await _service.ReportStatusAsync(key, JobRunStatus.Running, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusReportOutcome.AlreadyInState, result.Outcome);
        Assert.Empty(Updates());
        Assert.Empty(Releases());
    }

    [Fact]
    public async Task ReportStatus_RepeatedTerminalStatus_StillReleasesTheLock()
    {
        var key = GivenRun(JobRunStatus.Succeeded);

        var result = await _service.ReportStatusAsync(key, JobRunStatus.Succeeded, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusReportOutcome.AlreadyInState, result.Outcome);
        Assert.Empty(Updates());
        Assert.Equal([(key.JobId, key.RunId)], Releases());
    }

    private static readonly DateTime StartedAt = new(2030, 1, 1, 11, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime FinishedAt = new(2030, 1, 1, 11, 0, 5, DateTimeKind.Utc);

    [Fact]
    public async Task ReportStatus_WithOccurredAt_StampsThatTime()
    {
        var key = GivenRun(JobRunStatus.Pending);

        await _service.ReportStatusAsync(key, JobRunStatus.Running, null, StartedAt, TestContext.Current.CancellationToken);

        Assert.Equal([StartedAt], UpdateTimes());
    }

    [Fact]
    public async Task ReportStatus_WithoutOccurredAt_StampsNow()
    {
        var key = GivenRun(JobRunStatus.Pending);

        await _service.ReportStatusAsync(key, JobRunStatus.Running, null, null, TestContext.Current.CancellationToken);

        Assert.Equal([_time.GetUtcNow().UtcDateTime], UpdateTimes());
    }

    [Fact]
    public async Task ApplyStatusEvent_Running_OnPending_Applies()
    {
        var key = GivenRun(JobRunStatus.Pending);

        var outcome = await _service.ApplyStatusEventAsync(key, JobRunStatus.Running, StartedAt, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.Applied, outcome);
        Assert.Equal([(JobRunStatus.Pending, JobRunStatus.Running)], Updates());
        Assert.Equal([StartedAt], UpdateTimes());
        Assert.Empty(Releases());
    }

    [Fact]
    public async Task ApplyStatusEvent_Running_OnRunning_IsAlreadyApplied()
    {
        var key = GivenRun(JobRunStatus.Running);

        var outcome = await _service.ApplyStatusEventAsync(key, JobRunStatus.Running, StartedAt, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.AlreadyApplied, outcome);
        Assert.Empty(Updates());
    }

    [Fact]
    public async Task ApplyStatusEvent_Running_OnSucceeded_IsLate()
    {
        var key = GivenRun(JobRunStatus.Succeeded);

        var outcome = await _service.ApplyStatusEventAsync(key, JobRunStatus.Running, StartedAt, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.Late, outcome);
        Assert.Empty(Updates());
    }

    [Fact]
    public async Task ApplyStatusEvent_Succeeded_OnPending_MovesThroughRunning()
    {
        var key = GivenRun(JobRunStatus.Pending, JobRunStatus.Running);

        var outcome = await _service.ApplyStatusEventAsync(key, JobRunStatus.Succeeded, StartedAt, FinishedAt, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.Applied, outcome);
        Assert.Equal([(JobRunStatus.Pending, JobRunStatus.Running), (JobRunStatus.Running, JobRunStatus.Succeeded)], Updates());
        Assert.Equal([StartedAt, FinishedAt], UpdateTimes());
        Assert.Equal([(key.JobId, key.RunId)], Releases());
    }

    [Fact]
    public async Task ApplyStatusEvent_Failed_OnRunning_PassesTheSummary()
    {
        var key = GivenRun(JobRunStatus.Running);

        var outcome = await _service.ApplyStatusEventAsync(key, JobRunStatus.Failed, StartedAt, FinishedAt, "boom", TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.Applied, outcome);
        Assert.Equal([(JobRunStatus.Running, JobRunStatus.Failed)], Updates());
        await _repository.Received(1).TryUpdateStatusAsync(key, JobRunStatus.Running, JobRunStatus.Failed, FinishedAt, "boom", Arg.Any<CancellationToken>());
        Assert.Equal([(key.JobId, key.RunId)], Releases());
    }

    [Fact]
    public async Task ApplyStatusEvent_Succeeded_Repeated_IsAlreadyApplied_AndReleasesTheLock()
    {
        var key = GivenRun(JobRunStatus.Succeeded);

        var outcome = await _service.ApplyStatusEventAsync(key, JobRunStatus.Succeeded, StartedAt, FinishedAt, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.AlreadyApplied, outcome);
        Assert.Empty(Updates());
        Assert.Equal([(key.JobId, key.RunId)], Releases());
    }

    [Fact]
    public async Task ApplyStatusEvent_Succeeded_OnTimedOut_IsLate()
    {
        var key = GivenRun(JobRunStatus.TimedOut);

        var outcome = await _service.ApplyStatusEventAsync(key, JobRunStatus.Succeeded, StartedAt, FinishedAt, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.Late, outcome);
        Assert.Empty(Updates());
        Assert.Empty(Releases());
    }

    [Fact]
    public async Task ApplyStatusEvent_ConflictInTheFirstStep_IsRetry()
    {
        var key = GivenRun(JobRunStatus.Pending, JobRunStatus.TimedOut);
        GivenUpdateResult(_ => false);

        var outcome = await _service.ApplyStatusEventAsync(key, JobRunStatus.Succeeded, StartedAt, FinishedAt, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.Retry, outcome);
        Assert.Single(Updates());
    }

    [Fact]
    public async Task ApplyStatusEvent_ConflictInTheSecondStep_IsRetry()
    {
        // Reads: step 1 sees Running, step 2 sees Running, then the re-read after the failed compare-and-set.
        var key = GivenRun(JobRunStatus.Running, JobRunStatus.Running, JobRunStatus.TimedOut);
        GivenUpdateResult(_ => false);

        var outcome = await _service.ApplyStatusEventAsync(key, JobRunStatus.Succeeded, StartedAt, FinishedAt, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.Retry, outcome);
        Assert.Equal([(JobRunStatus.Running, JobRunStatus.Succeeded)], Updates());
    }

    [Theory]
    [InlineData(JobRunStatus.Running)]
    [InlineData(JobRunStatus.Succeeded)]
    public async Task ApplyStatusEvent_UnknownRun_IsNotFound(JobRunStatus status)
    {
        var outcome = await _service.ApplyStatusEventAsync(
            Runs.Key(), status, StartedAt, status == JobRunStatus.Running ? null : FinishedAt, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusEventOutcome.NotFound, outcome);
        Assert.Empty(Updates());
        Assert.Empty(Releases());
    }

    public static TheoryData<JobRunStatus, DateTimeKind, DateTime?, string> InvalidEvents => new()
    {
        { JobRunStatus.Cancelled, DateTimeKind.Utc, FinishedAt, "status" },
        { JobRunStatus.Pending, DateTimeKind.Utc, null, "status" },
        { JobRunStatus.Succeeded, DateTimeKind.Utc, null, "finishedAt" },
        { JobRunStatus.Failed, DateTimeKind.Utc, null, "finishedAt" },
        { JobRunStatus.Running, DateTimeKind.Local, null, "startedAt" },
        { JobRunStatus.Running, DateTimeKind.Unspecified, null, "startedAt" },
        { JobRunStatus.Succeeded, DateTimeKind.Utc, DateTime.SpecifyKind(FinishedAt, DateTimeKind.Unspecified), "finishedAt" },
    };

    [Theory]
    [MemberData(nameof(InvalidEvents))]
    public async Task ApplyStatusEvent_InvalidInput_IsAValidationError_WithoutTouchingTheRepository(
        JobRunStatus status, DateTimeKind startedKind, DateTime? finishedAt, string field)
    {
        var key = Runs.Key();

        var ex = await Assert.ThrowsAsync<OrchestratorValidationException>(() => _service.ApplyStatusEventAsync(
            key, status, DateTime.SpecifyKind(StartedAt, startedKind), finishedAt, null, TestContext.Current.CancellationToken));

        Assert.Contains(field, ex.Errors.Keys);
        Assert.Empty(_repository.CallNames());
    }

    [Fact]
    public async Task ApplyStatusEvent_NonUtcScheduledFor_IsAValidationError()
    {
        var key = Runs.Key() with { ScheduledFor = DateTime.SpecifyKind(Runs.ScheduledFor, DateTimeKind.Unspecified) };

        var ex = await Assert.ThrowsAsync<OrchestratorValidationException>(() => _service.ApplyStatusEventAsync(
            key, JobRunStatus.Running, StartedAt, null, null, TestContext.Current.CancellationToken));

        Assert.Contains("scheduledFor", ex.Errors.Keys);
        Assert.Empty(_repository.CallNames());
    }

    [Fact]
    public async Task GetRun_ReadsEventual_AndLogs3001()
    {
        var key = Runs.Key();

        await _service.GetRunAsync(key, TestContext.Current.CancellationToken);

        await _repository.Received(1).GetRunAsync(key, ConsistencyLevel.Eventual, Arg.Any<CancellationToken>());
        Assert.Equal([nameof(IJobRunRepository.GetRunAsync)], _repository.CallNames());
        var entry = Assert.Single(_logger.Collector.GetSnapshot());
        Assert.Equal(3001, entry.Id.Id);
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.Contains("consistency=Eventual", entry.Message);
    }

    [Fact]
    public async Task ReportStatus_Logs3001_WithStrong()
    {
        var key = GivenRun(JobRunStatus.Pending);

        await _service.ReportStatusAsync(key, JobRunStatus.Running, null, null, TestContext.Current.CancellationToken);

        var entry = Assert.Single(_logger.Collector.GetSnapshot());
        Assert.Equal(3001, entry.Id.Id);
        Assert.Contains("consistency=Strong", entry.Message);
        Assert.Contains($"run={key.RunId}", entry.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public async Task GetHistory_TakeOutOfRange_IsAValidationError(int take)
    {
        var ex = await Assert.ThrowsAsync<OrchestratorValidationException>(
            () => _service.GetHistoryAsync(Guid.NewGuid(), take, null, TestContext.Current.CancellationToken));

        Assert.Contains("take", ex.Errors.Keys);
        Assert.DoesNotContain(nameof(IJobRunRepository.GetRunHistoryAsync), _repository.CallNames());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public async Task OverdueReads_LimitOutOfRange_AreValidationErrors(int limit)
    {
        await Assert.ThrowsAsync<OrchestratorValidationException>(
            () => _service.GetOverdueAsync(limit, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<OrchestratorValidationException>(
            () => _service.TimeOutOverdueAsync(limit, TestContext.Current.CancellationToken));

        Assert.Empty(_repository.CallNames());
    }

    [Fact]
    public async Task GetHistory_PassesTakeThrough()
    {
        var jobId = Guid.NewGuid();
        _repository.GetRunHistoryAsync(jobId, 20, null, Arg.Any<CancellationToken>())
            .Returns([Runs.View(new RunKey(Guid.NewGuid(), jobId, Runs.ScheduledFor), JobRunStatus.Succeeded)]);

        var history = await _service.GetHistoryAsync(jobId, 20, null, TestContext.Current.CancellationToken);

        Assert.Single(history);
    }

    [Fact]
    public async Task GetHistory_MaxTake_IsAccepted()
    {
        var jobId = Guid.NewGuid();

        await _service.GetHistoryAsync(jobId, 1000, null, TestContext.Current.CancellationToken);

        await _repository.Received(1).GetRunHistoryAsync(jobId, 1000, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetHistory_PassesBeforeThrough()
    {
        var jobId = Guid.NewGuid();
        var before = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        _repository.GetRunHistoryAsync(jobId, 20, before, Arg.Any<CancellationToken>())
            .Returns([Runs.View(new RunKey(Guid.NewGuid(), jobId, before.AddMinutes(-1)), JobRunStatus.Succeeded)]);

        var history = await _service.GetHistoryAsync(jobId, 20, before, TestContext.Current.CancellationToken);

        Assert.Single(history);
        await _repository.Received(1).GetRunHistoryAsync(jobId, 20, before, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TimeOut_ReleasesTheLock_OnlyForSuccessfulCompareAndSets()
    {
        var applied = Runs.View(Runs.Key(), JobRunStatus.Running);
        var stale = Runs.View(Runs.Key(), JobRunStatus.Pending);
        var alsoApplied = Runs.View(Runs.Key(), JobRunStatus.Pending);
        _repository.GetOverdueRunsAsync(Arg.Any<DateTime>(), 100, Arg.Any<CancellationToken>()).Returns([applied, stale, alsoApplied]);
        GivenUpdateResult(key => key != stale.Key);

        var summary = await _service.TimeOutOverdueAsync(100, TestContext.Current.CancellationToken);

        Assert.Equal(new TimeOutSummary(3, 2, 1), summary);
        Assert.Equal([(applied.JobId, applied.Id), (alsoApplied.JobId, alsoApplied.Id)], Releases());
        Assert.All(Updates(), u => Assert.Equal(JobRunStatus.TimedOut, u.Next));
        Assert.Equal([JobRunStatus.Running, JobRunStatus.Pending, JobRunStatus.Pending], Updates().Select(u => u.Expected));
    }

    [Fact]
    public async Task TimeOut_LogsOneInformationEntry_PerOutcome()
    {
        var applied = Runs.View(Runs.Key(), JobRunStatus.Running);
        var stale = Runs.View(Runs.Key(), JobRunStatus.Running);
        _repository.GetOverdueRunsAsync(Arg.Any<DateTime>(), 100, Arg.Any<CancellationToken>()).Returns([applied, stale]);
        GivenUpdateResult(key => key == applied.Key);

        await _service.TimeOutOverdueAsync(100, TestContext.Current.CancellationToken);

        var outcomes = _logger.Collector.GetSnapshot().Where(e => e.Id.Id == 3002).ToList();
        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, e => Assert.Equal(LogLevel.Information, e.Level));
        Assert.Equal($"TimeOut run={applied.Id} result=TimedOut", outcomes[0].Message);
        Assert.Equal($"TimeOut run={stale.Id} result=Skipped", outcomes[1].Message);
    }

    [Fact]
    public async Task TimeOut_StampsNow()
    {
        var overdue = Runs.View(Runs.Key(), JobRunStatus.Running);
        _repository.GetOverdueRunsAsync(Arg.Any<DateTime>(), 100, Arg.Any<CancellationToken>()).Returns([overdue]);

        await _service.TimeOutOverdueAsync(100, TestContext.Current.CancellationToken);

        Assert.Equal([_time.GetUtcNow().UtcDateTime], UpdateTimes());
    }

    [Fact]
    public async Task TimeOut_WithoutCandidates_DoesNothing()
    {
        var summary = await _service.TimeOutOverdueAsync(100, TestContext.Current.CancellationToken);

        Assert.Equal(new TimeOutSummary(0, 0, 0), summary);
        Assert.Equal([nameof(IJobRunRepository.GetOverdueRunsAsync)], _repository.CallNames());
    }
}
