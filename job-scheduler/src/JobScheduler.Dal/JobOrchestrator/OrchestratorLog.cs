using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Sharding;
using Microsoft.Extensions.Logging;

namespace JobScheduler.Dal.JobOrchestrator;

internal static partial class OrchestratorLog
{
    public const string AllJobRunDays = "JobRun@*";
    public const string AllJobRunOutboxDays = "JobRunOutbox@*";

    // Operations that are not addressed by a job (outbox, per-shard summaries) have no bucket.
    public const int NoBucket = -1;

    public static void Operation(ILogger logger, string operation, Guid jobId, int bucket, int shardId, string partition, DbRole role)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            LogOperation(logger, operation, jobId, bucket, shardId, partition, role);
        }
    }

    public static void Operation(ILogger logger, string operation, ShardRoute route, Guid jobId, string partition, DbRole role) =>
        Operation(logger, operation, jobId, route.Bucket, route.ShardId, partition, role);

    // For shard-addressed operations: the row count goes into the operation text because the message has no slot for it.
    public static void ShardOperation(ILogger logger, string operation, int? rows, int shardId, string partition, DbRole role)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            LogOperation(logger, rows is { } count ? $"{operation} rows={count}" : operation, Guid.Empty, NoBucket, shardId, partition, role);
        }
    }

    public static void OverdueShardFailed(ILogger logger, int shardId, Exception exception) => LogOverdueShardFailed(logger, shardId, exception);

    public static void MisplacedClaim(ILogger logger, Guid jobId, int bucket, int jobShardId, int claimedShardId) =>
        LogMisplacedClaim(logger, jobId, bucket, jobShardId, claimedShardId);

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Debug,
        Message = "{Operation} jobId={JobId} bucket={Bucket} shard={ShardId} partition={Partition} role={Role}")]
    private static partial void LogOperation(ILogger logger, string operation, Guid jobId, int bucket, int shardId, string partition, DbRole role);

    [LoggerMessage(
        EventId = 1004,
        Level = LogLevel.Warning,
        Message = "Overdue query failed on shard {ShardId}; returning the other shards' runs")]
    private static partial void LogOverdueShardFailed(ILogger logger, int shardId, Exception exception);

    [LoggerMessage(
        EventId = 1005,
        Level = LogLevel.Warning,
        Message = "Claimed job {JobId} (bucket {Bucket}) belongs to shard {JobShardId} but was found on shard {ClaimedShardId}; the claim proceeds")]
    private static partial void LogMisplacedClaim(ILogger logger, Guid jobId, int bucket, int jobShardId, int claimedShardId);
}
