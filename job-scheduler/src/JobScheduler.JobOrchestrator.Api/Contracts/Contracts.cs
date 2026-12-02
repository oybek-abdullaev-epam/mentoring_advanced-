using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.JobOrchestrator.Api.Contracts;

public sealed record SnapshotUpsertResponse(SnapshotUpsertResult Result);

// ScheduledFor is part of the run key (the partition key), so it must be UTC ('Z').
public sealed record StatusReportRequest(Guid JobId, DateTime ScheduledFor, JobRunStatus Status, string? ErrorSummary);

public sealed record StatusReportResponse(JobRunStatus Status);

public sealed record StatusConflictResponse(JobRunStatus Current);

public sealed record ShardResponse(int ShardId, int FirstBucket, int LastBucket);
