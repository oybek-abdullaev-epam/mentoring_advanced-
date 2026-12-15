using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.Messaging;

namespace JobScheduler.JobOrchestrator.Api.Workers;

internal sealed class RunStatusHandler(IRunService runs, ILogger<RunStatusHandler> logger) : IMessageHandler
{
    public async Task<MessageDisposition> HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        var status = JsonSerializer.Deserialize<RunStatusMessage>(message.Body, Json.Default)
            ?? throw new InvalidOperationException("The status message has an empty body.");

        using var scope = logger.BeginScope("MessageId={MessageId} JobId={JobId}", message.MessageId, status.JobId);
        var outcome = await runs.ApplyStatusEventAsync(
                new RunKey(status.RunId, status.JobId, status.ScheduledFor),
                status.Status,
                status.StartedAt,
                status.FinishedAt,
                status.ErrorSummary,
                ct)
            .ConfigureAwait(false);

        OrchestratorWorkersLog.StatusEvent(logger, status.RunId, status.Status.ToString(), outcome);

        return outcome switch
        {
            StatusEventOutcome.Applied or StatusEventOutcome.AlreadyApplied or StatusEventOutcome.Late => MessageDisposition.Complete,
            _ => MessageDisposition.Abandon,
        };
    }
}
