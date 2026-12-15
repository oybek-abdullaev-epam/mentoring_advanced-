using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobDetails;
using JobScheduler.JobManager.Api.Workers;
using JobScheduler.Messaging;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace JobScheduler.JobManager.Tests;

public sealed class JobOutboxRelayTests
{
    private static readonly DateTime Created = new(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly IJobRepository _repository = Substitute.For<IJobRepository>();
    private readonly IMessagePublisher _publisher = Substitute.For<IMessagePublisher>();
    private readonly FakeTimeProvider _time = new();

    private static JobOutboxMessage Row(int n, OutboxEventType type = OutboxEventType.JobCreated) => new()
    {
        Id = Guid.Parse($"00000000-0000-0000-0000-00000000000{n}"),
        JobId = Guid.Parse($"11111111-1111-1111-1111-11111111111{n}"),
        EventType = type,
        JobVersion = 1,
        Payload = $$"""{"jobId":"row-{{n}}","name":"ü"}""",
        CreatedAt = Created.AddSeconds(n),
        Attempts = 0,
    };

    private JobOutboxRelay Relay(int batchSize = 100) => new(
        _repository,
        _publisher,
        Options.Create(new JobOutboxRelayOptions { BatchSize = batchSize }),
        Options.Create(new MessagingOptions()),
        _time,
        NullLogger<JobOutboxRelay>.Instance);

    [Fact]
    public async Task RunOnce_publishes_pending_rows_in_order_and_marks_them_processed()
    {
        var rows = new[] { Row(1), Row(2, OutboxEventType.JobUpdated) };
        _repository.GetPendingOutboxAsync(100, Arg.Any<CancellationToken>()).Returns(rows);

        var read = await Relay().RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, read);
        var published = _publisher.ReceivedCalls()
            .Select(c => (OutgoingMessage)c.GetArguments()[0]!)
            .ToArray();
        Assert.Equal(2, published.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            Assert.Equal(
                new OutgoingMessage(
                    MessagingNames.JobEvents,
                    row.EventType.ToString(),
                    row.Id.ToString(),
                    row.JobId.ToString(),
                    MessagingNames.JobManagerSource,
                    row.JobId,
                    row.CreatedAt,
                    row.Payload),
                published[i]);
        }

        Received.InOrder(() =>
        {
            _publisher.PublishAsync(Arg.Is<OutgoingMessage>(m => m.MessageId == rows[0].Id.ToString()), Arg.Any<CancellationToken>());
            _repository.MarkOutboxProcessedAsync(rows[0].Id, Arg.Any<CancellationToken>());
            _publisher.PublishAsync(Arg.Is<OutgoingMessage>(m => m.MessageId == rows[1].Id.ToString()), Arg.Any<CancellationToken>());
            _repository.MarkOutboxProcessedAsync(rows[1].Id, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task RunOnce_stops_the_batch_and_marks_a_failed_attempt_when_publish_throws()
    {
        var rows = new[] { Row(1), Row(2) };
        _repository.GetPendingOutboxAsync(100, Arg.Any<CancellationToken>()).Returns(rows);
        _publisher.PublishAsync(Arg.Any<OutgoingMessage>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("broker down"));

        var read = await Relay().RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, read);
        await _repository.Received(1).MarkOutboxFailedAttemptAsync(rows[0].Id, Arg.Any<CancellationToken>());
        await _publisher.Received(1).PublishAsync(Arg.Any<OutgoingMessage>(), Arg.Any<CancellationToken>());
        await _repository.DidNotReceive().MarkOutboxProcessedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_reads_again_at_once_after_a_full_batch_and_otherwise_waits_the_interval()
    {
        var batch = new[] { Row(1), Row(2) };
        _repository.GetPendingOutboxAsync(2, Arg.Any<CancellationToken>())
            .Returns(batch, [], []);
        var relay = Relay(batchSize: 2);

        await relay.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WaitForReadsAsync(2);
            Assert.Equal(2, ReadCount());

            _time.Advance(TimeSpan.FromSeconds(1));
            await WaitForReadsAsync(3);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_keeps_running_after_an_iteration_throws()
    {
        _repository.GetPendingOutboxAsync(100, Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("sql down"), _ => Task.FromResult<IReadOnlyList<JobOutboxMessage>>([]));
        var relay = Relay();

        await relay.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WaitForReadsAsync(1);
            _time.Advance(TimeSpan.FromSeconds(1));
            await WaitForReadsAsync(2);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_waits_the_interval_after_a_failed_publish_on_a_full_batch()
    {
        var batch = new[] { Row(1), Row(2) };
        _repository.GetPendingOutboxAsync(2, Arg.Any<CancellationToken>()).Returns(batch);
        _publisher.PublishAsync(Arg.Any<OutgoingMessage>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("broker down"));
        var relay = Relay(batchSize: 2);

        await relay.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WaitForReadsAsync(1);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Equal(1, ReadCount());

            _time.Advance(TimeSpan.FromSeconds(1));
            await WaitForReadsAsync(2);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Options_are_validated_when_first_read()
    {
        Assert.Throws<OptionsValidationException>(() => ReadOptions("00:00:00", "100"));
        Assert.Throws<OptionsValidationException>(() => ReadOptions("00:00:01", "0"));
        Assert.Throws<OptionsValidationException>(() => ReadOptions("00:00:01", "1001"));

        var ok = ReadOptions("00:00:02", "5");
        Assert.Equal(TimeSpan.FromSeconds(2), ok.Interval);
        Assert.Equal(5, ok.BatchSize);
    }

    [Fact]
    public void Messaging_disabled_registers_no_relay_and_the_host_starts()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        Assert.DoesNotContain(factory.Services.GetServices<IHostedService>(), s => s is JobOutboxRelay);
    }

    private int ReadCount() =>
        _repository.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IJobRepository.GetPendingOutboxAsync));

    private async Task WaitForReadsAsync(int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (ReadCount() < expected)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Expected {expected} reads, saw {ReadCount()}.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static JobOutboxRelayOptions ReadOptions(string interval, string batchSize)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JobManager:OutboxRelay:Interval"] = interval,
                ["JobManager:OutboxRelay:BatchSize"] = batchSize,
            })
            .Build();

        using var provider = new ServiceCollection().AddJobOutboxRelay(configuration).BuildServiceProvider();
        return provider.GetRequiredService<IOptions<JobOutboxRelayOptions>>().Value;
    }
}
