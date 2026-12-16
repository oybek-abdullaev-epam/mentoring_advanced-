using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.Dal.Sharding;

namespace JobScheduler.Dal.IntegrationTests;

// Needs two orchestrator shards. Buckets 1 and 2 sit on the first shard and 33 and 34 on the second with the default map.
[Collection("orchestrator")]
public class ShardingTests(AzureSqlFixture fixture, ITestOutputHelper output) : IntegrationTestBase(fixture, output)
{
    private const string TwoShardsMessage = "Needs two orchestrator shards: set JobSchedulerDal:JobOrchestratorShards:0 and :1 (see README.md)";

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private const string SnapshotCountSql = "SELECT COUNT(*) FROM dbo.JobScheduleSnapshot WHERE JobId = @JobId;";

    private const string RunCountSql = "SELECT COUNT(*) FROM dbo.JobRun WHERE JobId = @JobId;";

    private const string OutboxCountSql = """
        SELECT COUNT(*) FROM dbo.JobRunOutbox o JOIN dbo.JobRun r ON r.Id = o.RunId WHERE r.JobId = @JobId;
        """;

    [Fact]
    public async Task Placement_EachSnapshotLivesOnlyOnTheShardOfItsBucket()
    {
        RequireTwoShards();

        foreach (var bucket in new[] { 0, 31, 32, 63 })
        {
            var jobId = Cleaner.TrackSnapshot(Builders.NewIdInBucket(bucket));
            await Fixture.Snapshots.UpsertAsync(Builders.IdleSnapshot(jobId), Ct);

            var expected = Fixture.Shards.Map.GetShard(bucket);
            foreach (var shardId in Fixture.Shards.Map.ShardIds)
            {
                var count = await PrimaryDb.ScalarAsync<JobOrchestratorDb, int>(Fixture.Shards.ForShard(shardId), SnapshotCountSql, new { JobId = jobId }, Ct);
                Assert.Equal(shardId == expected ? 1 : 0, count);
            }

            Assert.Contains(Logs, entry => IsOperation(entry, $"UpsertAsync jobId={jobId} bucket={bucket} shard={expected} partition=none role=ReadWrite"));
        }
    }

    [Fact]
    public async Task Claim_OnlyReturnsAndWritesTheRowsOfItsOwnShard()
    {
        RequireTwoShards();

        var now = Builders.SyntheticNow();
        var first = await SeedAsync(Builders.DueSnapshot(now, jobId: Builders.NewIdInBucket(1)));
        var second = await SeedAsync(Builders.DueSnapshot(now, jobId: Builders.NewIdInBucket(33)));
        var firstShard = Fixture.Shards.Resolve(first.JobId).ShardId;
        var secondShard = Fixture.Shards.Resolve(second.JobId).ShardId;
        Assert.NotEqual(firstShard, secondShard);

        var claimedOnFirst = await Fixture.Runs.ClaimDueJobsAsync(firstShard, now, TimeSpan.Zero, 100, Lease, Ct);
        var claimedOnSecond = await Fixture.Runs.ClaimDueJobsAsync(secondShard, now, TimeSpan.Zero, 100, Lease, Ct);

        Assert.Single(claimedOnFirst, c => c.JobId == first.JobId);
        Assert.DoesNotContain(claimedOnFirst, c => c.JobId == second.JobId);
        Assert.Single(claimedOnSecond, c => c.JobId == second.JobId);
        Assert.DoesNotContain(claimedOnSecond, c => c.JobId == first.JobId);

        foreach (var snapshot in new[] { first, second })
        {
            var ownShard = Fixture.Shards.Resolve(snapshot.JobId).ShardId;
            foreach (var shardId in Fixture.Shards.Map.ShardIds)
            {
                var expected = shardId == ownShard ? 1 : 0;
                var shard = Fixture.Shards.ForShard(shardId);
                Assert.Equal(expected, await PrimaryDb.ScalarAsync<JobOrchestratorDb, int>(shard, RunCountSql, new { snapshot.JobId }, Ct));
                Assert.Equal(expected, await PrimaryDb.ScalarAsync<JobOrchestratorDb, int>(shard, OutboxCountSql, new { snapshot.JobId }, Ct));
            }

            var partitions = $"{PartitionKeys.JobRun(snapshot.NextRunAt)},{PartitionKeys.JobRunOutbox(now)}";
            var bucket = ShardResolver.GetBucket(snapshot.JobId);
            Assert.Contains(Logs, entry => IsOperation(entry, $"ClaimDueJobsAsync jobId={snapshot.JobId} bucket={bucket} shard={ownShard} partition={partitions} role=ReadWrite"));
        }
    }

    [Fact]
    public async Task OverdueRuns_AreCollectedFromEveryShard_OldestDeadlineFirst()
    {
        RequireTwoShards();

        var now = Builders.SyntheticNow();
        var early = await ClaimOnOwnShardAsync(Builders.DueSnapshot(now, jobId: Builders.NewIdInBucket(2)), now);
        var late = await ClaimOnOwnShardAsync(Builders.DueSnapshot(now.AddMinutes(1), jobId: Builders.NewIdInBucket(34)), now.AddMinutes(1));
        var pastDeadline = now.AddMinutes(1) + Lease + TimeSpan.FromMinutes(5);

        // The replicas lag, so wait until both runs are visible before looking at the order.
        var (overdue, elapsed) = await Polling.UntilAsync<IReadOnlyList<JobRunView>>(
            () => Fixture.Runs.GetOverdueRunsAsync(pastDeadline, 1000, Ct)!,
            runs => runs is not null && runs.Any(r => r.Id == early.RunId) && runs.Any(r => r.Id == late.RunId),
            Ct);
        Output.WriteLine($"HA replicas of both shards caught up after {elapsed.TotalMilliseconds:F0} ms");

        Assert.NotNull(overdue);
        var earlyIndex = overdue.ToList().FindIndex(r => r.Id == early.RunId);
        var lateIndex = overdue.ToList().FindIndex(r => r.Id == late.RunId);
        Assert.True(earlyIndex >= 0 && lateIndex >= 0, "Both overdue runs must be returned");
        Assert.True(earlyIndex < lateIndex, "The run with the earlier Deadline must come first");

        var logged = Logs.Count;
        await Fixture.Runs.GetOverdueRunsAsync(pastDeadline, 1000, Ct);
        var lines = Logs.Skip(logged).Where(entry => IsOperation(entry, "GetOverdueRunsAsync rows=")).ToList();

        Assert.Equal(Fixture.ShardCount, lines.Count);
        foreach (var shardId in Fixture.Shards.Map.ShardIds)
        {
            Assert.Single(lines, entry => entry.Message.Contains($" shard={shardId} partition=JobRun@* role=ReadOnly", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task RunHistory_OnTheSecondShard_IsServedThroughTheReadOnlyFallback()
    {
        RequireTwoShards();

        var now = Builders.SyntheticNow();
        var snapshot = await SeedAsync(Builders.DueSnapshot(now, jobId: Builders.NewIdInBucket(33)));
        var shardId = Fixture.Shards.Resolve(snapshot.JobId).ShardId;

        // One-minute recurrence: claims one minute apart produce two windows.
        for (var minute = 0; minute < 2; minute++)
        {
            await Fixture.Runs.ClaimDueJobsAsync(shardId, now.AddMinutes(minute), TimeSpan.Zero, 100, Lease, Ct);
        }

        var (history, elapsed) = await Polling.UntilAsync<IReadOnlyList<JobRunView>>(
            () => Fixture.Runs.GetRunHistoryAsync(snapshot.JobId, 10, null, Ct)!,
            runs => runs is { Count: 2 },
            Ct);
        Output.WriteLine($"Replica of shard {shardId} caught up after {elapsed.TotalMilliseconds:F0} ms");

        Assert.NotNull(history);
        Assert.Equal(2, history.Count);
        Assert.All(history, run => Assert.Equal(snapshot.JobId, run.JobId));
        Assert.Contains(Logs, entry => IsOperation(entry, $"GetRunHistoryAsync jobId={snapshot.JobId} bucket=33 shard={shardId} partition=JobRun@* role=Reporting"));
    }

    [Fact]
    public async Task Claim_UnknownShard_Throws()
    {
        RequireTwoShards();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Fixture.Runs.ClaimDueJobsAsync(99, Builders.SyntheticNow(), TimeSpan.Zero, 100, Lease, Ct));
    }

    private void RequireTwoShards()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);
        Assert.SkipUnless(Fixture.HasTwoShards, TwoShardsMessage);
    }

    private static bool IsOperation(TestLogEntry entry, string messageStart) =>
        entry.EventId.Id == 1003 && entry.Message.StartsWith(messageStart, StringComparison.Ordinal);

    private async Task<JobScheduleSnapshot> SeedAsync(JobScheduleSnapshot snapshot)
    {
        Cleaner.TrackSnapshot(snapshot.JobId);
        await Fixture.Snapshots.UpsertAsync(snapshot, Ct);
        return snapshot;
    }

    private async Task<ClaimedRun> ClaimOnOwnShardAsync(JobScheduleSnapshot snapshot, DateTime now)
    {
        await SeedAsync(snapshot);
        var claimed = await Fixture.Runs.ClaimDueJobsAsync(Fixture.Shards.Resolve(snapshot.JobId).ShardId, now, TimeSpan.Zero, 100, Lease, Ct);
        return Assert.Single(claimed, c => c.JobId == snapshot.JobId);
    }
}
