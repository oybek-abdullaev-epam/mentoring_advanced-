namespace JobScheduler.Messaging;

public sealed record OutgoingMessage(
    string Entity,
    string Subject,
    string MessageId,
    string CorrelationId,
    string Source,
    Guid JobId,
    DateTime OccurredAt,
    string Body);
