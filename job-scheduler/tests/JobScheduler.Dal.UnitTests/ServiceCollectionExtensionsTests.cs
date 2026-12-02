using Azure.Core;
using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Consistency;
using JobScheduler.Dal.DependencyInjection;
using JobScheduler.Dal.JobDetails;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.Dal.Sharding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace JobScheduler.Dal.UnitTests;

public class ServiceCollectionExtensionsTests
{
    private static IConfiguration Config() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JobSchedulerDal:JobDetails:ConnectionString"] = "Server=tcp:sql-x-eus.database.windows.net,1433;Database=job-details;Encrypt=True;",
            ["JobSchedulerDal:JobOrchestrator:ConnectionString"] = "Server=tcp:sql-x-eus.database.windows.net,1433;Database=job-orchestrator;Encrypt=True;",
            ["JobSchedulerDal:JobOrchestrator:ReportingDatabase"] = "job-orchestrator-reporting",
        })
        .Build();

    private sealed class FakeCredential : TokenCredential
    {
        public int Calls { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            return new("fake-token", DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(GetToken(requestContext, cancellationToken));
    }

    [Fact]
    public void BindsAllThreeConfigurationKeys()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(Config()).BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<JobSchedulerDalOptions>>().Value;

        Assert.Contains("Database=job-details", options.JobDetails.ConnectionString);
        Assert.Contains("sql-x-eus.database.windows.net", options.JobOrchestrator.ConnectionString);
        Assert.Equal("job-orchestrator-reporting", options.JobOrchestrator.ReportingDatabase);
    }

    private static IConfiguration CooldownConfig(string value) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["JobSchedulerDal:ReadAfterWrite:CooldownPeriod"] = value })
        .Build();

    [Fact]
    public void ReadAfterWriteTracker_Resolves_WithAFiveSecondDefaultCooldown()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(Config()).BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IReadAfterWriteTracker>());
        Assert.Equal(TimeSpan.FromSeconds(5), provider.GetRequiredService<IOptions<JobSchedulerDalOptions>>().Value.ReadAfterWrite.CooldownPeriod);
    }

    [Fact]
    public void ReadAfterWriteCooldown_BindsFromConfiguration()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(CooldownConfig("00:00:12")).BuildServiceProvider();

        Assert.Equal(TimeSpan.FromSeconds(12), provider.GetRequiredService<IOptions<JobSchedulerDalOptions>>().Value.ReadAfterWrite.CooldownPeriod);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    public void ReadAfterWriteCooldown_NotPositive_FailsWhenTheTrackerIsResolved(string value)
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(CooldownConfig(value)).BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IReadAfterWriteTracker>());
    }

    [Fact]
    public void ReadAfterWriteTracker_CanBeReplacedByTheHost()
    {
        var replacement = Substitute.For<IReadAfterWriteTracker>();
        using var provider = new ServiceCollection().AddLogging().AddSingleton<IReadAfterWriteTracker>(replacement).AddJobSchedulerDal(Config()).BuildServiceProvider();

        Assert.Same(replacement, provider.GetRequiredService<IReadAfterWriteTracker>());
    }

    [Fact]
    public void RetryOptions_HaveDefaultValues()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(Config()).BuildServiceProvider();

        var retry = provider.GetRequiredService<IOptions<JobSchedulerDalOptions>>().Value.Retry;

        Assert.Equal(5, retry.MaxAttempts);
        Assert.Equal(TimeSpan.FromSeconds(5), retry.FirstDelay);
        Assert.Equal(TimeSpan.FromSeconds(60), retry.MaxDelay);
    }

    [Fact]
    public void RetryOptions_CanBeOverriddenThroughConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JobSchedulerDal:Retry:MaxAttempts"] = "2",
                ["JobSchedulerDal:Retry:FirstDelay"] = "00:00:01",
                ["JobSchedulerDal:Retry:MaxDelay"] = "00:00:03",
            })
            .Build();
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(configuration).BuildServiceProvider();

        var retry = provider.GetRequiredService<IOptions<JobSchedulerDalOptions>>().Value.Retry;

        Assert.Equal(2, retry.MaxAttempts);
        Assert.Equal(TimeSpan.FromSeconds(1), retry.FirstDelay);
        Assert.Equal(TimeSpan.FromSeconds(3), retry.MaxDelay);
    }

    private static IConfiguration ShardedConfig(bool withLegacyKey = false)
    {
        var values = new Dictionary<string, string?>
        {
            ["JobSchedulerDal:JobDetails:ConnectionString"] = "Server=tcp:sql-x-eus.database.windows.net,1433;Database=job-details;Encrypt=True;",
            ["JobSchedulerDal:JobOrchestratorShards:0:ShardId"] = "0",
            ["JobSchedulerDal:JobOrchestratorShards:0:ConnectionString"] = "Server=tcp:sql-x-eus.database.windows.net,1433;Database=job-orchestrator;Encrypt=True;",
            ["JobSchedulerDal:JobOrchestratorShards:0:ReportingDatabase"] = "job-orchestrator-reporting",
            ["JobSchedulerDal:JobOrchestratorShards:0:FirstBucket"] = "0",
            ["JobSchedulerDal:JobOrchestratorShards:0:LastBucket"] = "31",
            ["JobSchedulerDal:JobOrchestratorShards:1:ShardId"] = "1",
            ["JobSchedulerDal:JobOrchestratorShards:1:ConnectionString"] = "Server=tcp:sql-x-eus.database.windows.net,1433;Database=job-orchestrator-shard-1;Encrypt=True;",
            ["JobSchedulerDal:JobOrchestratorShards:1:FirstBucket"] = "32",
            ["JobSchedulerDal:JobOrchestratorShards:1:LastBucket"] = "63",
        };

        if (withLegacyKey)
        {
            values["JobSchedulerDal:JobOrchestrator:ConnectionString"] = "Server=tcp:sql-x-eus.database.windows.net,1433;Database=job-orchestrator;Encrypt=True;";
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void ResolvesBothFactoriesWithoutOpeningAConnection()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(Config()).BuildServiceProvider();

        var details = provider.GetRequiredService<ISqlConnectionFactory<JobDetailsDb>>();
        var sharded = provider.GetRequiredService<IShardedSqlConnectionFactory>();

        Assert.IsType<SqlConnectionFactory<JobDetailsDb>>(details);
        Assert.IsType<ShardedSqlConnectionFactory>(sharded);
        Assert.IsType<SqlConnectionFactory<JobOrchestratorDb>>(sharded.ForShard(0));
        Assert.Same(details, provider.GetRequiredService<ISqlConnectionFactory<JobDetailsDb>>());
        Assert.Same(sharded, provider.GetRequiredService<IShardedSqlConnectionFactory>());
        Assert.Same(sharded.ForShard(0), sharded.ForShard(0));
    }

    [Fact]
    public void OrchestratorFactory_IsOnlyReachableThroughTheShardedFactory()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(Config()).BuildServiceProvider();

        Assert.Null(provider.GetService<ISqlConnectionFactory<JobOrchestratorDb>>());
    }

    [Fact]
    public void LegacyOrchestratorKey_BecomesOneShardCoveringEveryBucket()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(Config()).BuildServiceProvider();

        var sharded = provider.GetRequiredService<IShardedSqlConnectionFactory>();

        Assert.Equal([0], sharded.Map.ShardIds);
        Assert.Equal(new ShardRoute(Bucket: 63, ShardId: 0), sharded.Resolve(Guid.Parse("20000000-0000-0000-0000-00000000003F")));
        Assert.Equal("job-orchestrator-reporting", sharded.Map.GetOptions(0).ReportingDatabase);
    }

    [Fact]
    public void ShardsKeys_BindAndRouteByBucket()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(ShardedConfig()).BuildServiceProvider();

        var sharded = provider.GetRequiredService<IShardedSqlConnectionFactory>();

        Assert.Equal([0, 1], sharded.Map.ShardIds);
        Assert.Equal(new ShardRoute(Bucket: 2, ShardId: 0), sharded.Resolve(Guid.Parse("20000000-0000-0000-0000-000000000002")));
        Assert.Equal(new ShardRoute(Bucket: 32, ShardId: 1), sharded.Resolve(Guid.Parse("20000000-0000-0000-0000-000000000020")));
        Assert.Contains("Database=job-orchestrator-shard-1", sharded.Map.GetOptions(1).ConnectionString);
        Assert.NotSame(sharded.ForShard(0), sharded.ForShard(1));
    }

    [Fact]
    public void ForShard_UnknownId_Throws()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(ShardedConfig()).BuildServiceProvider();

        var sharded = provider.GetRequiredService<IShardedSqlConnectionFactory>();

        Assert.Throws<ArgumentOutOfRangeException>(() => sharded.ForShard(99));
    }

    [Fact]
    public void LegacyAndShardsKeysTogether_FailWhenTheFactoryIsResolved()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(ShardedConfig(withLegacyKey: true)).BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IShardedSqlConnectionFactory>());

        Assert.Contains("JobOrchestratorShards", ex.Message);
        Assert.Contains("JobOrchestrator:ConnectionString", ex.Message);
    }

    [Fact]
    public void ResolvesOrchestratorRepositoriesOnTopOfTheShardedFactory()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(Config()).BuildServiceProvider();

        Assert.IsType<JobRunRepository>(provider.GetRequiredService<IJobRunRepository>());
        Assert.IsType<JobScheduleSnapshotRepository>(provider.GetRequiredService<IJobScheduleSnapshotRepository>());
    }

    [Fact]
    public void ResolvesJobRepositoryAsSingleton()
    {
        using var provider = new ServiceCollection().AddLogging().AddJobSchedulerDal(Config()).BuildServiceProvider();

        var repository = provider.GetRequiredService<IJobRepository>();

        Assert.IsType<JobRepository>(repository);
        Assert.Same(repository, provider.GetRequiredService<IJobRepository>());
    }

    [Fact]
    public void RegisteredTokenCredentialOverridesTheDefault()
    {
        var fake = new FakeCredential();
        var services = new ServiceCollection().AddLogging().AddSingleton<TokenCredential>(fake);

        using var provider = services.AddJobSchedulerDal(Config()).BuildServiceProvider();

        Assert.Same(fake, provider.GetRequiredService<TokenCredential>());
        Assert.NotNull(provider.GetRequiredService<ISqlConnectionFactory<JobDetailsDb>>());
    }

    [Fact]
    public async Task TokenProvider_UsesCredentialAndCachesToken()
    {
        var fake = new FakeCredential();
        using var provider = new AzureSqlTokenProvider(fake);

        // The parameters are not used by the provider; SqlAuthenticationParameters has no public test-friendly constructor.
        var first = await provider.GetTokenAsync(null!, CancellationToken.None);
        var second = await provider.GetTokenAsync(null!, CancellationToken.None);

        Assert.Equal("fake-token", first.AccessToken);
        Assert.Equal("fake-token", second.AccessToken);
        Assert.Equal(1, fake.Calls);
    }
}
