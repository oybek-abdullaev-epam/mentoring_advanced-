namespace JobScheduler.Dal.Sharding;

public static class ShardResolver
{
    // The last byte is random in UUID v7, T-SQL reads the same byte (SUBSTRING(CAST(JobId AS BINARY(16)), 16, 1)),
    // and GetHashCode is randomized per process, so it would route one job differently in each service.
    public static int GetBucket(Guid jobId)
    {
        Span<byte> bytes = stackalloc byte[16];
        jobId.TryWriteBytes(bytes);
        return bytes[15] % ShardMap.BucketCount;
    }

    public static ShardRoute Resolve(ShardMap map, Guid jobId)
    {
        ArgumentNullException.ThrowIfNull(map);

        var bucket = GetBucket(jobId);
        return new ShardRoute(bucket, map.GetShard(bucket));
    }
}
