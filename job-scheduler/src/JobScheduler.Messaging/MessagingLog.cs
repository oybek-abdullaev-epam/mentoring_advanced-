using Microsoft.Extensions.Logging;

namespace JobScheduler.Messaging;

internal static partial class MessagingLog
{
    [LoggerMessage(
        EventId = 4001,
        Level = LogLevel.Debug,
        Message = "Published {Entity} {Subject} id={MessageId} job={JobId}")]
    public static partial void Published(ILogger logger, string entity, string subject, string messageId, Guid jobId);

    [LoggerMessage(
        EventId = 4002,
        Level = LogLevel.Information,
        Message = "Scheduled {Entity} {Subject} id={MessageId} job={JobId} at={ScheduledEnqueueAt:o} seq={SequenceNumber}")]
    public static partial void Scheduled(
        ILogger logger, string entity, string subject, string messageId, Guid jobId, DateTimeOffset scheduledEnqueueAt, long sequenceNumber);

    [LoggerMessage(
        EventId = 4003,
        Level = LogLevel.Warning,
        Message = "Publish failed {Entity} {Subject} id={MessageId}")]
    public static partial void PublishFailed(ILogger logger, Exception exception, string entity, string subject, string messageId);

    [LoggerMessage(
        EventId = 4004,
        Level = LogLevel.Debug,
        Message = "Received {Entity} {Subject} id={MessageId} delivery={DeliveryCount}")]
    public static partial void Received(ILogger logger, string entity, string subject, string messageId, int deliveryCount);

    [LoggerMessage(
        EventId = 4005,
        Level = LogLevel.Information,
        Message = "Settled {Entity} {Subject} id={MessageId} disposition={Disposition} reason={Reason}")]
    public static partial void Settled(
        ILogger logger, string entity, string subject, string messageId, MessageDisposition disposition, string reason);

    [LoggerMessage(
        EventId = 4006,
        Level = LogLevel.Warning,
        Message = "Handler failed {Entity} {Subject} id={MessageId} delivery={DeliveryCount}")]
    public static partial void HandlerFailed(
        ILogger logger, Exception exception, string entity, string subject, string messageId, int deliveryCount);
}
