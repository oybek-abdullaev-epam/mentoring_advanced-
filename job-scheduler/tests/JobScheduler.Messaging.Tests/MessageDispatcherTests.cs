using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging.Testing;

namespace JobScheduler.Messaging.Tests;

public class MessageDispatcherTests
{
    private readonly FakeLogger _logger = new();

    private sealed class FakeActions : IMessageActions
    {
        public int Completed { get; private set; }

        public int Abandoned { get; private set; }

        public Exception? FailWith { get; init; }

        public Task CompleteAsync(CancellationToken ct)
        {
            Completed++;
            return FailWith is null ? Task.CompletedTask : Task.FromException(FailWith);
        }

        public Task AbandonAsync(CancellationToken ct)
        {
            Abandoned++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHandler(Func<IncomingMessage, Task<MessageDisposition>> handle) : IMessageHandler
    {
        public IncomingMessage? Seen { get; private set; }

        public Task<MessageDisposition> HandleAsync(IncomingMessage message, CancellationToken ct)
        {
            Seen = message;
            return handle(message);
        }
    }

    private static ServiceBusReceivedMessage Received(bool withJobId = true) => ServiceBusModelFactory.ServiceBusReceivedMessage(
        body: BinaryData.FromString("""{"x":1}"""),
        messageId: "m-1",
        subject: "RunStarted",
        deliveryCount: 3,
        properties: withJobId ? new Dictionary<string, object> { ["jobId"] = TestData.JobId.ToString() } : null);

    private async Task<(FakeActions Actions, FakeHandler Handler)> Run(
        Func<IncomingMessage, Task<MessageDisposition>> handle, FakeActions? actions = null, bool withJobId = true)
    {
        actions ??= new FakeActions();
        var handler = new FakeHandler(handle);
        await new MessageDispatcher("job-status", handler, _logger).DispatchAsync(Received(withJobId), actions, CancellationToken.None);
        return (actions, handler);
    }

    [Fact]
    public async Task Complete_completes_the_message()
    {
        var (actions, handler) = await Run(_ => Task.FromResult(MessageDisposition.Complete));

        Assert.Equal((1, 0), (actions.Completed, actions.Abandoned));
        Assert.Equal("m-1", handler.Seen!.MessageId);
        Assert.Equal("RunStarted", handler.Seen.Subject);
        Assert.Equal("""{"x":1}""", handler.Seen.Body);
        Assert.Equal(3, handler.Seen.DeliveryCount);
        Assert.Equal(TestData.JobId, handler.Seen.JobId);
        Assert.Contains(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4004);
        Assert.Contains(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4005);
    }

    [Fact]
    public async Task Abandon_abandons_the_message()
    {
        var (actions, _) = await Run(_ => Task.FromResult(MessageDisposition.Abandon));

        Assert.Equal((0, 1), (actions.Completed, actions.Abandoned));
    }

    [Fact]
    public async Task A_handler_exception_abandons_and_logs_4006()
    {
        var (actions, _) = await Run(_ => throw new InvalidOperationException("boom"));

        Assert.Equal((0, 1), (actions.Completed, actions.Abandoned));
        var log = Assert.Single(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4006);
        Assert.IsType<InvalidOperationException>(log.Exception);
    }

    [Fact]
    public async Task AlreadySettled_makes_no_settle_call()
    {
        var (actions, _) = await Run(_ => Task.FromResult(MessageDisposition.AlreadySettled));

        Assert.Equal((0, 0), (actions.Completed, actions.Abandoned));
    }

    [Fact]
    public async Task A_handler_that_completes_early_results_in_exactly_one_complete()
    {
        var (actions, _) = await Run(async m =>
        {
            await m.CompleteAsync(CancellationToken.None);
            return MessageDisposition.AlreadySettled;
        });

        Assert.Equal((1, 0), (actions.Completed, actions.Abandoned));
    }

    [Fact]
    public async Task A_failing_settlement_is_logged_and_not_thrown()
    {
        var actions = new FakeActions { FailWith = new InvalidOperationException("lock lost") };

        await Run(_ => Task.FromResult(MessageDisposition.Complete), actions);

        Assert.Single(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4006);
        Assert.DoesNotContain(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4005);
    }

    [Fact]
    public async Task JobId_is_null_without_the_property()
    {
        var (_, handler) = await Run(_ => Task.FromResult(MessageDisposition.Complete), withJobId: false);

        Assert.Null(handler.Seen!.JobId);
    }
}
