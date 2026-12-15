using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Contracts;
using JobScheduler.Messaging;
using Microsoft.Extensions.Options;

namespace JobScheduler.Runner;

internal sealed class RunStatusPublisher(IMessagePublisher publisher, IOptions<MessagingOptions> options)
{
    public Task PublishStartedAsync(ExecuteJobPayload run, DateTime startedAt, CancellationToken ct) =>
        PublishAsync(
            run,
            MessagingNames.RunStarted,
            $"{run.RunId}:started",
            startedAt,
            new RunStatusMessage
            {
                RunId = run.RunId,
                JobId = run.JobId,
                ScheduledFor = run.ScheduledFor,
                Status = JobRunStatus.Running,
                StartedAt = startedAt,
            },
            ct);

    public Task PublishCompletedAsync(
        ExecuteJobPayload run,
        DateTime startedAt,
        DateTime finishedAt,
        JobRunStatus status,
        int? httpStatusCode,
        string? errorSummary,
        CancellationToken ct) =>
        PublishAsync(
            run,
            MessagingNames.RunCompleted,
            $"{run.RunId}:completed",
            finishedAt,
            new RunStatusMessage
            {
                RunId = run.RunId,
                JobId = run.JobId,
                ScheduledFor = run.ScheduledFor,
                Status = status,
                StartedAt = startedAt,
                FinishedAt = finishedAt,
                HttpStatusCode = httpStatusCode,
                ErrorSummary = errorSummary,
            },
            ct);

    private Task PublishAsync(
        ExecuteJobPayload run, string subject, string messageId, DateTime occurredAt, RunStatusMessage body, CancellationToken ct) =>
        publisher.PublishAsync(
            new OutgoingMessage(
                options.Value.Entities.JobStatus,
                subject,
                messageId,
                run.RunId.ToString(),
                MessagingNames.RunnerSource,
                run.JobId,
                occurredAt,
                JsonSerializer.Serialize(body, Json.Default)),
            ct);
}
