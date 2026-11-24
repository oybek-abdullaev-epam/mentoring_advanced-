using JobScheduler.Dal.Connections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobScheduler.Dal.Sharding;

public sealed class ShardedSqlConnectionFactory : IShardedSqlConnectionFactory
{
    // One factory per shard keeps each shard's token callback and connection pool stable.
    private readonly Dictionary<int, SqlConnectionFactory<JobOrchestratorDb>> _factories = [];

    public ShardedSqlConnectionFactory(
        IOptions<JobSchedulerDalOptions> options,
        AzureSqlTokenProvider tokenProvider,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        Map = ShardMap.Create(options.Value);

        var logger = loggerFactory.CreateLogger<SqlConnectionFactory<JobOrchestratorDb>>();
        foreach (var shardId in Map.ShardIds)
        {
            var shard = Map.GetOptions(shardId);
            _factories.Add(shardId, new SqlConnectionFactory<JobOrchestratorDb>(
                new DatabaseOptions { ConnectionString = shard.ConnectionString, ReportingDatabase = shard.ReportingDatabase },
                $"{JobOrchestratorDb.Name}/shard-{shardId}",
                options.Value.Retry,
                tokenProvider,
                timeProvider,
                logger));
        }
    }

    public ShardMap Map { get; }

    public ShardRoute Resolve(Guid jobId) => ShardResolver.Resolve(Map, jobId);

    public ISqlConnectionFactory<JobOrchestratorDb> ForShard(int shardId) =>
        _factories.TryGetValue(shardId, out var factory)
            ? factory
            : throw new ArgumentOutOfRangeException(nameof(shardId), shardId, "Unknown shard id.");
}
