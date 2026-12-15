using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.Dal.Sharding;
using JobScheduler.Messaging;
using Microsoft.Extensions.Options;

namespace JobScheduler.JobOrchestrator.Api.Workers;

internal sealed class RunOutboxRelay(
    IJobRunRepository runs,
    IMessagePublisher publisher,
    IShardedSqlConnectionFactory connections,
    IOptions<RelayOptions> relayOptions,
    IOptions<MessagingOptions> messagingOptions,
    TimeProvider time,
    ILogger<RunOutboxRelay> logger) : BackgroundService
{
    private const string Name = nameof(RunOutboxRelay);

    public async Task<int> RunShardOnceAsync(int shardId, CancellationToken ct) =>
        (await RunShardBatchAsync(shardId, ct).ConfigureAwait(false)).Read;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = relayOptions.Value;
        return Task.WhenAll(connections.Map.ShardIds.Select(shardId => WorkerLoop.RunAsync(
            Name,
            shardId,
            async ct =>
            {
                var (read, failed) = await RunShardBatchAsync(shardId, ct).ConfigureAwait(false);

                // After a failed publish the same head row would come back at once, so wait for the next tick.
                return read == settings.BatchSize && !failed;
            },
            settings.Interval,
            time,
            logger,
            stoppingToken)));
    }

    private async Task<(int Read, bool Failed)> RunShardBatchAsync(int shardId, CancellationToken ct)
    {
        var pending = await runs.GetPendingRunOutboxAsync(shardId, relayOptions.Value.BatchSize, ct).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return (0, false);
        }

        var execute = 0;
        var notified = 0;
        var failed = false;
        foreach (var row in pending)
        {
            try
            {
                switch (row.EventType)
                {
                    case RunOutboxEventType.ExecuteJob:
                        await RelayExecuteJobAsync(shardId, row, ct).ConfigureAwait(false);
                        execute++;
                        break;
                    case RunOutboxEventType.NotifyFailure:
                        await RelayNotifyFailureAsync(shardId, row, ct).ConfigureAwait(false);
                        notified++;
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown run outbox event type {row.EventType}.");
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The run outbox has no failed-attempt counter, so the row simply stays pending. Rows after it
                // wait too, which keeps the order.
                OrchestratorWorkersLog.LoopFailed(logger, ex, Name, shardId);
                failed = true;
                break;
            }
        }

        if (execute + notified > 0 || failed)
        {
            OrchestratorWorkersLog.Relayed(logger, shardId, execute, notified);
        }

        return (pending.Count, failed);
    }

    private async Task RelayExecuteJobAsync(int shardId, RunOutboxMessage row, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<ExecuteJobPayload>(row.Payload, Json.Default)
            ?? throw new InvalidOperationException($"Run outbox row {row.Id} has an empty ExecuteJob payload.");

        var message = new OutgoingMessage(
            messagingOptions.Value.Entities.JobExecution,
            MessagingNames.ExecuteJob,
            payload.RunId.ToString(),
            payload.RunId.ToString(),
            MessagingNames.OrchestratorSource(shardId),
            payload.JobId,
            row.CreatedAt,
            row.Payload);

        // A past time means "now" to Service Bus.
        var enqueueAt = new DateTimeOffset(DateTime.SpecifyKind(row.ScheduledEnqueueAt, DateTimeKind.Utc));

        // If a later step fails, the row is retried and the message is scheduled again with the same id; the Runner
        // tolerates the duplicate through the Pending -> Running compare-and-set.
        var sequenceNumber = await publisher.ScheduleAsync(message, enqueueAt, ct).ConfigureAwait(false);
        await runs.SetServiceBusSequenceNumberAsync(new RunKey(payload.RunId, payload.JobId, payload.ScheduledFor), sequenceNumber, ct)
            .ConfigureAwait(false);
        await runs.MarkRunOutboxProcessedAsync(shardId, row.Id, row.CreatedAt, ct).ConfigureAwait(false);
    }

    private async Task RelayNotifyFailureAsync(int shardId, RunOutboxMessage row, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<JobRunFailedPayload>(row.Payload, Json.Default)
            ?? throw new InvalidOperationException($"Run outbox row {row.Id} has an empty NotifyFailure payload.");

        var message = new OutgoingMessage(
            messagingOptions.Value.Entities.JobRunEvents,
            MessagingNames.JobRunFailed,
            $"{payload.RunId}:failed",
            payload.RunId.ToString(),
            MessagingNames.OrchestratorSource(shardId),
            payload.JobId,
            payload.OccurredAt,
            row.Payload);

        await publisher.PublishAsync(message, ct).ConfigureAwait(false);
        await runs.MarkRunOutboxProcessedAsync(shardId, row.Id, row.CreatedAt, ct).ConfigureAwait(false);
    }
}
