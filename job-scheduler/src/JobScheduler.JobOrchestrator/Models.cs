using JobScheduler.Dal.Contracts;

namespace JobScheduler.JobOrchestrator;

public enum StatusReportOutcome
{
    Updated,
    AlreadyInState,
    NotFound,
    Conflict,
    InvalidTransition,
}

public enum StatusEventOutcome
{
    Applied,
    AlreadyApplied,
    Late,
    Retry,
    NotFound,
}

// Current is the run's status as read from the primary; null only for NotFound.
public sealed record StatusReportResult(StatusReportOutcome Outcome, JobRunStatus? Current);

public sealed record TimeOutSummary(int Candidates, int TimedOut, int Skipped);

public sealed record ShardInfo(int ShardId, int FirstBucket, int LastBucket);
