using Azure.Messaging.ServiceBus;

namespace JobScheduler.Messaging;

internal static class ServiceBusMessageFactory
{
    public static ServiceBusMessage Create(OutgoingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        return new ServiceBusMessage(BinaryData.FromString(message.Body))
        {
            MessageId = message.MessageId,
            Subject = message.Subject,
            ContentType = MessagingNames.ContentTypeJson,
            CorrelationId = message.CorrelationId,
            ApplicationProperties =
            {
                [MessagingNames.SourceProperty] = message.Source,
                [MessagingNames.OccurredAtProperty] = ToUtc(message.OccurredAt),
                [MessagingNames.SchemaVersionProperty] = MessagingNames.SchemaVersion,
                [MessagingNames.JobIdProperty] = message.JobId.ToString(),
            },
        };
    }

    // SQL returns DateTime with Kind=Unspecified; every stored timestamp is UTC.
    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
