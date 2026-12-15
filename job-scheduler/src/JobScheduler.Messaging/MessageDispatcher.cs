using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;

namespace JobScheduler.Messaging;

internal sealed class MessageDispatcher(string entity, IMessageHandler handler, ILogger logger)
{
    public async Task DispatchAsync(ServiceBusReceivedMessage received, IMessageActions actions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(received);
        ArgumentNullException.ThrowIfNull(actions);

        MessagingLog.Received(logger, entity, SubjectOf(received), received.MessageId, received.DeliveryCount);

        var message = new IncomingMessage(
            received.MessageId,
            received.Subject,
            received.Body.ToString(),
            received.DeliveryCount,
            JobIdOf(received),
            received.EnqueuedTime,
            actions.CompleteAsync);

        MessageDisposition disposition;
        string reason;
        try
        {
            disposition = await handler.HandleAsync(message, ct).ConfigureAwait(false);
            reason = "handler";
        }
        catch (Exception ex)
        {
            MessagingLog.HandlerFailed(logger, ex, entity, SubjectOf(received), received.MessageId, received.DeliveryCount);
            disposition = MessageDisposition.Abandon;
            reason = "exception";
        }

        try
        {
            switch (disposition)
            {
                case MessageDisposition.Complete:
                    await actions.CompleteAsync(ct).ConfigureAwait(false);
                    break;
                case MessageDisposition.Abandon:
                    // Not the caller's token: on shutdown the lock must still be released at once.
                    await actions.AbandonAsync(CancellationToken.None).ConfigureAwait(false);
                    break;
                case MessageDisposition.AlreadySettled:
                    break;
                default:
                    throw new InvalidOperationException($"Unknown disposition {disposition}.");
            }
        }
        catch (Exception ex)
        {
            // Typically a lost lock; the broker redelivers when the lock expires.
            MessagingLog.HandlerFailed(logger, ex, entity, SubjectOf(received), received.MessageId, received.DeliveryCount);
            return;
        }

        MessagingLog.Settled(logger, entity, SubjectOf(received), received.MessageId, disposition, reason);
    }

    private static string SubjectOf(ServiceBusReceivedMessage received) => received.Subject ?? "-";

    private static Guid? JobIdOf(ServiceBusReceivedMessage received) =>
        received.ApplicationProperties.TryGetValue(MessagingNames.JobIdProperty, out var value)
        && Guid.TryParse(value as string, out var jobId)
            ? jobId
            : null;
}
