using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.Dal.UnitTests;

public class OverdueFanOutTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static JobRunView Run(string id, int deadlineMinutes) => new()
    {
        Id = Guid.Parse(id),
        JobId = Guid.NewGuid(),
        ScheduledFor = Start,
        Status = JobRunStatus.Pending,
        Deadline = Start.AddMinutes(deadlineMinutes),
        CreatedAt = Start,
    };

    private static readonly JobRunView A1 = Run("00000000-0000-0000-0000-00000000000a", 1);
    private static readonly JobRunView B1 = Run("00000000-0000-0000-0000-00000000000b", 1);
    private static readonly JobRunView C2 = Run("00000000-0000-0000-0000-00000000000c", 2);
    private static readonly JobRunView D3 = Run("00000000-0000-0000-0000-00000000000d", 3);

    private sealed class ShardDownException : Exception;

    private static Task<IReadOnlyList<JobRunView>> Rows(params JobRunView[] rows) => Task.FromResult<IReadOnlyList<JobRunView>>(rows);

    [Fact]
    public async Task MergesByDeadlineThenId_AcrossShards()
    {
        var byShard = new Dictionary<int, JobRunView[]> { [0] = [D3, B1], [1] = [C2, A1] };

        var merged = await OverdueFanOut.RunAsync([0, 1], 10, (shard, _) => Rows(byShard[shard]), (_, _) => { }, CancellationToken.None);

        Assert.Equal([A1, B1, C2, D3], merged);
    }

    [Fact]
    public async Task TakesOnlyTheLimit_FromTheMergedList()
    {
        var byShard = new Dictionary<int, JobRunView[]> { [0] = [D3, B1], [1] = [C2, A1] };

        var merged = await OverdueFanOut.RunAsync([0, 1], 3, (shard, _) => Rows(byShard[shard]), (_, _) => { }, CancellationToken.None);

        Assert.Equal([A1, B1, C2], merged);
    }

    [Fact]
    public async Task FailedShard_IsReported_AndTheOtherShardsRowsAreReturned()
    {
        var failed = new List<(int Shard, Exception Error)>();

        var merged = await OverdueFanOut.RunAsync(
            [0, 1],
            10,
            (shard, _) => shard == 1 ? throw new ShardDownException() : Rows(A1, C2),
            (shard, error) => failed.Add((shard, error)),
            CancellationToken.None);

        Assert.Equal([A1, C2], merged);
        var (failedShard, failure) = Assert.Single(failed);
        Assert.Equal(1, failedShard);
        Assert.IsType<ShardDownException>(failure);
    }

    [Fact]
    public async Task AllShardsFailing_RethrowsTheFirstExceptionWithItsType()
    {
        var reported = new List<int>();

        await Assert.ThrowsAsync<ShardDownException>(() => OverdueFanOut.RunAsync(
            [0, 1],
            10,
            (_, _) => throw new ShardDownException(),
            (shard, _) => reported.Add(shard),
            CancellationToken.None));

        Assert.Equal([0, 1], reported.Order());
    }

    [Fact]
    public async Task Cancellation_IsRethrown_NotReportedAsAShardFailure()
    {
        using var cts = new CancellationTokenSource();
        var reported = new List<int>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OverdueFanOut.RunAsync(
            [0, 1],
            10,
            async (shard, token) =>
            {
                if (shard == 1)
                {
                    await cts.CancelAsync();
                    token.ThrowIfCancellationRequested();
                }

                return [A1];
            },
            (shard, _) => reported.Add(shard),
            cts.Token));

        Assert.Empty(reported);
    }

    [Fact]
    public async Task EveryShardIsQueriedInParallel()
    {
        var started = new TaskCompletionSource();
        var running = 0;

        var merged = await OverdueFanOut.RunAsync(
            [0, 1],
            10,
            async (_, _) =>
            {
                if (Interlocked.Increment(ref running) == 2)
                {
                    started.SetResult();
                }

                // Neither shard can finish until both have started.
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return [A1];
            },
            (_, _) => { },
            CancellationToken.None);

        Assert.Equal(2, merged.Count);
    }
}
