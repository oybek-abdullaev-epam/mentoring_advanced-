using JobScheduler.Dal.Connections;
using Microsoft.Extensions.Logging;

namespace JobScheduler.Dal.Consistency;

internal static partial class ConsistencyLog
{
    private const string NoKey = "-";

    public static void Decision(ILogger logger, string operation, ConsistencyDecision decision, string? key = null)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            LogDecision(logger, operation, decision.Requested, decision.Effective, decision.Reason, decision.Role, key ?? NoKey);
        }
    }

    [LoggerMessage(
        EventId = 1006,
        Level = LogLevel.Debug,
        Message = "{Operation} consistency requested={Requested} effective={Effective} reason={Reason} role={Role} key={Key}")]
    private static partial void LogDecision(ILogger logger, string operation, ConsistencyLevel requested, ConsistencyLevel effective, string reason, DbRole role, string key);
}
