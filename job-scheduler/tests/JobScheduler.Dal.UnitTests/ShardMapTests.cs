using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Sharding;

namespace JobScheduler.Dal.UnitTests;

public class ShardMapTests
{
    private static ShardOptions Shard(int id, int first, int last, string? connectionString = null, string? reporting = null) => new()
    {
        ShardId = id,
        ConnectionString = connectionString ?? $"Server=a;Database=s{id};",
        ReportingDatabase = reporting,
        FirstBucket = first,
        LastBucket = last,
    };

    private static JobSchedulerDalOptions Options(params ShardOptions[] shards) => new() { JobOrchestratorShards = [.. shards] };

    private static InvalidOperationException Invalid(JobSchedulerDalOptions options) =>
        Assert.Throws<InvalidOperationException>(() => ShardMap.Create(options));

    [Fact]
    public void Create_TwoShards_SplitsBucketsAndSortsIds()
    {
        var map = ShardMap.Create(Options(Shard(1, 32, 63), Shard(0, 0, 31, reporting: "reporting-db")));

        Assert.Equal([0, 1], map.ShardIds);
        Assert.Equal(0, map.GetShard(0));
        Assert.Equal(0, map.GetShard(31));
        Assert.Equal(1, map.GetShard(32));
        Assert.Equal(1, map.GetShard(63));
        Assert.Equal("reporting-db", map.GetOptions(0).ReportingDatabase);
        Assert.Null(map.GetOptions(1).ReportingDatabase);
    }

    [Fact]
    public void Create_UnevenRangesAndUnorderedIds_AreAllowed()
    {
        var map = ShardMap.Create(Options(Shard(5, 0, 9), Shard(2, 10, 63)));

        Assert.Equal([2, 5], map.ShardIds);
        Assert.Equal(5, map.GetShard(9));
        Assert.Equal(2, map.GetShard(10));
    }

    [Fact]
    public void Create_LegacyOrchestratorKey_IsOneShardCoveringEveryBucket()
    {
        var options = new JobSchedulerDalOptions
        {
            JobOrchestrator = { ConnectionString = "Server=a;Database=job-orchestrator;", ReportingDatabase = "job-orchestrator-reporting" },
        };

        var map = ShardMap.Create(options);

        Assert.Equal([0], map.ShardIds);
        Assert.Equal(0, map.GetShard(0));
        Assert.Equal(0, map.GetShard(63));
        Assert.Equal("job-orchestrator-reporting", map.GetOptions(0).ReportingDatabase);
        Assert.Equal("Server=a;Database=job-orchestrator;", map.GetOptions(0).ConnectionString);
    }

    [Fact]
    public void Create_BothLegacyAndShards_NamesBothKeys()
    {
        var options = Options(Shard(0, 0, 63));
        options.JobOrchestrator.ConnectionString = "Server=a;Database=job-orchestrator;";

        var ex = Invalid(options);

        Assert.Contains("JobSchedulerDal:JobOrchestrator:ConnectionString", ex.Message);
        Assert.Contains("JobSchedulerDal:JobOrchestratorShards", ex.Message);
    }

    [Fact]
    public void Create_NothingConfigured_NamesBothKeys()
    {
        var ex = Invalid(new JobSchedulerDalOptions());

        Assert.Contains("JobOrchestratorShards", ex.Message);
        Assert.Contains("JobOrchestrator:ConnectionString", ex.Message);
    }

    [Fact]
    public void Create_Gap_NamesTheFirstUncoveredBucket()
    {
        var ex = Invalid(Options(Shard(0, 0, 30), Shard(1, 32, 63)));

        Assert.Contains("bucket 31 is not assigned", ex.Message);
    }

    [Fact]
    public void Create_MissingTail_NamesTheFirstUncoveredBucket()
    {
        var ex = Invalid(Options(Shard(0, 0, 31)));

        Assert.Contains("bucket 32 is not assigned", ex.Message);
    }

    [Fact]
    public void Create_Overlap_NamesBucketAndBothShards()
    {
        var ex = Invalid(Options(Shard(0, 0, 32), Shard(1, 32, 63)));

        Assert.Contains("bucket 32", ex.Message);
        Assert.Contains("shard 0", ex.Message);
        Assert.Contains("shard 1", ex.Message);
    }

    [Theory]
    [InlineData(-1, 31)]
    [InlineData(0, 64)]
    [InlineData(40, 39)]
    public void Create_InvalidBucketRange_NamesTheShardEntry(int first, int last)
    {
        var ex = Invalid(Options(Shard(0, first, last)));

        Assert.Contains("JobOrchestratorShards:0", ex.Message);
        Assert.Contains($"{first}-{last}", ex.Message);
    }

    [Fact]
    public void Create_DuplicateShardId_NamesTheEntryAndId()
    {
        var ex = Invalid(Options(Shard(1, 0, 31), Shard(1, 32, 63)));

        Assert.Contains("JobOrchestratorShards:1:ShardId", ex.Message);
        Assert.Contains("1", ex.Message);
    }

    [Fact]
    public void Create_NegativeShardId_NamesTheEntry()
    {
        var ex = Invalid(Options(Shard(-1, 0, 63)));

        Assert.Contains("JobOrchestratorShards:0:ShardId", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_MissingConnectionString_NamesTheEntry(string connectionString)
    {
        var ex = Invalid(Options(Shard(0, 0, 31), Shard(1, 32, 63, connectionString)));

        Assert.Contains("JobOrchestratorShards:1:ConnectionString", ex.Message);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(64)]
    public void GetShard_OutOfRangeBucket_Throws(int bucket)
    {
        var map = ShardMap.Create(Options(Shard(0, 0, 63)));

        Assert.Throws<ArgumentOutOfRangeException>(() => map.GetShard(bucket));
    }

    [Fact]
    public void GetOptions_UnknownShard_Throws()
    {
        var map = ShardMap.Create(Options(Shard(0, 0, 63)));

        Assert.Throws<ArgumentOutOfRangeException>(() => map.GetOptions(7));
    }

    [Fact]
    public void Map_IsNotAffectedByLaterChangesToTheOptions()
    {
        var shard = Shard(0, 0, 63);
        var map = ShardMap.Create(Options(shard));

        shard.ConnectionString = "Server=changed;";
        map.GetOptions(0).ConnectionString = "Server=also-changed;";

        Assert.Equal("Server=a;Database=s0;", map.GetOptions(0).ConnectionString);
    }
}
