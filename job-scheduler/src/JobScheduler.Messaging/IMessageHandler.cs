namespace JobScheduler.Messaging;

public interface IMessageHandler
{
    Task<MessageDisposition> HandleAsync(IncomingMessage message, CancellationToken ct);
}
