namespace JobScheduler.JobOrchestrator.Api.Workers;

internal static partial class OrchestratorWorkersLog
{
    // The stuck-run loop is not tied to a shard.
    public const int NoShard = -1;

    [LoggerMessage(
        EventId = 4201,
        Level = LogLevel.Information,
        Message = "Claimed shard={ShardId} pending={Pending} lockFailed={LockFailed} lookAhead={LookAhead}")]
    public static partial void Claimed(ILogger logger, int shardId, int pending, int lockFailed, TimeSpan lookAhead);

    [LoggerMessage(
        EventId = 4202,
        Level = LogLevel.Information,
        Message = "Relayed run outbox shard={ShardId} execute={Execute} failed={Failed}")]
    public static partial void Relayed(ILogger logger, int shardId, int execute, int failed);

    [LoggerMessage(
        EventId = 4203,
        Level = LogLevel.Warning,
        Message = "Loop {Loop} iteration failed shard={ShardId}")]
    public static partial void LoopFailed(ILogger logger, Exception exception, string loop, int shardId);

    [LoggerMessage(
        EventId = 4204,
        Level = LogLevel.Information,
        Message = "Status event run={RunId} status={Status} outcome={Outcome}")]
    public static partial void StatusEvent(ILogger logger, Guid runId, string status, StatusEventOutcome outcome);

    [LoggerMessage(
        EventId = 4205,
        Level = LogLevel.Warning,
        Message = "Unexpected subject {Subject} id={MessageId}, abandoning")]
    public static partial void UnexpectedSubject(ILogger logger, string subject, string messageId);
}
