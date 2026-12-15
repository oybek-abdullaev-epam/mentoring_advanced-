using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.Dal.Sharding;
using Microsoft.Extensions.Options;

namespace JobScheduler.JobOrchestrator;

internal sealed class SchedulerService(
    IJobRunRepository runs,
    IShardedSqlConnectionFactory connections,
    IOptions<OrchestratorOptions> options,
    TimeProvider timeProvider) : ISchedulerService
{
    public async Task<IReadOnlyList<ClaimedRun>> ClaimAsync(int shardId, CancellationToken ct)
    {
        // Checked here so that only an unknown shard maps to 404, not any ArgumentOutOfRangeException from the DAL.
        if (!connections.Map.ShardIds.Contains(shardId))
        {
            throw new ShardNotFoundException(shardId);
        }

        var settings = options.Value;
        return await runs.ClaimDueJobsAsync(shardId, timeProvider.GetUtcNow().UtcDateTime, settings.LookAhead, settings.ClaimBatchSize, settings.RunLease, ct)
            .ConfigureAwait(false);
    }

    // ShardOptions carries connection strings, so only ids and buckets leave this method.
    public IReadOnlyList<ShardInfo> GetShards() =>
        [.. connections.Map.ShardIds.Select(id =>
        {
            var shard = connections.Map.GetOptions(id);
            return new ShardInfo(id, shard.FirstBucket, shard.LastBucket);
        })];
}
