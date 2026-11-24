using JobScheduler.Dal.Connections;
using JobScheduler.Dal.DependencyInjection;
using JobScheduler.Dal.JobDetails;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.Dal.Sharding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

[assembly: AssemblyFixture(typeof(JobScheduler.Dal.IntegrationTests.AzureSqlFixture))]

namespace JobScheduler.Dal.IntegrationTests;

public sealed class AzureSqlFixture : IAsyncLifetime
{
    public const string NotConfiguredMessage = "Azure SQL not configured – follow infra/azure-sql/README.md (step 9)";

    private ServiceProvider? _services;

    // Both databases are required: a half-configured setup would fail in the router instead of skipping.
    public bool NotConfigured { get; private set; } = true;

    // True when shard 0 has a named reporting replica.
    public bool HasReportingDatabase { get; private set; }

    public TestOutputLoggerProvider Logs { get; } = new();

    public int ShardCount => Shards.Map.ShardIds.Count;

    public bool HasTwoShards => ShardCount >= 2;

    public ISqlConnectionFactory<JobDetailsDb> JobDetailsConnections => Required<ISqlConnectionFactory<JobDetailsDb>>();

    public IShardedSqlConnectionFactory Shards => Required<IShardedSqlConnectionFactory>();

    public ISqlConnectionFactory<JobOrchestratorDb> ShardFor(Guid jobId) => Shards.ForShard(Shards.Resolve(jobId).ShardId);

    public IJobRepository Jobs => Required<IJobRepository>();

    public IJobScheduleSnapshotRepository Snapshots => Required<IJobScheduleSnapshotRepository>();

    public IJobRunRepository Runs => Required<IJobRunRepository>();

    public ValueTask InitializeAsync()
    {
        var configuration = new ConfigurationBuilder()
            .AddUserSecrets(typeof(AzureSqlFixture).Assembly, optional: true)
            .AddEnvironmentVariables()
            .Build();

        string? Value(string key) => configuration[$"JobSchedulerDal:{key}"];

        NotConfigured = string.IsNullOrWhiteSpace(Value("JobDetails:ConnectionString"))
            || (string.IsNullOrWhiteSpace(Value("JobOrchestratorShards:0:ConnectionString"))
                && string.IsNullOrWhiteSpace(Value("JobOrchestrator:ConnectionString")));
        if (NotConfigured)
        {
            return ValueTask.CompletedTask;
        }

        // Building the provider opens no connection: factories connect lazily in OpenAsync.
        _services = new ServiceCollection()
            .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(Logs))
            .AddJobSchedulerDal(configuration)
            .BuildServiceProvider();

        // Resolving the factory validates the shard map, so a bad configuration fails here instead of skipping tests.
        var map = Shards.Map;
        HasReportingDatabase = map.ShardIds.Contains(0) && !string.IsNullOrWhiteSpace(map.GetOptions(0).ReportingDatabase);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }
    }

    private T Required<T>() where T : notnull =>
        _services is null
            ? throw new InvalidOperationException("Azure SQL is not configured; the test must call Assert.SkipWhen(fixture.NotConfigured, ...) first.")
            : _services.GetRequiredService<T>();
}
