using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.Dal.IntegrationTests;

[Collection("orchestrator")]
public class RunStatusTests(AzureSqlFixture fixture, ITestOutputHelper output) : IntegrationTestBase(fixture, output)
{
    private const string RunOutboxSql = """
        SELECT Id, RunId, EventType, Payload, ScheduledEnqueueAt, CreatedAt, ProcessedAt, Attempts
        FROM dbo.JobRunOutbox WHERE RunId = @RunId;
        """;

    [Fact]
    public async Task StatusCas_DoesNotOverwriteTerminal()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var now = Builders.SyntheticNow();
        var run = await ClaimAsync(now, ConcurrencyMode.Concurrent);

        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Pending, JobRunStatus.Running, now.AddSeconds(1), null, Ct));

        // Repeating a call whose target is already reached succeeds without rewriting StartedAt.
        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Pending, JobRunStatus.Running, now.AddSeconds(2), null, Ct));
        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.Succeeded, now.AddSeconds(3), null, Ct));
        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.Succeeded, now.AddSeconds(4), null, Ct));

        // A late timeout or failure report must not overwrite the terminal status.
        Assert.False(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.TimedOut, now.AddSeconds(4), "late", Ct));
        Assert.False(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.Failed, now.AddSeconds(5), "late", Ct));

        var stored = await Fixture.Runs.GetRunAsync(run.Key, ConsistencyLevel.Strong, Ct);
        Assert.NotNull(stored);
        Assert.Equal(JobRunStatus.Succeeded, stored.Status);
        Assert.Equal(now.AddSeconds(1), stored.StartedAt);
        Assert.Equal(now.AddSeconds(3), stored.FinishedAt);
        Assert.Null(stored.ErrorSummary);
    }

    [Fact]
    public async Task Failed_WritesNotifyFailureOutbox()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var now = Builders.SyntheticNow();
        var run = await ClaimAsync(now, ConcurrencyMode.Concurrent);
        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Pending, JobRunStatus.Running, now.AddSeconds(1), null, Ct));

        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.Failed, now.AddSeconds(2), "boom", Ct));

        var message = Assert.Single(await OutboxAsync(run));
        Assert.Equal(RunOutboxEventType.NotifyFailure, message.EventType);
        Assert.Equal(now.AddSeconds(2), message.ScheduledEnqueueAt);
        Assert.Null(message.ProcessedAt);

        var snapshot = await Fixture.Snapshots.GetAsync(run.JobId, ConsistencyLevel.Strong, Ct);
        var payload = JsonSerializer.Deserialize<JobRunFailedPayload>(message.Payload, Json.Default);
        Assert.NotNull(payload);
        Assert.Equal(run.RunId, payload.RunId);
        Assert.Equal(run.JobId, payload.JobId);
        Assert.Equal(snapshot?.UserId, payload.UserId);
        Assert.Equal(run.ScheduledFor, payload.ScheduledFor);
        Assert.Equal(JobRunStatus.Failed, payload.Status);
        Assert.Equal("boom", payload.ErrorSummary);
        Assert.Equal(now.AddSeconds(2), payload.OccurredAt);
    }

    [Fact]
    public async Task TimedOut_WithoutSummary_WritesNotifyFailureOutbox()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var now = Builders.SyntheticNow();
        var run = await ClaimAsync(now, ConcurrencyMode.Concurrent);

        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Pending, JobRunStatus.TimedOut, now.AddSeconds(1), null, Ct));

        var message = Assert.Single(await OutboxAsync(run));
        var payload = JsonSerializer.Deserialize<JobRunFailedPayload>(message.Payload, Json.Default);
        Assert.NotNull(payload);
        Assert.Equal(JobRunStatus.TimedOut, payload.Status);
        Assert.Null(payload.ErrorSummary);
    }

    [Fact]
    public async Task Failed_KeepsStoredSummary_WhenCallerPassesNone()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var now = Builders.SyntheticNow();
        var run = await ClaimAsync(now, ConcurrencyMode.Concurrent);
        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Pending, JobRunStatus.Running, now.AddSeconds(1), "earlier note", Ct));

        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.TimedOut, now.AddSeconds(2), null, Ct));

        var message = Assert.Single(await OutboxAsync(run));
        Assert.Equal("earlier note", JsonSerializer.Deserialize<JobRunFailedPayload>(message.Payload, Json.Default)?.ErrorSummary);
    }

    [Fact]
    public async Task Succeeded_WritesNoOutbox()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var now = Builders.SyntheticNow();
        var run = await ClaimAsync(now, ConcurrencyMode.Concurrent);

        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Pending, JobRunStatus.Running, now.AddSeconds(1), null, Ct));
        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.Succeeded, now.AddSeconds(2), null, Ct));

        Assert.Empty(await OutboxAsync(run));
    }

    [Fact]
    public async Task Failed_Repeated_WritesOneOutboxRow()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var now = Builders.SyntheticNow();
        var run = await ClaimAsync(now, ConcurrencyMode.Concurrent);
        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Pending, JobRunStatus.Running, now.AddSeconds(1), null, Ct));

        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.Failed, now.AddSeconds(2), "boom", Ct));
        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.Failed, now.AddSeconds(3), "boom", Ct));

        // A late timeout of an already failed run changes nothing and notifies nothing.
        Assert.False(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Running, JobRunStatus.TimedOut, now.AddSeconds(4), "late", Ct));

        Assert.Single(await OutboxAsync(run));
    }

    [Fact]
    public async Task ReleaseLock_OnlyOwningRun()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var now = Builders.SyntheticNow();
        var run = await ClaimAsync(now, ConcurrencyMode.Singleton);

        // Not the owner: a no-op, the owner's lock stays.
        await Fixture.Runs.ReleaseLockAsync(run.JobId, Guid.NewGuid(), Ct);
        var stillLocked = await Fixture.Snapshots.GetAsync(run.JobId, ConsistencyLevel.Strong, Ct);
        Assert.NotNull(stillLocked);
        Assert.Equal(run.RunId, stillLocked.CurrentRunId);
        Assert.NotNull(stillLocked.LockedUntil);

        await Fixture.Runs.ReleaseLockAsync(run.JobId, run.RunId, Ct);
        var released = await Fixture.Snapshots.GetAsync(run.JobId, ConsistencyLevel.Strong, Ct);
        Assert.NotNull(released);
        Assert.Null(released.CurrentRunId);
        Assert.Null(released.LockedUntil);

        await Fixture.Runs.ReleaseLockAsync(run.JobId, run.RunId, Ct);
    }

    private async Task<IReadOnlyList<RunOutboxMessage>> OutboxAsync(ClaimedRun run) =>
        await PrimaryDb.QueryAsync<JobOrchestratorDb, RunOutboxMessage>(
            Fixture.ShardFor(run.JobId), RunOutboxSql, new { run.RunId }, Ct);

    private async Task<ClaimedRun> ClaimAsync(DateTime now, ConcurrencyMode mode)
    {
        var snapshot = Builders.DueSnapshot(now, mode);
        Cleaner.TrackSnapshot(snapshot.JobId);
        await Fixture.Snapshots.UpsertAsync(snapshot, Ct);

        var claimed = await Fixture.Runs.ClaimDueJobsAsync(Fixture.Shards.Resolve(snapshot.JobId).ShardId, now, TimeSpan.Zero, 100, TimeSpan.FromMinutes(5), Ct);
        var run = Assert.Single(claimed, c => c.JobId == snapshot.JobId);
        Assert.Equal(JobRunStatus.Pending, run.Status);
        return run;
    }
}
