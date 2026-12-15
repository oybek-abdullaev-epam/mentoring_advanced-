using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;

namespace JobScheduler.Messaging;

internal sealed class ServiceBusMessagePublisher(ServiceBusClient client, ILogger<ServiceBusMessagePublisher> logger)
    : IMessagePublisher, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ServiceBusSender> _senders = new(StringComparer.Ordinal);

    public async Task PublishAsync(OutgoingMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        try
        {
            await SenderFor(message.Entity).SendMessageAsync(ServiceBusMessageFactory.Create(message), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MessagingLog.PublishFailed(logger, ex, message.Entity, message.Subject, message.MessageId);
            throw;
        }

        MessagingLog.Published(logger, message.Entity, message.Subject, message.MessageId, message.JobId);
    }

    public async Task<long> ScheduleAsync(OutgoingMessage message, DateTimeOffset enqueueAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        long sequenceNumber;
        try
        {
            sequenceNumber = await SenderFor(message.Entity)
                .ScheduleMessageAsync(ServiceBusMessageFactory.Create(message), enqueueAt, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MessagingLog.PublishFailed(logger, ex, message.Entity, message.Subject, message.MessageId);
            throw;
        }

        MessagingLog.Scheduled(logger, message.Entity, message.Subject, message.MessageId, message.JobId, enqueueAt, sequenceNumber);
        return sequenceNumber;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var sender in _senders.Values)
        {
            await sender.DisposeAsync().ConfigureAwait(false);
        }

        _senders.Clear();
    }

    private ServiceBusSender SenderFor(string entity) => _senders.GetOrAdd(entity, client.CreateSender);
}
