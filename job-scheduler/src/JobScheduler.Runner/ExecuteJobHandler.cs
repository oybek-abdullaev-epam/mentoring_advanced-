using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Contracts;
using JobScheduler.Messaging;
using Microsoft.Extensions.Logging;

namespace JobScheduler.Runner;

internal sealed class ExecuteJobHandler(
    IHttpClientFactory httpClientFactory,
    RunStatusPublisher statusPublisher,
    RunnerMetrics metrics,
    TimeProvider time,
    ILogger<ExecuteJobHandler> logger) : IMessageHandler
{
    private const int MaxErrorSummaryLength = 1000;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private sealed record HttpOutcome(JobRunStatus Status, int? HttpStatusCode, string? ErrorSummary);

    public async Task<MessageDisposition> HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        using var scope = logger.BeginScope("Worker={Worker}", "Runner");

        ExecuteJobPayload? run;
        try
        {
            run = JsonSerializer.Deserialize<ExecuteJobPayload>(message.Body, Json.Default);
        }
        catch (JsonException)
        {
            return MessageDisposition.Abandon;
        }

        if (run is null)
        {
            return MessageDisposition.Abandon;
        }

        var deadline = AsUtc(run.Deadline);
        var startedAt = Now();
        if (startedAt >= deadline)
        {
            // The stuck-run loop owns TimedOut.
            RunnerLog.RunSkipped(logger, run.RunId, deadline);
            return MessageDisposition.Complete;
        }

        try
        {
            await statusPublisher.PublishStartedAsync(run, startedAt, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The publisher has logged it. Abandon so the broker redelivers.
            return MessageDisposition.Abandon;
        }

        // Settle before calling the endpoint: a lost lock must never lead to a second call.
        try
        {
            await message.CompleteAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RunnerLog.NotCompleted(logger, ex, run.RunId);
            return MessageDisposition.AlreadySettled;
        }

        RunnerLog.RunStarted(logger, run.RunId, run.JobId, run.ScheduledFor, (long)(startedAt - AsUtc(run.ScheduledFor)).TotalMilliseconds);

        var outcome = await CallEndpointAsync(run, deadline, startedAt, ct).ConfigureAwait(false);
        if (outcome is null)
        {
            // Host shutdown. The run stays Running until the stuck-run loop times it out.
            return MessageDisposition.AlreadySettled;
        }

        var finishedAt = Now();
        var duration = finishedAt - startedAt;
        RunnerLog.RunCompleted(logger, run.RunId, outcome.Status.ToString(), outcome.HttpStatusCode, (long)duration.TotalMilliseconds);
        metrics.RecordCompleted(outcome.Status, duration);

        await PublishCompletedAsync(run, deadline, startedAt, finishedAt, outcome, ct).ConfigureAwait(false);
        return MessageDisposition.AlreadySettled;
    }

    private async Task<HttpOutcome?> CallEndpointAsync(ExecuteJobPayload run, DateTime deadline, DateTime startedAt, CancellationToken ct)
    {
        var timeout = deadline - Now();
        using var deadlineCts = new CancellationTokenSource(timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadlineCts.Token);

        try
        {
            using var request = BuildRequest(run);
            using var client = httpClientFactory.CreateClient(ServiceCollectionExtensions.TargetHttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);

            var code = (int)response.StatusCode;
            return response.IsSuccessStatusCode
                ? new HttpOutcome(JobRunStatus.Succeeded, code, null)
                : new HttpOutcome(JobRunStatus.Failed, code, Truncate($"{code} {response.ReasonPhrase ?? response.StatusCode.ToString()}"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException) when (deadlineCts.IsCancellationRequested)
        {
            return new HttpOutcome(JobRunStatus.Failed, null, "Timed out at the run deadline.");
        }
        catch (Exception ex)
        {
            return new HttpOutcome(JobRunStatus.Failed, null, Truncate(ex.Message));
        }
    }

    private static HttpRequestMessage BuildRequest(ExecuteJobPayload run)
    {
        var details = run.LaunchDetails;
        var request = new HttpRequestMessage(new HttpMethod(details.HttpMethod.ToString()), details.Endpoint);

        if (details.HttpMethod is LaunchHttpMethod.POST or LaunchHttpMethod.PUT or LaunchHttpMethod.PATCH
            && !string.IsNullOrEmpty(details.Payload))
        {
            request.Content = new StringContent(details.Payload, Encoding.UTF8, MessagingNames.ContentTypeJson);
        }

        if (!string.IsNullOrWhiteSpace(details.Headers))
        {
            using var document = JsonDocument.Parse(details.Headers);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var header in document.RootElement.EnumerateObject())
                {
                    AddHeader(request, header.Name, header.Value.ValueKind == JsonValueKind.String ? header.Value.GetString()! : header.Value.GetRawText());
                }
            }
        }

        request.Headers.Remove("Idempotency-Key");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", run.RunId.ToString());
        return request;
    }

    private static void AddHeader(HttpRequestMessage request, string name, string value)
    {
        if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (request.Headers.TryAddWithoutValidation(name, value))
        {
            return;
        }

        // Content headers (Content-Type, ...) belong on the content; a request without a body has nowhere to put them.
        if (request.Content is { } content)
        {
            content.Headers.Remove(name);
            content.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private async Task PublishCompletedAsync(
        ExecuteJobPayload run, DateTime deadline, DateTime startedAt, DateTime finishedAt, HttpOutcome outcome, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            try
            {
                await statusPublisher
                    .PublishCompletedAsync(run, startedAt, finishedAt, outcome.Status, outcome.HttpStatusCode, outcome.ErrorSummary, ct)
                    .ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // The publisher has logged it; retry below.
            }

            var remaining = deadline - Now();
            if (remaining <= TimeSpan.Zero)
            {
                RunnerLog.RunCompletedNotDelivered(logger, run.RunId);
                return;
            }

            try
            {
                await Task.Delay(delay < remaining ? delay : remaining, time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = delay * 2 < MaxRetryDelay ? delay * 2 : MaxRetryDelay;
        }
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    // Payload timestamps are UTC; a missing offset must not be read as local time.
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static string Truncate(string value) =>
        value.Length <= MaxErrorSummaryLength ? value : value[..MaxErrorSummaryLength];
}
