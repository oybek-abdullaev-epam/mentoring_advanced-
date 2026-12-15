namespace JobScheduler.Messaging;

public interface IMessagePublisher
{
    Task PublishAsync(OutgoingMessage message, CancellationToken ct);

    Task<long> ScheduleAsync(OutgoingMessage message, DateTimeOffset enqueueAt, CancellationToken ct);
}
