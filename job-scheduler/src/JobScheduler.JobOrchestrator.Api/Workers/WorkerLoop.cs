namespace JobScheduler.JobOrchestrator.Api.Workers;

internal static class WorkerLoop
{
    // iteration returns true when more work is waiting and it should run again at once. A failed iteration is
    // logged and retried after the interval; only cancellation ends the loop.
    public static async Task RunAsync(
        string name,
        int shardId,
        Func<CancellationToken, Task<bool>> iteration,
        TimeSpan interval,
        TimeProvider time,
        ILogger logger,
        CancellationToken ct)
    {
        using var scope = logger.BeginScope("Worker={Worker}", name);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await iteration(ct).ConfigureAwait(false))
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                OrchestratorWorkersLog.LoopFailed(logger, ex, name, shardId);
            }

            try
            {
                await Task.Delay(interval, time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
