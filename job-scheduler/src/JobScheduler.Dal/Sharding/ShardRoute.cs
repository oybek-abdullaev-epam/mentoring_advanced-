namespace JobScheduler.Dal.Sharding;

public sealed record ShardRoute(int Bucket, int ShardId);
