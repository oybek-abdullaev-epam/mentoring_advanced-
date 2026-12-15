using System.Net;
using JobScheduler.Dal.Contracts;
using JobScheduler.Messaging;

namespace JobScheduler.Runner.Tests;

public class ExecuteJobHandlerTests
{
    private readonly RunnerHarness _h = new();

    private int LogCount(int eventId) => _h.Logger.Collector.GetSnapshot().Count(r => r.Id.Id == eventId);

    [Fact]
    public async Task Deadline_already_passed_completes_without_publish_or_http()
    {
        _h.Run = RunnerHarness.RunPayload(deadlineIn: TimeSpan.FromMinutes(-1));

        var result = await _h.HandleAsync();

        Assert.Equal(MessageDisposition.Complete, result);
        Assert.Empty(_h.Calls);
        Assert.Equal(1, LogCount(5002));
    }

    [Fact]
    public async Task RunStarted_publish_failure_abandons_without_http()
    {
        _h.PublishFails = _ => true;

        var result = await _h.HandleAsync();

        Assert.Equal(MessageDisposition.Abandon, result);
        Assert.Equal(["RunStarted"], _h.Calls);
    }

    [Fact]
    public async Task Failed_completion_does_not_call_the_endpoint()
    {
        _h.CompleteAction = _ => throw new InvalidOperationException("lock lost");

        var result = await _h.HandleAsync();

        Assert.Equal(MessageDisposition.AlreadySettled, result);
        Assert.Equal(["RunStarted", "complete"], _h.Calls);
        Assert.Equal(1, LogCount(5005));
    }

    [Fact]
    public async Task Success_runs_in_order_and_reports_Succeeded()
    {
        var result = await _h.HandleAsync();

        Assert.Equal(MessageDisposition.AlreadySettled, result);
        Assert.Equal(["RunStarted", "complete", "http", "RunCompleted"], _h.Calls);
        var started = _h.Published[0];
        Assert.Equal(JobRunStatus.Running, started.Status);
        Assert.Equal(RunnerHarness.Scheduled, started.StartedAt);
        var completed = _h.Published[1];
        Assert.Equal(JobRunStatus.Succeeded, completed.Status);
        Assert.Equal(200, completed.HttpStatusCode);
        Assert.Null(completed.ErrorSummary);
        Assert.NotNull(completed.FinishedAt);
        Assert.Equal(1, LogCount(5001));
        Assert.Equal(1, LogCount(5003));
    }

    [Fact]
    public async Task Status_message_envelope_follows_the_spec()
    {
        await _h.HandleAsync();

        var sent = _h.Sent;
        Assert.Equal(["aaaaaaaa-0000-0000-0000-000000000001:started", "aaaaaaaa-0000-0000-0000-000000000001:completed"],
            sent.Select(m => m.MessageId));
        Assert.All(sent, m =>
        {
            Assert.Equal("job-status", m.Entity);
            Assert.Equal("aaaaaaaa-0000-0000-0000-000000000001", m.CorrelationId);
            Assert.Equal("runner", m.Source);
            Assert.Equal(_h.Run.JobId, m.JobId);
        });
    }

    [Fact]
    public async Task Non_2xx_reports_Failed_with_code_and_reason()
    {
        _h.Http = FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable);

        await _h.HandleAsync();

        var completed = _h.Published[^1];
        Assert.Equal(JobRunStatus.Failed, completed.Status);
        Assert.Equal(503, completed.HttpStatusCode);
        Assert.Equal("503 Service Unavailable", completed.ErrorSummary);
    }

    [Fact]
    public async Task Http_blocked_until_the_deadline_reports_Failed_without_a_code()
    {
        _h.Http = FakeHttpHandler.BlockUntilCancelled();
        _h.Run = RunnerHarness.RunPayload(deadlineIn: TimeSpan.FromSeconds(30));

        await _h.HandleAsync();

        var completed = _h.Published[^1];
        Assert.Equal(JobRunStatus.Failed, completed.Status);
        Assert.Null(completed.HttpStatusCode);
        Assert.Contains("deadline", completed.ErrorSummary);
        Assert.True(completed.FinishedAt >= _h.Run.Deadline);
    }

    [Fact]
    public async Task Http_exception_reports_Failed_with_the_message()
    {
        _h.Http = new FakeHttpHandler((_, _) => throw new HttpRequestException("connection refused"));

        await _h.HandleAsync();

        var completed = _h.Published[^1];
        Assert.Equal(JobRunStatus.Failed, completed.Status);
        Assert.Null(completed.HttpStatusCode);
        Assert.Equal("connection refused", completed.ErrorSummary);
    }

    [Fact]
    public async Task Long_error_text_is_truncated_to_1000_characters()
    {
        _h.Http = new FakeHttpHandler((_, _) => throw new HttpRequestException(new string('x', 5000)));

        await _h.HandleAsync();

        Assert.Equal(1000, _h.Published[^1].ErrorSummary!.Length);
    }

    [Fact]
    public async Task Post_request_has_url_headers_idempotency_key_and_json_body()
    {
        _h.Run = RunnerHarness.RunPayload(headers: """{"X-Api-Key":"secret","Content-Type":"application/vnd.test+json"}""");

        await _h.HandleAsync();

        var request = Assert.Single(_h.Http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://example.test/hook?x=1", request.Uri!.ToString());
        Assert.Equal("secret", request.Headers["X-Api-Key"]);
        Assert.Equal("aaaaaaaa-0000-0000-0000-000000000001", request.Headers["Idempotency-Key"]);
        Assert.StartsWith("application/vnd.test+json", request.Headers["Content-Type"]);
        Assert.Equal("""{"k":"v"}""", request.Body);
    }

    [Theory]
    [InlineData(LaunchHttpMethod.PUT, true)]
    [InlineData(LaunchHttpMethod.PATCH, true)]
    [InlineData(LaunchHttpMethod.GET, false)]
    [InlineData(LaunchHttpMethod.DELETE, false)]
    public async Task Body_is_sent_only_for_POST_PUT_and_PATCH(LaunchHttpMethod method, bool hasBody)
    {
        _h.Run = RunnerHarness.RunPayload(method: method);

        await _h.HandleAsync();

        var request = Assert.Single(_h.Http.Requests);
        Assert.Equal(new HttpMethod(method.ToString()), request.Method);
        Assert.Equal(hasBody, request.Body is not null);
        Assert.Equal("aaaaaaaa-0000-0000-0000-000000000001", request.Headers["Idempotency-Key"]);
    }

    [Fact]
    public async Task Idempotency_key_wins_over_a_job_header()
    {
        _h.Run = RunnerHarness.RunPayload(headers: """{"Idempotency-Key":"mine"}""");

        await _h.HandleAsync();

        Assert.Equal("aaaaaaaa-0000-0000-0000-000000000001", _h.Http.Requests[0].Headers["Idempotency-Key"]);
    }

    [Fact]
    public async Task Completed_publish_is_retried_with_growing_delays()
    {
        _h.PublishFails = n => n is 2 or 3;

        await _h.HandleAsync();

        var attempts = _h.PublishAttempts.Where(a => a.Subject == "RunCompleted").Select(a => a.At).ToList();
        Assert.Equal(3, attempts.Count);
        var first = attempts[0];
        Assert.InRange((attempts[1] - first).TotalSeconds, 1, 1.6);
        Assert.InRange((attempts[2] - attempts[1]).TotalSeconds, 2, 2.6);
        Assert.Equal(0, LogCount(5004));
    }

    [Fact]
    public async Task Completed_publish_gives_up_at_the_deadline()
    {
        _h.Run = RunnerHarness.RunPayload(deadlineIn: TimeSpan.FromSeconds(20));
        _h.PublishFails = n => n > 1;

        await _h.HandleAsync();

        Assert.Equal(1, LogCount(5004));
        Assert.True(_h.Time.GetUtcNow().UtcDateTime >= _h.Run.Deadline);
        Assert.True(_h.PublishAttempts.Count(a => a.Subject == "RunCompleted") > 1);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task Bad_body_abandons(string body)
    {
        var result = await _h.HandleAsync(body);

        Assert.Equal(MessageDisposition.Abandon, result);
        Assert.Empty(_h.Calls);
    }
}
