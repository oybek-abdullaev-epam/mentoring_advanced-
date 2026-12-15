using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace JobScheduler.Messaging.Tests;

public class ServiceBusMessagePublisherTests
{
    private readonly ServiceBusClient _client = Substitute.For<ServiceBusClient>();
    private readonly ServiceBusSender _statusSender = Substitute.For<ServiceBusSender>();
    private readonly ServiceBusSender _executeSender = Substitute.For<ServiceBusSender>();
    private readonly FakeLogger<ServiceBusMessagePublisher> _logger = new();
    private readonly ServiceBusMessagePublisher _publisher;

    public ServiceBusMessagePublisherTests()
    {
        _client.CreateSender("job-status").Returns(_statusSender);
        _client.CreateSender("job-execution").Returns(_executeSender);
        _publisher = new ServiceBusMessagePublisher(_client, _logger);
    }

    [Fact]
    public async Task PublishAsync_sends_through_the_entity_sender_and_caches_it()
    {
        await _publisher.PublishAsync(TestData.Outgoing(), CancellationToken.None);
        await _publisher.PublishAsync(TestData.Outgoing(), CancellationToken.None);

        await _statusSender.Received(2).SendMessageAsync(
            Arg.Is<ServiceBusMessage>(m => m.MessageId == "run-1:started"), Arg.Any<CancellationToken>());
        await _executeSender.DidNotReceiveWithAnyArgs().SendMessageAsync(default!, TestContext.Current.CancellationToken);
        _client.Received(1).CreateSender("job-status");
        Assert.Contains(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4001);
    }

    [Fact]
    public async Task ScheduleAsync_returns_the_sequence_number()
    {
        var enqueueAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        _executeSender.ScheduleMessageAsync(Arg.Any<ServiceBusMessage>(), enqueueAt, Arg.Any<CancellationToken>()).Returns(42L);

        var sequence = await _publisher.ScheduleAsync(TestData.Outgoing("job-execution"), enqueueAt, CancellationToken.None);

        Assert.Equal(42L, sequence);
        var log = Assert.Single(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4002);
        Assert.Contains("seq=42", log.Message);
    }

    [Fact]
    public async Task PublishAsync_logs_and_rethrows_a_sender_failure()
    {
        _statusSender.SendMessageAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("boom")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _publisher.PublishAsync(TestData.Outgoing(), CancellationToken.None));

        var log = Assert.Single(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4003);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, log.Level);
        Assert.IsType<InvalidOperationException>(log.Exception);
    }

    [Fact]
    public async Task ScheduleAsync_logs_and_rethrows_a_sender_failure()
    {
        _executeSender.ScheduleMessageAsync(default!, default, TestContext.Current.CancellationToken).ThrowsAsyncForAnyArgs(new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _publisher.ScheduleAsync(TestData.Outgoing("job-execution"), DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Single(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4003);
    }
}
