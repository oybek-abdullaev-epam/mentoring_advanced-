using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Contracts;
using JobScheduler.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace JobScheduler.Runner.Tests;

internal sealed record CapturedRequest(HttpMethod Method, Uri? Uri, Dictionary<string, string> Headers, string? Body);

internal sealed class FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    public List<CapturedRequest> Requests { get; } = [];

    public Action? OnCall { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        OnCall?.Invoke();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers)
        {
            headers[h.Key] = string.Join(",", h.Value);
        }

        if (request.Content is not null)
        {
            foreach (var h in request.Content.Headers)
            {
                headers[h.Key] = string.Join(",", h.Value);
            }
        }

        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new CapturedRequest(request.Method, request.RequestUri, headers, body));
        return await respond(request, cancellationToken);
    }

    public static FakeHttpHandler Status(HttpStatusCode code) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(code)));

    public static FakeHttpHandler BlockUntilCancelled() =>
        new(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
}

internal sealed class RunnerHarness
{
    public static readonly DateTime Scheduled = new(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);

    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Time { get; } = new(new DateTimeOffset(Scheduled, TimeSpan.Zero));

    public FakeLogger<ExecuteJobHandler> Logger { get; } = new();

    public IMessagePublisher Publisher { get; } = Substitute.For<IMessagePublisher>();

    public List<string> Calls { get; } = [];

    public List<(string Subject, DateTimeOffset At)> PublishAttempts { get; } = [];

    public List<RunStatusMessage> Published { get; } = [];

    public List<OutgoingMessage> Sent { get; } = [];

    public FakeHttpHandler Http { get; set; } = FakeHttpHandler.Status(HttpStatusCode.OK);

    public Func<int, bool> PublishFails { get; set; } = _ => false;

    public ExecuteJobPayload Run { get; set; } = RunPayload();

    public static ExecuteJobPayload RunPayload(
        LaunchHttpMethod method = LaunchHttpMethod.POST,
        string? headers = null,
        string? payload = """{"k":"v"}""",
        TimeSpan? deadlineIn = null) => new()
    {
        RunId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"),
        JobId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"),
        ScheduledFor = Scheduled,
        Deadline = Scheduled + (deadlineIn ?? TimeSpan.FromMinutes(5)),
        LaunchDetails = new LaunchDetailsPayload
        {
            Endpoint = "https://example.test/hook?x=1",
            HttpMethod = method,
            Headers = headers,
            Payload = payload,
        },
    };

    public Func<CancellationToken, Task> CompleteAction { get; set; } = _ => Task.CompletedTask;

    public IMeterFactory MeterFactory { get; } = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();

    public TimeSpan LongRunningThreshold { get; set; } = TimeSpan.FromSeconds(30);

    public MetricCollector<T> Collect<T>(string instrument) where T : struct =>
        new(MeterFactory, RunnerMetrics.MeterName, instrument);

    public ExecuteJobHandler CreateHandler()
    {
        var attempt = 0;
        Publisher.PublishAsync(Arg.Any<OutgoingMessage>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var message = call.Arg<OutgoingMessage>();
            var n = ++attempt;
            Sent.Add(message);
            PublishAttempts.Add((message.Subject, Time.GetUtcNow()));
            Calls.Add(message.Subject);
            if (PublishFails(n))
            {
                return Task.FromException(new InvalidOperationException("broker down"));
            }

            Published.Add(JsonSerializer.Deserialize<RunStatusMessage>(message.Body, Json.Default)!);
            return Task.CompletedTask;
        });

        Http.OnCall = () => Calls.Add("http");
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(Http, disposeHandler: false));

        return new ExecuteJobHandler(
            factory,
            new RunStatusPublisher(Publisher, Options.Create(new MessagingOptions())),
            new RunnerMetrics(MeterFactory, new RunnerOptions { LongRunningThreshold = LongRunningThreshold }),
            Time,
            Logger);
    }

    public IncomingMessage Message(string? body = null) => new(
        "m-1",
        MessagingNames.ExecuteJob,
        body ?? JsonSerializer.Serialize(Run, Json.Default),
        1,
        Run.JobId,
        DateTimeOffset.UtcNow,
        async ct =>
        {
            Calls.Add("complete");
            await CompleteAction(ct);
        });

    public async Task<MessageDisposition> HandleAsync(string? body = null)
    {
        var handler = CreateHandler();
        var task = handler.HandleAsync(Message(body), TestContext.Current.CancellationToken);
        return await PumpAsync(task);
    }

    // Advances the fake clock in small steps until the task finishes, so timers and delays fire.
    public async Task<T> PumpAsync<T>(Task<T> task, TimeSpan? step = null)
    {
        for (var i = 0; i < 2000 && !task.IsCompleted; i++)
        {
            await Task.Delay(1, TestContext.Current.CancellationToken);
            Time.Advance(step ?? TimeSpan.FromMilliseconds(500));
        }

        return await task;
    }
}
