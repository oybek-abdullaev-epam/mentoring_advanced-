using Microsoft.Extensions.Configuration;
using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace JobScheduler.JobOrchestrator.Tests;

public sealed class SnapshotAndSchedulerServiceTests
{
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Now);

    private static JobSnapshotPayload Payload(DateTime? startAt = null, ScheduleType type = ScheduleType.OneTime) => new()
    {
        JobId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Version = 1,
        Status = JobStatus.Active,
        ConcurrencyMode = ConcurrencyMode.Singleton,
        ScheduleType = type,
        StartAt = startAt ?? new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        LaunchDetails = new LaunchDetailsPayload { Endpoint = "https://example.com/hook", HttpMethod = LaunchHttpMethod.POST },
    };

    [Fact]
    public async Task Upsert_UsesTheTimeProviderTime_AndKeepsAnOverdueOneTimeStartAt()
    {
        var repository = Doubles.SnapshotRepository();
        var service = new SnapshotService(repository, _time, new FakeLogger<SnapshotService>());
        var payload = Payload();

        var result = await service.UpsertAsync(payload, TestContext.Current.CancellationToken);

        Assert.Equal(SnapshotUpsertResult.Inserted, result);
        var snapshot = Assert.IsType<JobScheduleSnapshot>(Assert.Single(repository.ReceivedArgs(nameof(IJobScheduleSnapshotRepository.UpsertAsync)))[0]);
        Assert.Equal(Now.UtcDateTime, snapshot.CreatedAt);
        Assert.Equal(payload.StartAt, snapshot.NextRunAt);
    }

    [Fact]
    public async Task Upsert_MapperRejection_BecomesAValidationError_WithoutWriting()
    {
        var repository = Doubles.SnapshotRepository();
        var service = new SnapshotService(repository, _time, new FakeLogger<SnapshotService>());

        var ex = await Assert.ThrowsAsync<OrchestratorValidationException>(
            () => service.UpsertAsync(Payload(type: ScheduleType.Recurring), TestContext.Current.CancellationToken));

        Assert.Contains("payload", ex.Errors.Keys);
        Assert.Empty(repository.CallNames());
    }

    [Fact]
    public async Task Get_ReadsEventual_AndLogs3001BeforeTheRead()
    {
        var repository = Doubles.SnapshotRepository();
        var logger = new FakeLogger<SnapshotService>();
        var service = new SnapshotService(repository, _time, logger);

        await service.GetAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);

        await repository.Received(1).GetAsync(Arg.Any<Guid>(), ConsistencyLevel.Eventual, Arg.Any<CancellationToken>());
        var entry = Assert.Single(logger.Collector.GetSnapshot());
        Assert.Equal(3001, entry.Id.Id);
        Assert.Contains("consistency=Eventual", entry.Message);
    }

    private SchedulerService Scheduler(IJobRunRepository runs, OrchestratorOptions? options = null) =>
        new(runs, new FakeShardedFactory(), Options.Create(options ?? new OrchestratorOptions()), _time);

    [Fact]
    public async Task Claim_PassesTheOptions_AndTheFakeTime()
    {
        var runs = Doubles.RunRepository();
        var options = new OrchestratorOptions { ClaimBatchSize = 7, RunLease = TimeSpan.FromMinutes(2), LookAhead = TimeSpan.FromSeconds(30) };

        await Scheduler(runs, options).ClaimAsync(1, TestContext.Current.CancellationToken);

        await runs.Received(1).ClaimDueJobsAsync(1, Now.UtcDateTime, TimeSpan.FromSeconds(30), 7, TimeSpan.FromMinutes(2), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Claim_UnknownShard_ThrowsShardNotFound_BeforeAnyRepositoryCall()
    {
        var runs = Doubles.RunRepository();

        var ex = await Assert.ThrowsAsync<ShardNotFoundException>(() => Scheduler(runs).ClaimAsync(9, TestContext.Current.CancellationToken));

        Assert.Equal(9, ex.ShardId);
        Assert.Empty(runs.CallNames());
    }

    [Fact]
    public void GetShards_ReturnsIdsAndBuckets_NeverConnectionStrings()
    {
        var shards = Scheduler(Doubles.RunRepository()).GetShards();

        Assert.Equal([new ShardInfo(0, 0, 31), new ShardInfo(1, 32, 63)], shards);
    }

    [Theory]
    [InlineData(0, "00:05:00")]
    [InlineData(1001, "00:05:00")]
    [InlineData(100, "00:00:00")]
    [InlineData(100, "-00:01:00")]
    public void Options_OutOfRange_FailWhenRead(int batchSize, string lease)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JobOrchestrator:Scheduler:ClaimBatchSize"] = batchSize.ToString(),
                ["JobOrchestrator:Scheduler:RunLease"] = lease,
            })
            .Build();
        using var provider = new ServiceCollection().AddJobOrchestrator(configuration).BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OrchestratorOptions>>().Value);
    }

    [Theory]
    [InlineData("LookAhead", "-00:00:01")]
    [InlineData("LookAhead", "00:10:01")]
    [InlineData("ClaimInterval", "00:00:00")]
    [InlineData("ClaimInterval", "-00:00:05")]
    public void Options_LookAheadAndClaimInterval_OutOfRange_FailWhenRead(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"JobOrchestrator:Scheduler:{key}"] = value })
            .Build();
        using var provider = new ServiceCollection().AddJobOrchestrator(configuration).BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OrchestratorOptions>>().Value);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("00:10:00")]
    public void Options_LookAhead_AtTheBounds_IsValid(string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["JobOrchestrator:Scheduler:LookAhead"] = value })
            .Build();
        using var provider = new ServiceCollection().AddJobOrchestrator(configuration).BuildServiceProvider();

        Assert.Equal(TimeSpan.Parse(value), provider.GetRequiredService<IOptions<OrchestratorOptions>>().Value.LookAhead);
    }

    [Fact]
    public void Options_Defaults_AreValid()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var provider = new ServiceCollection().AddJobOrchestrator(configuration).BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<OrchestratorOptions>>().Value;

        Assert.Equal(100, options.ClaimBatchSize);
        Assert.Equal(TimeSpan.FromMinutes(5), options.RunLease);
        Assert.Equal(TimeSpan.FromMinutes(1), options.LookAhead);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ClaimInterval);
    }
}
