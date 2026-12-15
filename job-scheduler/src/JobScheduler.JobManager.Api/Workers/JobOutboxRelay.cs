using JobScheduler.Dal.JobDetails;
using JobScheduler.Messaging;
using Microsoft.Extensions.Options;

namespace JobScheduler.JobManager.Api.Workers;

internal sealed class JobOutboxRelay(
    IJobRepository repository,
    IMessagePublisher publisher,
    IOptions<JobOutboxRelayOptions> relayOptions,
    IOptions<MessagingOptions> messagingOptions,
    TimeProvider time,
    ILogger<JobOutboxRelay> logger) : BackgroundService
{
    private const string Name = nameof(JobOutboxRelay);

    public async Task<int> RunOnceAsync(CancellationToken ct) =>
        (await RunBatchAsync(ct).ConfigureAwait(false)).Read;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = relayOptions.Value;

        using var scope = logger.BeginScope("Worker={Worker}", Name);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (read, failed) = await RunBatchAsync(stoppingToken).ConfigureAwait(false);

                // After a failed publish the same head row would come back at once, so wait for the next tick instead.
                if (read == options.BatchSize && !failed)
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                JobManagerWorkersLog.LoopFailed(logger, ex, Name);
            }

            try
            {
                await Task.Delay(options.Interval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<(int Read, bool Failed)> RunBatchAsync(CancellationToken ct)
    {
        var pending = await repository.GetPendingOutboxAsync(relayOptions.Value.BatchSize, ct).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return (0, false);
        }

        var entity = messagingOptions.Value.Entities.JobEvents;
        var sent = 0;
        var failed = false;
        foreach (var row in pending)
        {
            var message = new OutgoingMessage(
                entity,
                row.EventType.ToString(),
                row.Id.ToString(),
                row.JobId.ToString(),
                MessagingNames.JobManagerSource,
                row.JobId,
                row.CreatedAt,
                row.Payload);

            try
            {
                await publisher.PublishAsync(message, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // The publisher has logged the error (4003). Rows after this one stay pending so order is kept.
                await repository.MarkOutboxFailedAttemptAsync(row.Id, ct).ConfigureAwait(false);
                failed = true;
                break;
            }

            await repository.MarkOutboxProcessedAsync(row.Id, ct).ConfigureAwait(false);
            sent++;
        }

        JobManagerWorkersLog.Relayed(logger, sent, failed ? 1 : 0);
        return (pending.Count, failed);
    }
}
