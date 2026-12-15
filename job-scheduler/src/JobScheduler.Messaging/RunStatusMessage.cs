using JobScheduler.Dal.Contracts;

namespace JobScheduler.Messaging;

public sealed record RunStatusMessage
{
    public required Guid RunId { get; init; }
    public required Guid JobId { get; init; }
    public required DateTime ScheduledFor { get; init; }
    public required JobRunStatus Status { get; init; }
    public required DateTime StartedAt { get; init; }
    public DateTime? FinishedAt { get; init; }
    public int? HttpStatusCode { get; init; }
    public string? ErrorSummary { get; init; }
}
