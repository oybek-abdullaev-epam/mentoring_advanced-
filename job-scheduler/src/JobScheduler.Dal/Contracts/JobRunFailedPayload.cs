namespace JobScheduler.Dal.Contracts;

public sealed record JobRunFailedPayload
{
    public required Guid RunId { get; init; }
    public required Guid JobId { get; init; }
    public required Guid UserId { get; init; }
    public required DateTime ScheduledFor { get; init; }
    public required JobRunStatus Status { get; init; }
    public string? ErrorSummary { get; init; }
    public required DateTime OccurredAt { get; init; }
}
