using JobScheduler.Dal.Connections;
using Microsoft.Extensions.Logging;

namespace JobScheduler.JobManager;

internal static partial class JobManagerLog
{
    private const string NoJob = "-";

    // Records what the BL asked for. DAL log 1006 records what was applied.
    public static void Read(ILogger logger, string operation, Guid userId, Guid? jobId, ConsistencyLevel level)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            LogRead(logger, operation, userId, jobId?.ToString() ?? NoJob, level);
        }
    }

    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Debug,
        Message = "{Operation} user={UserId} job={JobId} consistency={Level}")]
    private static partial void LogRead(ILogger logger, string operation, Guid userId, string jobId, ConsistencyLevel level);
}
