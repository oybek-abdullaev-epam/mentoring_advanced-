using JobScheduler.Dal.Common;
using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Consistency;
using JobScheduler.Dal.JobDetails;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace JobScheduler.Dal.IntegrationTests;

public class ReadAfterWriteTests(AzureSqlFixture fixture, ITestOutputHelper output) : IntegrationTestBase(fixture, output)
{
    private bool Logged(string operation, string effective, string reason) =>
        Logs.Any(entry => entry.EventId.Id == 1006
            && entry.Message.StartsWith($"{operation} consistency requested=ReadAfterWrite effective={effective} reason={reason} ", StringComparison.Ordinal));

    // A repository with its own tracker, so the seed job (created through Fixture.Jobs) leaves no window in it.
    private (JobRepository Repository, IReadAfterWriteTracker Tracker) IsolatedJobs(ISqlConnectionFactory<JobDetailsDb>? connections = null)
    {
        var tracker = new MemoryReadAfterWriteTracker(new MemoryCache(new MemoryCacheOptions()), Options.Create(new JobSchedulerDalOptions()), TimeProvider.System);
        return (new JobRepository(connections ?? Fixture.JobDetailsConnections, tracker, TimeProvider.System, NullLogger<JobRepository>.Instance), tracker);
    }

    private async Task<JobDetailsView> SeedAsync()
    {
        var created = await Fixture.Jobs.CreateJobAsync(Builders.NewJob(), Ct);
        Cleaner.TrackJob(created.Id);
        return created;
    }

    [Fact]
    public async Task ListAfterCreate_ReadAfterWrite_SeesTheJob_ThroughThePrimary()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var userId = Guid.NewGuid();
        var created = await Fixture.Jobs.CreateJobAsync(Builders.NewJob(userId), Ct);
        Cleaner.TrackJob(created.Id);

        var jobs = await Fixture.Jobs.ListJobsByUserAsync(userId, ConsistencyLevel.ReadAfterWrite, Ct);

        Assert.Contains(jobs, job => job.Id == created.Id);
        Assert.True(Logged("ListJobsByUserAsync", "Strong", "recent-write"), "expected 1006 with effective=Strong reason=recent-write");
    }

    [Fact]
    public async Task GetAfterCreate_ReadAfterWrite_SeesTheJob_ThroughThePrimary()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var created = await Fixture.Jobs.CreateJobAsync(Builders.NewJob(), Ct);
        Cleaner.TrackJob(created.Id);

        var read = await Fixture.Jobs.GetJobAsync(created.Id, ConsistencyLevel.ReadAfterWrite, Ct);

        Assert.NotNull(read);
        Assert.True(Logged("GetJobAsync", "Strong", "recent-write"), "expected 1006 with effective=Strong reason=recent-write");
    }

    [Fact]
    public async Task ListForAnotherUser_ReadAfterWrite_UsesTheSecondary()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var created = await Fixture.Jobs.CreateJobAsync(Builders.NewJob(), Ct);
        Cleaner.TrackJob(created.Id);

        var jobs = await Fixture.Jobs.ListJobsByUserAsync(Guid.NewGuid(), ConsistencyLevel.ReadAfterWrite, Ct);

        Assert.Empty(jobs);
        Assert.True(Logged("ListJobsByUserAsync", "Eventual", "no-recent-write"), "expected 1006 with effective=Eventual reason=no-recent-write");
    }

    [Fact]
    public async Task DuplicateName_StartsNoWindow()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var seed = await SeedAsync();
        var (repository, tracker) = IsolatedJobs();

        await Assert.ThrowsAsync<DuplicateJobNameException>(() => repository.CreateJobAsync(Builders.NewJob(seed.UserId, seed.Name), Ct));

        Assert.False(tracker.IsInCooldown(ReadAfterWriteKeys.User(seed.UserId)));
    }

    [Fact]
    public async Task UpdateConflict_StartsNoWindow()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var seed = await SeedAsync();
        var (repository, tracker) = IsolatedJobs();

        await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => repository.UpdateJobAsync(Builders.UpdateOf(seed, seed.Version + 1, Builders.UniqueName()), Ct));

        Assert.False(tracker.IsInCooldown(ReadAfterWriteKeys.Job(seed.Id)));
        Assert.False(tracker.IsInCooldown(ReadAfterWriteKeys.User(seed.UserId)));
    }

    [Fact]
    public async Task Update_StartsWindowForJobAndUser()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var seed = await SeedAsync();
        var (repository, tracker) = IsolatedJobs();

        await repository.UpdateJobAsync(Builders.UpdateOf(seed, seed.Version, Builders.UniqueName()), Ct);

        Assert.True(tracker.IsInCooldown(ReadAfterWriteKeys.Job(seed.Id)));
        Assert.True(tracker.IsInCooldown(ReadAfterWriteKeys.User(seed.UserId)));
    }

    [Fact]
    public async Task SoftDelete_StartsWindowForJobAndUser()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var seed = await SeedAsync();
        var (repository, tracker) = IsolatedJobs();

        await repository.SoftDeleteJobAsync(seed.Id, seed.Version, Ct);

        Assert.True(tracker.IsInCooldown(ReadAfterWriteKeys.Job(seed.Id)));
        // The delete takes no user id: the user key proves the DAL read the owner inside the transaction (§2.5).
        Assert.True(tracker.IsInCooldown(ReadAfterWriteKeys.User(seed.UserId)));
    }

    [Fact]
    public async Task CreateConfirmedOnRetry_StartsWindow()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var (repository, tracker) = IsolatedJobs(new CommitThenFailConnectionFactory<JobDetailsDb>(Fixture.JobDetailsConnections));

        var created = await repository.CreateJobAsync(Builders.NewJob(), Ct);
        Cleaner.TrackJob(created.Id);

        Assert.True(tracker.IsInCooldown(ReadAfterWriteKeys.Job(created.Id)));
        Assert.True(tracker.IsInCooldown(ReadAfterWriteKeys.User(created.UserId)));
    }
}
