using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.Sharding;
using Microsoft.Extensions.Options;

namespace JobScheduler.JobOrchestrator.Api.Workers;

internal sealed class ClaimLoop(
    ISchedulerService scheduler,
    IShardedSqlConnectionFactory connections,
    IOptions<OrchestratorOptions> options,
    TimeProvider time,
    ILogger<ClaimLoop> logger) : BackgroundService
{
    private const string Name = nameof(ClaimLoop);

    public async Task<int> RunShardOnceAsync(int shardId, CancellationToken ct)
    {
        var claimed = await scheduler.ClaimAsync(shardId, ct).ConfigureAwait(false);
        if (claimed.Count > 0)
        {
            var lockFailed = claimed.Count(c => c.Status == JobRunStatus.LockFailed);
            OrchestratorWorkersLog.Claimed(logger, shardId, claimed.Count - lockFailed, lockFailed, options.Value.LookAhead);
        }

        return claimed.Count;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        return Task.WhenAll(connections.Map.ShardIds.Select(shardId => WorkerLoop.RunAsync(
            Name,
            shardId,
            async ct => await RunShardOnceAsync(shardId, ct).ConfigureAwait(false) == settings.ClaimBatchSize,
            settings.ClaimInterval,
            time,
            logger,
            stoppingToken)));
    }
}
