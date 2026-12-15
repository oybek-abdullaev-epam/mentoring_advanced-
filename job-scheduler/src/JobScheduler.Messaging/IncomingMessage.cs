namespace JobScheduler.Messaging;

public sealed class IncomingMessage(
    string messageId,
    string? subject,
    string body,
    int deliveryCount,
    Guid? jobId,
    DateTimeOffset enqueuedTime,
    Func<CancellationToken, Task> complete)
{
    public string MessageId { get; } = messageId;

    public string? Subject { get; } = subject;

    public string Body { get; } = body;

    public int DeliveryCount { get; } = deliveryCount;

    public Guid? JobId { get; } = jobId;

    public DateTimeOffset EnqueuedTime { get; } = enqueuedTime;

    // Lets a handler settle before it finishes; it must then return AlreadySettled.
    public Task CompleteAsync(CancellationToken ct) => complete(ct);
}
