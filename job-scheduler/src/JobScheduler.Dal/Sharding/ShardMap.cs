using JobScheduler.Dal.Connections;

namespace JobScheduler.Dal.Sharding;

public sealed class ShardMap
{
    public const int BucketCount = 64;

    private const string ShardsKey = $"{JobSchedulerDalOptions.SectionName}:{nameof(JobSchedulerDalOptions.JobOrchestratorShards)}";
    private const string LegacyKey = $"{JobSchedulerDalOptions.SectionName}:{nameof(JobSchedulerDalOptions.JobOrchestrator)}:{nameof(DatabaseOptions.ConnectionString)}";

    private readonly int[] _bucketToShard;
    private readonly Dictionary<int, ShardOptions> _shards;

    private ShardMap(int[] bucketToShard, Dictionary<int, ShardOptions> shards)
    {
        _bucketToShard = bucketToShard;
        _shards = shards;
        ShardIds = [.. shards.Keys.Order()];
    }

    public IReadOnlyList<int> ShardIds { get; }

    public static ShardMap Create(JobSchedulerDalOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var shards = SelectShards(options);

        var bucketToShard = new int[BucketCount];
        Array.Fill(bucketToShard, -1);
        var byId = new Dictionary<int, ShardOptions>();

        for (var i = 0; i < shards.Count; i++)
        {
            var shard = shards[i];
            var key = $"{ShardsKey}:{i}";

            if (shard.ShardId < 0)
            {
                throw new InvalidOperationException($"{key}:ShardId is {shard.ShardId}; shard ids must not be negative.");
            }

            if (byId.ContainsKey(shard.ShardId))
            {
                throw new InvalidOperationException($"{key}:ShardId {shard.ShardId} is used by more than one shard.");
            }

            if (string.IsNullOrWhiteSpace(shard.ConnectionString))
            {
                throw new InvalidOperationException($"{key}:ConnectionString must be configured (shard {shard.ShardId}).");
            }

            if (shard.FirstBucket < 0 || shard.LastBucket >= BucketCount || shard.FirstBucket > shard.LastBucket)
            {
                throw new InvalidOperationException(
                    $"{key}: buckets {shard.FirstBucket}-{shard.LastBucket} of shard {shard.ShardId} are invalid; " +
                    $"FirstBucket <= LastBucket and both must be within 0-{BucketCount - 1}.");
            }

            for (var bucket = shard.FirstBucket; bucket <= shard.LastBucket; bucket++)
            {
                if (bucketToShard[bucket] >= 0)
                {
                    throw new InvalidOperationException(
                        $"{key}: bucket {bucket} is assigned to both shard {bucketToShard[bucket]} and shard {shard.ShardId}.");
                }

                bucketToShard[bucket] = shard.ShardId;
            }

            byId.Add(shard.ShardId, Copy(shard));
        }

        var uncovered = Array.IndexOf(bucketToShard, -1);
        if (uncovered >= 0)
        {
            throw new InvalidOperationException($"{ShardsKey}: bucket {uncovered} is not assigned to any shard; buckets 0-{BucketCount - 1} must each be covered exactly once.");
        }

        return new ShardMap(bucketToShard, byId);
    }

    public int GetShard(int bucket)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bucket);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(bucket, BucketCount);
        return _bucketToShard[bucket];
    }

    public ShardOptions GetOptions(int shardId) =>
        _shards.TryGetValue(shardId, out var shard)
            ? Copy(shard)
            : throw new ArgumentOutOfRangeException(nameof(shardId), shardId, "Unknown shard id.");

    private static List<ShardOptions> SelectShards(JobSchedulerDalOptions options)
    {
        var hasLegacy = !string.IsNullOrWhiteSpace(options.JobOrchestrator.ConnectionString);
        var hasShards = options.JobOrchestratorShards.Count > 0;

        if (hasLegacy && hasShards)
        {
            throw new InvalidOperationException($"Both {LegacyKey} and {ShardsKey} are set; configure only one of them.");
        }

        if (hasShards)
        {
            return options.JobOrchestratorShards;
        }

        if (hasLegacy)
        {
            return
            [
                new ShardOptions
                {
                    ShardId = 0,
                    ConnectionString = options.JobOrchestrator.ConnectionString,
                    ReportingDatabase = options.JobOrchestrator.ReportingDatabase,
                    FirstBucket = 0,
                    LastBucket = BucketCount - 1,
                },
            ];
        }

        throw new InvalidOperationException($"Neither {ShardsKey} nor the legacy {LegacyKey} is configured.");
    }

    private static ShardOptions Copy(ShardOptions shard) => new()
    {
        ShardId = shard.ShardId,
        ConnectionString = shard.ConnectionString,
        ReportingDatabase = shard.ReportingDatabase,
        FirstBucket = shard.FirstBucket,
        LastBucket = shard.LastBucket,
    };
}
