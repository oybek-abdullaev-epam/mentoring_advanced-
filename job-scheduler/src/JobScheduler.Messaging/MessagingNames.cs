namespace JobScheduler.Messaging;

public static class MessagingNames
{
    public const string JobEvents = "job-events";
    public const string JobEventsSubscription = "orchestrator";
    public const string JobExecution = "job-execution";
    public const string JobStatus = "job-status";
    public const string JobRunEvents = "job-run-events";

    public const string JobCreated = "JobCreated";
    public const string JobUpdated = "JobUpdated";
    public const string JobDeleted = "JobDeleted";
    public const string ExecuteJob = "ExecuteJob";
    public const string RunStarted = "RunStarted";
    public const string RunCompleted = "RunCompleted";
    public const string JobRunFailed = "JobRunFailed";

    public const string SourceProperty = "source";
    public const string OccurredAtProperty = "occurredAt";
    public const string SchemaVersionProperty = "schemaVersion";
    public const string JobIdProperty = "jobId";

    public const string ContentTypeJson = "application/json";
    public const int SchemaVersion = 1;

    public const string JobManagerSource = "job-manager";
    public const string RunnerSource = "runner";

    public static string OrchestratorSource(int shardId) => $"job-orchestrator/shard-{shardId}";
}
