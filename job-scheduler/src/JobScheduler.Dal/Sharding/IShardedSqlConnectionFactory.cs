using JobScheduler.Dal.Connections;

namespace JobScheduler.Dal.Sharding;

public interface IShardedSqlConnectionFactory
{
    ShardMap Map { get; }

    ShardRoute Resolve(Guid jobId);

    ISqlConnectionFactory<JobOrchestratorDb> ForShard(int shardId);
}
