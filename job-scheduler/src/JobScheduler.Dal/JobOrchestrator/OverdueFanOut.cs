using System.Runtime.ExceptionServices;

namespace JobScheduler.Dal.JobOrchestrator;

internal static class OverdueFanOut
{
    // A shard that is down must not hide overdue runs on the healthy ones, so its failure is reported and skipped.
    // Only when every shard fails is there nothing to return, and the first exception is rethrown as it was.
    public static async Task<IReadOnlyList<JobRunView>> RunAsync(
        IReadOnlyList<int> shardIds,
        int limit,
        Func<int, CancellationToken, Task<IReadOnlyList<JobRunView>>> queryShard,
        Action<int, Exception> onShardFailed,
        CancellationToken ct)
    {
        var results = await Task.WhenAll(shardIds.Select(shardId => QueryAsync(shardId, queryShard, ct))).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        var failures = results.Where(r => r.Error is not null).ToList();
        foreach (var failure in failures)
        {
            onShardFailed(failure.ShardId, failure.Error!);
        }

        if (failures.Count > 0 && failures.Count == results.Length)
        {
            ExceptionDispatchInfo.Capture(failures[0].Error!).Throw();
        }

        return Merge(results.Where(r => r.Error is null).Select(r => r.Rows), limit);
    }

    // Id breaks Deadline ties so the same data always merges to the same list.
    public static IReadOnlyList<JobRunView> Merge(IEnumerable<IReadOnlyList<JobRunView>> perShard, int limit) =>
        perShard.SelectMany(rows => rows).OrderBy(run => run.Deadline).ThenBy(run => run.Id).Take(limit).ToList();

    private static async Task<ShardResult> QueryAsync(
        int shardId, Func<int, CancellationToken, Task<IReadOnlyList<JobRunView>>> queryShard, CancellationToken ct)
    {
        try
        {
            return new ShardResult(shardId, await queryShard(shardId, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex)
        {
            return new ShardResult(shardId, [], ex);
        }
    }

    private sealed record ShardResult(int ShardId, IReadOnlyList<JobRunView> Rows, Exception? Error);
}
