using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.Dal.IntegrationTests;

[Collection("orchestrator")]
public class RunHistoryTests(AzureSqlFixture fixture, ITestOutputHelper output) : IntegrationTestBase(fixture, output)
{
    [Fact]
    public async Task RunHistory_ServedFromNamedReplica_EventuallyVisible()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);
        Assert.SkipUnless(Fixture.HasReportingDatabase, "JobSchedulerDal:JobOrchestrator:ReportingDatabase is not configured");

        var now = Builders.SyntheticNow();
        // Pinned to bucket 1 so the job is on shard 0, the one with the named reporting replica.
        var snapshot = Builders.DueSnapshot(now, jobId: Builders.NewIdInBucket(1));
        Cleaner.TrackSnapshot(snapshot.JobId);
        await Fixture.Snapshots.UpsertAsync(snapshot, Ct);

        // One-minute recurrence: claims one minute apart produce three consecutive windows.
        for (var minute = 0; minute < 3; minute++)
        {
            await Fixture.Runs.ClaimDueJobsAsync(Fixture.Shards.Resolve(snapshot.JobId).ShardId, now.AddMinutes(minute), TimeSpan.Zero, 100, TimeSpan.FromMinutes(5), Ct);
        }

        var (history, elapsed) = await Polling.UntilAsync<IReadOnlyList<JobRunView>>(
            () => Fixture.Runs.GetRunHistoryAsync(snapshot.JobId, 10, null, Ct)!,
            runs => runs is { Count: 3 },
            Ct);

        Output.WriteLine($"Named-replica lag observed (job-orchestrator-reporting): {elapsed.TotalMilliseconds:F0} ms");
        Assert.NotNull(history);
        Assert.Equal(3, history.Count);
        Assert.All(history, run => Assert.Equal(snapshot.JobId, run.JobId));
        Assert.Equal(history.OrderByDescending(r => r.ScheduledFor).Select(r => r.Id), history.Select(r => r.Id));
    }

    [Fact]
    public async Task RunHistory_BeforeCursor_PagesToOlderRuns()
    {
        Assert.SkipWhen(Fixture.NotConfigured, AzureSqlFixture.NotConfiguredMessage);
        Assert.SkipUnless(Fixture.HasReportingDatabase, "JobSchedulerDal:JobOrchestrator:ReportingDatabase is not configured");

        var now = Builders.SyntheticNow();
        var snapshot = Builders.DueSnapshot(now, jobId: Builders.NewIdInBucket(1));
        Cleaner.TrackSnapshot(snapshot.JobId);
        await Fixture.Snapshots.UpsertAsync(snapshot, Ct);

        for (var minute = 0; minute < 3; minute++)
        {
            await Fixture.Runs.ClaimDueJobsAsync(Fixture.Shards.Resolve(snapshot.JobId).ShardId, now.AddMinutes(minute), TimeSpan.Zero, 100, TimeSpan.FromMinutes(5), Ct);
        }

        var (all, _) = await Polling.UntilAsync<IReadOnlyList<JobRunView>>(
            () => Fixture.Runs.GetRunHistoryAsync(snapshot.JobId, 10, null, Ct)!,
            runs => runs is { Count: 3 },
            Ct);
        Assert.NotNull(all);

        var page1 = await Fixture.Runs.GetRunHistoryAsync(snapshot.JobId, 2, null, Ct);
        var page2 = await Fixture.Runs.GetRunHistoryAsync(snapshot.JobId, 2, page1[^1].ScheduledFor, Ct);

        Assert.Equal(2, page1.Count);
        Assert.Single(page2);
        Assert.Empty(page1.Select(r => r.Id).Intersect(page2.Select(r => r.Id)));
        Assert.All(page2, run => Assert.True(run.ScheduledFor < page1[^1].ScheduledFor));
        Assert.Equal(all.Select(r => r.Id), page1.Concat(page2).Select(r => r.Id));
    }
}
