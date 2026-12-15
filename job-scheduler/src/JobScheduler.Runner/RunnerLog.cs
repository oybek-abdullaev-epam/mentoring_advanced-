using Microsoft.Extensions.Logging;

namespace JobScheduler.Runner;

internal static partial class RunnerLog
{
    [LoggerMessage(
        EventId = 5001,
        Level = LogLevel.Information,
        Message = "Run started run={RunId} job={JobId} scheduledFor={ScheduledFor:o} delay={StartDelayMs}ms")]
    public static partial void RunStarted(ILogger logger, Guid runId, Guid jobId, DateTime scheduledFor, long startDelayMs);

    [LoggerMessage(
        EventId = 5002,
        Level = LogLevel.Warning,
        Message = "Run skipped, deadline passed run={RunId} deadline={Deadline:o}")]
    public static partial void RunSkipped(ILogger logger, Guid runId, DateTime deadline);

    [LoggerMessage(
        EventId = 5003,
        Level = LogLevel.Information,
        Message = "Run completed run={RunId} status={Status} http={HttpStatusCode} duration={DurationMs}ms")]
    public static partial void RunCompleted(ILogger logger, Guid runId, string status, int? httpStatusCode, long durationMs);

    [LoggerMessage(
        EventId = 5004,
        Level = LogLevel.Error,
        Message = "RunCompleted not delivered before deadline run={RunId}")]
    public static partial void RunCompletedNotDelivered(ILogger logger, Guid runId);

    [LoggerMessage(
        EventId = 5005,
        Level = LogLevel.Warning,
        Message = "ExecuteJob not completed, endpoint not called run={RunId}")]
    public static partial void NotCompleted(ILogger logger, Exception exception, Guid runId);
}
