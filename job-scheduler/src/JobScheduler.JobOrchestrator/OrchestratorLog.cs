using JobScheduler.Dal.Connections;
using Microsoft.Extensions.Logging;

namespace JobScheduler.JobOrchestrator;

internal static partial class OrchestratorLog
{
    private const string None = "-";

    // Records what the BL asked for. DAL log 1006 records what was applied.
    public static void Read(ILogger logger, string operation, Guid? jobId, Guid? runId, ConsistencyLevel level)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            LogRead(logger, operation, jobId?.ToString() ?? None, runId?.ToString() ?? None, level);
        }
    }

    public static void TimeOut(ILogger logger, Guid runId, bool timedOut) =>
        LogTimeOut(logger, runId, timedOut ? "TimedOut" : "Skipped");

    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Debug,
        Message = "{Operation} job={JobId} run={RunId} consistency={Level}")]
    private static partial void LogRead(ILogger logger, string operation, string jobId, string runId, ConsistencyLevel level);

    [LoggerMessage(
        EventId = 3002,
        Level = LogLevel.Information,
        Message = "TimeOut run={RunId} result={Result}")]
    private static partial void LogTimeOut(ILogger logger, Guid runId, string result);
}
