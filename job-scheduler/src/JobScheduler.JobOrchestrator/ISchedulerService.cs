using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.JobOrchestrator;

public interface ISchedulerService
{
    // The function a timer will call per shard in the next module. Throws ShardNotFoundException for an unknown shard.
    Task<IReadOnlyList<ClaimedRun>> ClaimAsync(int shardId, CancellationToken ct);

    IReadOnlyList<ShardInfo> GetShards();
}
