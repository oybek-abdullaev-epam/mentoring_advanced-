using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.Dal.Sharding;

namespace JobScheduler.Dal.IntegrationTests;

[Collection("orchestrator")]
public class PartitioningTests(AzureSqlFixture fixture, ITestOutputHelper output) : IntegrationTestBase(fixture, output)
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    // RANGE RIGHT: the boundary with id n is the lower bound of partition n + 1.
    private const string BoundaryPartitionSql = """
        SELECT v.boundary_id + 1
        FROM sys.partition_range_values v JOIN sys.partition_functions f ON f.function_id = v.function_id
        WHERE f.name = @Function AND CAST(v.value AS DATETIME2(3)) = @Boundary;
        """;

    private const string RunPartitionsSql = """
        SELECT $PARTITION.pf_JobRun_Day(r.ScheduledFor), $PARTITION.pf_JobRunOutbox_Day(o.CreatedAt)
        FROM dbo.JobRun r JOIN dbo.JobRunOutbox o ON o.RunId = r.Id
        WHERE r.JobId = @JobId;
        """;

    [Fact]
    public async Task Claim_PutsRunAndOutboxRowIntoTheirDayPartition()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        // Unlike the other claim tests this one uses today's date on purpose: only days near today have a partition
        // of their own, while every 2001 timestamp falls into the first partition and would prove nothing.
        // The claim also takes any other due snapshot of the shard; the seed rows are due in 2099, so none are in the way.
        var today = DateTime.UtcNow.Date;
        var now = today.AddMinutes(Random.Shared.Next(1, 1439));
        var snapshot = Builders.DueSnapshot(now);
        Cleaner.TrackSnapshot(snapshot.JobId);
        await Fixture.Snapshots.UpsertAsync(snapshot, Ct);
        var route = Fixture.Shards.Resolve(snapshot.JobId);

        var claimed = await Fixture.Runs.ClaimDueJobsAsync(route.ShardId, now, TimeSpan.Zero, 100, Lease, Ct);

        var run = Assert.Single(claimed, c => c.JobId == snapshot.JobId);
        Assert.Equal(today, run.ScheduledFor.Date);

        var shard = Fixture.ShardFor(snapshot.JobId);
        var stored = Assert.Single(await PrimaryDb.QueryAsync<JobOrchestratorDb, (int RunPartition, int OutboxPartition)>(
            shard, RunPartitionsSql, new { snapshot.JobId }, Ct));
        Assert.Equal(await PartitionOfDayAsync(shard, "pf_JobRun_Day", today), stored.RunPartition);
        Assert.Equal(await PartitionOfDayAsync(shard, "pf_JobRunOutbox_Day", today), stored.OutboxPartition);

        var day = $"{PartitionKeys.JobRun(run.ScheduledFor)},{PartitionKeys.JobRunOutbox(now)}";
        Assert.Contains(Logs, entry =>
            entry.EventId.Id == 1003
            && entry.Message.StartsWith($"ClaimDueJobsAsync jobId={snapshot.JobId} bucket={route.Bucket} shard={route.ShardId} partition={day} role=ReadWrite", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PointOperations_NeedTheRunsScheduledFor()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var now = Builders.SyntheticNow();
        var snapshot = Builders.DueSnapshot(now);
        Cleaner.TrackSnapshot(snapshot.JobId);
        await Fixture.Snapshots.UpsertAsync(snapshot, Ct);
        var claimed = await Fixture.Runs.ClaimDueJobsAsync(Fixture.Shards.Resolve(snapshot.JobId).ShardId, now, TimeSpan.Zero, 100, Lease, Ct);
        var run = Assert.Single(claimed, c => c.JobId == snapshot.JobId);

        // The same run id with the wrong day finds no row: ScheduledFor is part of the lookup.
        var wrongDay = run.Key with { ScheduledFor = run.ScheduledFor.AddDays(1) };
        Assert.False(await Fixture.Runs.TryUpdateStatusAsync(wrongDay, JobRunStatus.Pending, JobRunStatus.Running, now.AddSeconds(1), null, Ct));
        Assert.Null(await Fixture.Runs.GetRunAsync(wrongDay, ConsistencyLevel.Strong, Ct));
        Assert.Equal(JobRunStatus.Pending, (await Fixture.Runs.GetRunAsync(run.Key, ConsistencyLevel.Strong, Ct))?.Status);

        Assert.True(await Fixture.Runs.TryUpdateStatusAsync(run.Key, JobRunStatus.Pending, JobRunStatus.Running, now.AddSeconds(2), null, Ct));
        Assert.Equal(JobRunStatus.Running, (await Fixture.Runs.GetRunAsync(run.Key, ConsistencyLevel.Strong, Ct))?.Status);
    }

    [Fact]
    public async Task PartitionWindow_CoversTodayAndTheNextSevenDays()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);

        var today = DateTime.UtcNow.Date;
        foreach (var shardId in Fixture.Shards.Map.ShardIds)
        {
            var shard = Fixture.Shards.ForShard(shardId);
            foreach (var function in new[] { "pf_JobRun_Day", "pf_JobRunOutbox_Day" })
            {
                foreach (var boundary in new[] { today, today.AddDays(7) })
                {
                    var partitions = await PrimaryDb.QueryAsync<JobOrchestratorDb, int>(shard, BoundaryPartitionSql, new { Function = function, Boundary = boundary }, Ct);
                    Assert.True(partitions.Count == 1, $"{function} on shard {shardId} has no boundary for {boundary:yyyy-MM-dd}; run dbo.usp_MaintainPartitions on that shard.");
                }
            }
        }
    }

    private async Task<int> PartitionOfDayAsync(ISqlConnectionFactory<JobOrchestratorDb> shard, string function, DateTime day)
    {
        var partitions = await PrimaryDb.QueryAsync<JobOrchestratorDb, int>(shard, BoundaryPartitionSql, new { Function = function, Boundary = day }, Ct);
        Assert.True(partitions.Count == 1, $"{function} has no boundary for {day:yyyy-MM-dd}; run dbo.usp_MaintainPartitions.");
        return partitions[0];
    }
}
