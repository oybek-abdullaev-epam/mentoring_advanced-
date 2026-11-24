namespace JobScheduler.Dal.Sharding;

public sealed class ShardOptions
{
    public int ShardId { get; set; }

    public string ConnectionString { get; set; } = "";

    public string? ReportingDatabase { get; set; }

    public int FirstBucket { get; set; }

    public int LastBucket { get; set; }
}
