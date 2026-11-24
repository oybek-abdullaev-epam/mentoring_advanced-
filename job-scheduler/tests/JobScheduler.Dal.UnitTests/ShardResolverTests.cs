using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Sharding;

namespace JobScheduler.Dal.UnitTests;

public class ShardResolverTests
{
    private static ShardMap TwoShards() => ShardMap.Create(new JobSchedulerDalOptions
    {
        JobOrchestratorShards =
        [
            new ShardOptions { ShardId = 0, ConnectionString = "Server=a;Database=s0;", FirstBucket = 0, LastBucket = 31 },
            new ShardOptions { ShardId = 1, ConnectionString = "Server=a;Database=s1;", FirstBucket = 32, LastBucket = 63 },
        ],
    });

    [Theory]
    [InlineData("00000000-0000-0000-0000-00000000003F", 63)]
    [InlineData("00000000-0000-0000-0000-000000000040", 0)]
    [InlineData("00000000-0000-0000-0000-0000000000FF", 63)]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffff20", 32)]
    public void GetBucket_UsesLastTwoHexDigitsModulo64(string jobId, int expected) =>
        Assert.Equal(expected, ShardResolver.GetBucket(Guid.Parse(jobId)));

    [Fact]
    public void GetBucket_MatchesToByteArrayForGeneratedIds()
    {
        for (var i = 0; i < 200; i++)
        {
            var id = Guid.CreateVersion7();

            Assert.Equal(id.ToByteArray()[15] % 64, ShardResolver.GetBucket(id));
        }
    }

    [Theory]
    [InlineData("10000000-0000-0000-0000-000000000001", 1, 0)]
    [InlineData("10000000-0000-0000-0000-000000000003", 3, 0)]
    [InlineData("20000000-0000-0000-0000-00000000001F", 31, 0)]
    [InlineData("20000000-0000-0000-0000-000000000020", 32, 1)]
    [InlineData("20000000-0000-0000-0000-00000000003F", 63, 1)]
    public void Resolve_SeedIds_GoToTheShardOfTheirBucket(string jobId, int bucket, int shardId)
    {
        var route = ShardResolver.Resolve(TwoShards(), Guid.Parse(jobId));

        Assert.Equal(new ShardRoute(bucket, shardId), route);
    }
}
