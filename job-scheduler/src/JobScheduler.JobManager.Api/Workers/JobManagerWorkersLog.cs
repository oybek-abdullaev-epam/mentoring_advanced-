namespace JobScheduler.JobManager.Api.Workers;

internal static partial class JobManagerWorkersLog
{
    [LoggerMessage(
        EventId = 4101,
        Level = LogLevel.Information,
        Message = "Relayed job outbox sent={Sent} failed={Failed}")]
    public static partial void Relayed(ILogger logger, int sent, int failed);

    [LoggerMessage(
        EventId = 4102,
        Level = LogLevel.Warning,
        Message = "Loop {Loop} iteration failed")]
    public static partial void LoopFailed(ILogger logger, Exception exception, string loop);
}
