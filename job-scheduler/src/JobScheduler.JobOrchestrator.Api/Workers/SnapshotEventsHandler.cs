using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Contracts;
using JobScheduler.Messaging;

namespace JobScheduler.JobOrchestrator.Api.Workers;

internal sealed class SnapshotEventsHandler(ISnapshotService snapshots, ILogger<SnapshotEventsHandler> logger) : IMessageHandler
{
    public async Task<MessageDisposition> HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (message.Subject is not (MessagingNames.JobCreated or MessagingNames.JobUpdated or MessagingNames.JobDeleted))
        {
            OrchestratorWorkersLog.UnexpectedSubject(logger, message.Subject ?? "-", message.MessageId);
            return MessageDisposition.Abandon;
        }

        var payload = JsonSerializer.Deserialize<JobSnapshotPayload>(message.Body, Json.Default)
            ?? throw new InvalidOperationException("The snapshot message has an empty body.");

        // Inserted, Updated and IgnoredStale are all final: a stale event must not be retried.
        await snapshots.UpsertAsync(payload, ct).ConfigureAwait(false);
        return MessageDisposition.Complete;
    }
}
