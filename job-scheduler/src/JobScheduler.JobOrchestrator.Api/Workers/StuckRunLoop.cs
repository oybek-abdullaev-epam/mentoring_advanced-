using Microsoft.Extensions.Options;

namespace JobScheduler.JobOrchestrator.Api.Workers;

internal sealed class StuckRunLoop(
    IRunService runs,
    IOptions<StuckRunOptions> options,
    TimeProvider time,
    ILogger<StuckRunLoop> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        return WorkerLoop.RunAsync(
            nameof(StuckRunLoop),
            OrchestratorWorkersLog.NoShard,
            async ct =>
            {
                await runs.TimeOutOverdueAsync(settings.Limit, ct).ConfigureAwait(false);
                return false;
            },
            settings.Interval,
            time,
            logger,
            stoppingToken);
    }
}
