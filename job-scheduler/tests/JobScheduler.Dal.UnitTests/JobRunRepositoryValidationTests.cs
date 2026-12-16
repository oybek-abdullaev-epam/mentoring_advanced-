using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.Dal.Sharding;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace JobScheduler.Dal.UnitTests;

public class JobRunRepositoryValidationTests
{
    private sealed class ConnectionRequestedException : Exception;

    private sealed class ThrowingConnectionFactory : ISqlConnectionFactory<JobOrchestratorDb>
    {
        private int _openCalls;

        public int OpenCalls => _openCalls;

        public Task<SqlConnection> OpenAsync(DbRole role, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _openCalls);
            throw new ConnectionRequestedException();
        }

        public Task<T> ExecuteAsync<T>(DbRole role, Func<SqlConnection, int, CancellationToken, Task<T>> operation, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _openCalls);
            throw new ConnectionRequestedException();
        }
    }

    // Two shards (buckets 0-31 and 32-63). Every known shard shares one counting factory.
    private sealed class ThrowingShardedFactory(ThrowingConnectionFactory inner) : IShardedSqlConnectionFactory
    {
        public ShardMap Map { get; } = ShardMap.Create(new JobSchedulerDalOptions
        {
            JobOrchestratorShards =
            [
                new ShardOptions { ShardId = 0, ConnectionString = "Server=a;Database=s0;", FirstBucket = 0, LastBucket = 31 },
                new ShardOptions { ShardId = 1, ConnectionString = "Server=a;Database=s1;", FirstBucket = 32, LastBucket = 63 },
            ],
        });

        public ShardRoute Resolve(Guid jobId) => ShardResolver.Resolve(Map, jobId);

        public ISqlConnectionFactory<JobOrchestratorDb> ForShard(int shardId) =>
            Map.ShardIds.Contains(shardId) ? inner : throw new ArgumentOutOfRangeException(nameof(shardId));
    }

    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(15);

    private static (JobRunRepository Repository, ThrowingConnectionFactory Factory) Create(ILogger<JobRunRepository>? logger = null)
    {
        var factory = new ThrowingConnectionFactory();
        return (new JobRunRepository(new ThrowingShardedFactory(factory), TimeProvider.System, logger ?? NullLogger<JobRunRepository>.Instance), factory);
    }

    private static readonly DateTime LocalTime = DateTime.SpecifyKind(Now, DateTimeKind.Local);

    private static RunKey Key(DateTime? scheduledFor = null) => new(Guid.NewGuid(), Guid.NewGuid(), scheduledFor ?? Now);

    public static TheoryData<JobRunStatus, JobRunStatus> DisallowedTransitions => new()
    {
        { JobRunStatus.Pending, JobRunStatus.Succeeded },
        { JobRunStatus.Pending, JobRunStatus.Failed },
        { JobRunStatus.Running, JobRunStatus.Pending },
        { JobRunStatus.Succeeded, JobRunStatus.Running },
        { JobRunStatus.Failed, JobRunStatus.Succeeded },
        { JobRunStatus.LockFailed, JobRunStatus.Running },
        { JobRunStatus.Running, JobRunStatus.Running },
    };

    [Theory]
    [MemberData(nameof(DisallowedTransitions))]
    public async Task TryUpdateStatus_DisallowedTransition_Throws_BeforeOpeningConnection(JobRunStatus expected, JobRunStatus next)
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repository.TryUpdateStatusAsync(Key(), expected, next, Now, null, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Fact]
    public async Task TryUpdateStatus_AllowedTransition_ReachesTheConnection()
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() =>
            repository.TryUpdateStatusAsync(Key(), JobRunStatus.Pending, JobRunStatus.Running, Now, null, CancellationToken.None));

        Assert.Equal(1, factory.OpenCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    public async Task ClaimDueJobs_BatchSizeOutOfRange_Throws_BeforeOpeningConnection(int batchSize)
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repository.ClaimDueJobsAsync(0, Now, TimeSpan.Zero, batchSize, Lease, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-60)]
    public async Task ClaimDueJobs_NonPositiveLease_Throws_BeforeOpeningConnection(int leaseSeconds)
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repository.ClaimDueJobsAsync(0, Now, TimeSpan.Zero, 10, TimeSpan.FromSeconds(leaseSeconds), CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-60)]
    public async Task ClaimDueJobs_NegativeLookAhead_Throws_BeforeOpeningConnection(int lookAheadSeconds)
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repository.ClaimDueJobsAsync(0, Now, TimeSpan.FromSeconds(lookAheadSeconds), 10, Lease, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Fact]
    public async Task ClaimDueJobs_PositiveLookAhead_ReachesTheConnection()
    {
        var (repository, _) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() =>
            repository.ClaimDueJobsAsync(0, Now, TimeSpan.FromMinutes(1), 10, Lease, CancellationToken.None));
    }

    [Fact]
    public async Task ClaimDueJobs_LocalUtcNow_Throws_BeforeOpeningConnection()
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            repository.ClaimDueJobsAsync(0, DateTime.SpecifyKind(Now, DateTimeKind.Local), TimeSpan.Zero, 10, Lease, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Fact]
    public async Task ClaimDueJobs_UnspecifiedUtcNow_ReachesTheConnection()
    {
        var (repository, _) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() =>
            repository.ClaimDueJobsAsync(0, DateTime.SpecifyKind(Now, DateTimeKind.Unspecified), TimeSpan.Zero, 10, Lease, CancellationToken.None));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task ClaimDueJobs_BoundaryBatchSize_ReachesTheConnection(int batchSize)
    {
        var (repository, _) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() =>
            repository.ClaimDueJobsAsync(0, Now, TimeSpan.Zero, batchSize, Lease, CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    public async Task GetRunHistory_TakeOutOfRange_Throws_BeforeOpeningConnection(int take)
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repository.GetRunHistoryAsync(Guid.NewGuid(), take, null, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task GetRunHistory_BoundaryTake_ReachesTheConnection(int take)
    {
        var (repository, _) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() =>
            repository.GetRunHistoryAsync(Guid.NewGuid(), take, null, CancellationToken.None));
    }

    [Fact]
    public async Task GetRunHistory_LocalBefore_Throws_BeforeOpeningConnection()
    {
        var (repository, factory) = Create();
        var before = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            repository.GetRunHistoryAsync(Guid.NewGuid(), 20, before, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Fact]
    public async Task GetRunHistory_UtcBefore_ReachesTheConnection()
    {
        var (repository, _) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() =>
            repository.GetRunHistoryAsync(Guid.NewGuid(), 20, Now, CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    public async Task GetOverdueRuns_LimitOutOfRange_Throws_BeforeOpeningConnection(int limit)
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repository.GetOverdueRunsAsync(Now, limit, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task GetOverdueRuns_BoundaryLimit_ReachesTheConnection(int limit)
    {
        var (repository, _) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() =>
            repository.GetOverdueRunsAsync(Now, limit, CancellationToken.None));
    }

    [Fact]
    public async Task GetPendingRunOutbox_NonPositiveBatchSize_Throws_BeforeOpeningConnection()
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repository.GetPendingRunOutboxAsync(0, 0, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Fact]
    public async Task GetPendingRunOutbox_LogsAFixedDecision()
    {
        var logger = new FakeLogger<JobRunRepository>();
        var (repository, _) = Create(logger);

        await Assert.ThrowsAsync<ConnectionRequestedException>(() => repository.GetPendingRunOutboxAsync(0, 10, CancellationToken.None));

        var entry = Assert.Single(logger.Collector.GetSnapshot(), e => e.Id.Id == 1006);
        Assert.Equal("GetPendingRunOutboxAsync consistency requested=Strong effective=Strong reason=fixed role=ReadWrite key=-", entry.Message);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(7)]
    public async Task UnknownShardId_IsRejected_BeforeOpeningConnection(int shardId)
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.ClaimDueJobsAsync(shardId, Now, TimeSpan.Zero, 10, Lease, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.GetPendingRunOutboxAsync(shardId, 10, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.MarkRunOutboxProcessedAsync(shardId, Guid.NewGuid(), Now, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task KnownShardId_ReachesTheConnection(int shardId)
    {
        var (repository, _) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() => repository.ClaimDueJobsAsync(shardId, Now, TimeSpan.Zero, 10, Lease, CancellationToken.None));
        await Assert.ThrowsAsync<ConnectionRequestedException>(() => repository.GetPendingRunOutboxAsync(shardId, 10, CancellationToken.None));
        await Assert.ThrowsAsync<ConnectionRequestedException>(() => repository.MarkRunOutboxProcessedAsync(shardId, Guid.NewGuid(), Now, CancellationToken.None));
    }

    [Fact]
    public async Task LocalScheduledFor_InARunKey_IsRejected_BeforeOpeningConnection()
    {
        var (repository, factory) = Create();
        var key = Key(LocalTime);

        await Assert.ThrowsAsync<ArgumentException>(() => repository.TryUpdateStatusAsync(key, JobRunStatus.Pending, JobRunStatus.Running, Now, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.GetRunAsync(key, ConsistencyLevel.Strong, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SetServiceBusSequenceNumberAsync(key, 1, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Fact]
    public async Task LocalCreatedAt_IsRejected_BeforeOpeningConnection()
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => repository.MarkRunOutboxProcessedAsync(0, Guid.NewGuid(), LocalTime, CancellationToken.None));

        Assert.Equal(0, factory.OpenCalls);
    }

    [Fact]
    public async Task RunKeyOperations_ReachTheConnection()
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() => repository.GetRunAsync(Key(), ConsistencyLevel.Eventual, CancellationToken.None));
        await Assert.ThrowsAsync<ConnectionRequestedException>(() => repository.SetServiceBusSequenceNumberAsync(Key(), 1, CancellationToken.None));
        await Assert.ThrowsAsync<ConnectionRequestedException>(() => repository.ReleaseLockAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(3, factory.OpenCalls);
    }

    [Fact]
    public async Task GetRun_ReadAfterWrite_IsRejected_BeforeOpeningConnection()
    {
        var (repository, factory) = Create();

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.GetRunAsync(Key(), ConsistencyLevel.ReadAfterWrite, CancellationToken.None));

        Assert.Equal("requested", ex.ParamName);
        Assert.Equal(0, factory.OpenCalls);
    }

    [Fact]
    public async Task SnapshotGet_ReadAfterWrite_IsRejected_BeforeOpeningConnection()
    {
        var factory = new ThrowingConnectionFactory();
        var snapshots = new JobScheduleSnapshotRepository(new ThrowingShardedFactory(factory), NullLogger<JobScheduleSnapshotRepository>.Instance);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => snapshots.GetAsync(Guid.NewGuid(), ConsistencyLevel.ReadAfterWrite, CancellationToken.None));
        await Assert.ThrowsAsync<ConnectionRequestedException>(() => snapshots.GetAsync(Guid.NewGuid(), ConsistencyLevel.Eventual, CancellationToken.None));

        Assert.Equal(1, factory.OpenCalls);
    }

    [Fact]
    public async Task GetOverdueRuns_AsksEveryShard()
    {
        var (repository, factory) = Create();

        await Assert.ThrowsAsync<ConnectionRequestedException>(() => repository.GetOverdueRunsAsync(Now, 10, CancellationToken.None));

        Assert.Equal(2, factory.OpenCalls);
    }
}
