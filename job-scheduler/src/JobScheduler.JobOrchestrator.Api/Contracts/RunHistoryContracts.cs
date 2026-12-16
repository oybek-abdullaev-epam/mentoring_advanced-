using JobScheduler.Dal.Contracts;

namespace JobScheduler.JobOrchestrator.Api.Contracts;

public sealed record RunHistoryPageResponse(Guid JobId, IReadOnlyList<RunHistoryItemResponse> Items, DateTime? NextBefore);

public sealed record RunHistoryItemResponse(
    Guid RunId,
    DateTime ScheduledFor,
    JobRunStatus Status,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    string? ErrorSummary);
