using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Consistency;
using JobScheduler.Dal.JobDetails;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace JobScheduler.Dal.UnitTests;

public class JobRepositoryConsistencyTests
{
    private sealed class RoleRequestedException(DbRole role) : Exception
    {
        public DbRole Role { get; } = role;
    }

    private sealed class RoleRecordingFactory : ISqlConnectionFactory<JobDetailsDb>
    {
        public Task<SqlConnection> OpenAsync(DbRole role, CancellationToken ct = default) => throw new RoleRequestedException(role);

        public Task<T> ExecuteAsync<T>(DbRole role, Func<SqlConnection, int, CancellationToken, Task<T>> operation, CancellationToken ct = default) =>
            throw new RoleRequestedException(role);
    }

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly FakeLogger<JobRepository> _logger = new();
    private readonly MemoryReadAfterWriteTracker _tracker;
    private readonly JobRepository _repository;

    public JobRepositoryConsistencyTests()
    {
        _tracker = new MemoryReadAfterWriteTracker(new MemoryCache(new MemoryCacheOptions()), Options.Create(new JobSchedulerDalOptions()), _time);
        _repository = new JobRepository(new RoleRecordingFactory(), _tracker, _time, _logger);
    }

    private static async Task<DbRole> RoleOf(Func<Task> read) => (await Assert.ThrowsAsync<RoleRequestedException>(read)).Role;

    [Fact]
    public async Task GetJob_ReadAfterWrite_InCooldown_UsesThePrimary()
    {
        var jobId = Guid.NewGuid();
        _tracker.TrackWrite(ReadAfterWriteKeys.Job(jobId));

        Assert.Equal(DbRole.ReadWrite, await RoleOf(() => _repository.GetJobAsync(jobId, ConsistencyLevel.ReadAfterWrite)));
    }

    [Fact]
    public async Task GetJob_ReadAfterWrite_AfterTheCooldown_UsesTheSecondary()
    {
        var jobId = Guid.NewGuid();
        _tracker.TrackWrite(ReadAfterWriteKeys.Job(jobId));
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(DbRole.ReadOnly, await RoleOf(() => _repository.GetJobAsync(jobId, ConsistencyLevel.ReadAfterWrite)));
    }

    [Fact]
    public async Task GetJob_ReadAfterWrite_OtherJobsWriteDoesNotCount()
    {
        _tracker.TrackWrite(ReadAfterWriteKeys.Job(Guid.NewGuid()));

        Assert.Equal(DbRole.ReadOnly, await RoleOf(() => _repository.GetJobAsync(Guid.NewGuid(), ConsistencyLevel.ReadAfterWrite)));
    }

    [Fact]
    public async Task ListJobs_ReadAfterWrite_InCooldown_UsesThePrimary()
    {
        var userId = Guid.NewGuid();
        _tracker.TrackWrite(ReadAfterWriteKeys.User(userId));

        Assert.Equal(DbRole.ReadWrite, await RoleOf(() => _repository.ListJobsByUserAsync(userId, ConsistencyLevel.ReadAfterWrite)));
    }

    [Fact]
    public async Task ListJobs_ReadAfterWrite_WithoutAWrite_UsesTheSecondary() =>
        Assert.Equal(DbRole.ReadOnly, await RoleOf(() => _repository.ListJobsByUserAsync(Guid.NewGuid(), ConsistencyLevel.ReadAfterWrite)));

    [Fact]
    public async Task ListJobs_ReadAfterWrite_JobKeyDoesNotCountForTheUserList()
    {
        _tracker.TrackWrite(ReadAfterWriteKeys.Job(Guid.NewGuid()));

        Assert.Equal(DbRole.ReadOnly, await RoleOf(() => _repository.ListJobsByUserAsync(Guid.NewGuid(), ConsistencyLevel.ReadAfterWrite)));
    }

    [Fact]
    public async Task Strong_UsesThePrimary_AndEventual_TheSecondary()
    {
        Assert.Equal(DbRole.ReadWrite, await RoleOf(() => _repository.GetJobAsync(Guid.NewGuid(), ConsistencyLevel.Strong)));
        Assert.Equal(DbRole.ReadOnly, await RoleOf(() => _repository.GetJobAsync(Guid.NewGuid(), ConsistencyLevel.Eventual)));
        Assert.Equal(DbRole.ReadWrite, await RoleOf(() => _repository.ListJobsByUserAsync(Guid.NewGuid(), ConsistencyLevel.Strong)));
        Assert.Equal(DbRole.ReadOnly, await RoleOf(() => _repository.ListJobsByUserAsync(Guid.NewGuid(), ConsistencyLevel.Eventual)));
    }

    [Fact]
    public async Task EveryRead_LogsTheDecision_BeforeTheQuery()
    {
        var userId = Guid.NewGuid();
        _tracker.TrackWrite(ReadAfterWriteKeys.User(userId));

        await RoleOf(() => _repository.ListJobsByUserAsync(userId, ConsistencyLevel.ReadAfterWrite));

        var entry = Assert.Single(_logger.Collector.GetSnapshot(), e => e.Id.Id == 1006);
        Assert.Equal(
            $"ListJobsByUserAsync consistency requested=ReadAfterWrite effective=Strong reason=recent-write role=ReadWrite key={ReadAfterWriteKeys.User(userId)}",
            entry.Message);
    }

    [Fact]
    public async Task PendingOutbox_LogsAFixedDecision()
    {
        await RoleOf(() => _repository.GetPendingOutboxAsync(10, CancellationToken.None));

        var entry = Assert.Single(_logger.Collector.GetSnapshot(), e => e.Id.Id == 1006);
        Assert.Equal("GetPendingOutboxAsync consistency requested=Strong effective=Strong reason=fixed role=ReadWrite key=-", entry.Message);
    }
}
