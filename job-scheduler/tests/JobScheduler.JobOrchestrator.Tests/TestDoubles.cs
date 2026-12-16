using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.Dal.Sharding;
using NSubstitute;

namespace JobScheduler.JobOrchestrator.Tests;

internal static class Doubles
{
    // Explicit defaults: a bare substitute would hand back auto-substituted lists instead of empty ones.
    public static IJobRunRepository RunRepository()
    {
        var runs = Substitute.For<IJobRunRepository>();
        runs.ClaimDueJobsAsync(default, default, default, default, default, default).ReturnsForAnyArgs<IReadOnlyList<ClaimedRun>>([]);
        runs.GetOverdueRunsAsync(default, default, default).ReturnsForAnyArgs<IReadOnlyList<JobRunView>>([]);
        runs.GetRunHistoryAsync(default, default, default, default).ReturnsForAnyArgs<IReadOnlyList<JobRunView>>([]);
        runs.TryUpdateStatusAsync(default, default, default, default, default, default).ReturnsForAnyArgs(true);
        runs.GetRunAsync(default, default, default).ReturnsForAnyArgs((JobRunView?)null);
        return runs;
    }

    public static IJobScheduleSnapshotRepository SnapshotRepository()
    {
        var snapshots = Substitute.For<IJobScheduleSnapshotRepository>();
        snapshots.UpsertAsync(default!, default).ReturnsForAnyArgs(SnapshotUpsertResult.Inserted);
        snapshots.GetAsync(default, default, default).ReturnsForAnyArgs((JobScheduleSnapshot?)null);
        return snapshots;
    }

    // The substitute's calls in order, for tests that assert on ordering or on "nothing was called".
    public static IEnumerable<string> CallNames(this object substitute) =>
        substitute.ReceivedCalls().Select(call => call.GetMethodInfo().Name);

    public static IEnumerable<object?[]> ReceivedArgs(this object substitute, string method) =>
        substitute.ReceivedCalls().Where(call => call.GetMethodInfo().Name == method).Select(call => call.GetArguments());
}

internal sealed class FakeShardedFactory : IShardedSqlConnectionFactory
{
    public ShardMap Map { get; } = ShardMap.Create(new JobSchedulerDalOptions
    {
        JobOrchestratorShards =
        [
            new ShardOptions { ShardId = 0, ConnectionString = "secret-0", FirstBucket = 0, LastBucket = 31 },
            new ShardOptions { ShardId = 1, ConnectionString = "secret-1", FirstBucket = 32, LastBucket = 63 },
        ],
    });

    public ShardRoute Resolve(Guid jobId) => ShardResolver.Resolve(Map, jobId);

    public ISqlConnectionFactory<JobOrchestratorDb> ForShard(int shardId) => throw new NotSupportedException();
}

internal static class Runs
{
    public static readonly DateTime ScheduledFor = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static RunKey Key(Guid? runId = null) => new(runId ?? Guid.NewGuid(), Guid.NewGuid(), ScheduledFor);

    public static JobRunView View(RunKey key, JobRunStatus status) => new()
    {
        Id = key.RunId,
        JobId = key.JobId,
        ScheduledFor = key.ScheduledFor,
        Status = status,
        CreatedAt = ScheduledFor,
    };
}
