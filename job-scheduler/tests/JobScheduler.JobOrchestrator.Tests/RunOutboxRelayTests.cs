using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.JobOrchestrator.Api.Workers;
using JobScheduler.Messaging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace JobScheduler.JobOrchestrator.Tests;

public sealed class RunOutboxRelayTests
{
    private static readonly DateTime Created = new(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly IJobRunRepository _runs = Doubles.RunRepository();
    private readonly IMessagePublisher _publisher = Substitute.For<IMessagePublisher>();
    private readonly FakeTimeProvider _time = new();
    private readonly FakeLogger<RunOutboxRelay> _logger = new();

    public RunOutboxRelayTests()
    {
        _publisher.ScheduleAsync(default!, default, default).ReturnsForAnyArgs(42L);
        _runs.GetPendingRunOutboxAsync(default, default, default).ReturnsForAnyArgs<IReadOnlyList<RunOutboxMessage>>([]);
    }

    private RunOutboxRelay Relay(int batchSize = 100) => new(
        _runs,
        _publisher,
        new FakeShardedFactory(),
        Options.Create(new RelayOptions { BatchSize = batchSize }),
        Options.Create(new MessagingOptions()),
        _time,
        _logger);

    private static ExecuteJobPayload ExecutePayload() => new()
    {
        RunId = Guid.NewGuid(),
        JobId = Guid.NewGuid(),
        ScheduledFor = Created.AddMinutes(1),
        Deadline = Created.AddMinutes(6),
        LaunchDetails = new LaunchDetailsPayload { Endpoint = "https://example.com/hook", HttpMethod = LaunchHttpMethod.POST },
    };

    private static RunOutboxMessage ExecuteRow(ExecuteJobPayload payload, int shardId = 1) => new()
    {
        Id = Guid.NewGuid(),
        RunId = payload.RunId,
        EventType = RunOutboxEventType.ExecuteJob,
        Payload = JsonSerializer.Serialize(payload, Json.Default),
        ScheduledEnqueueAt = payload.ScheduledFor,
        CreatedAt = Created,
        Attempts = 0,
        ShardId = shardId,
    };

    private static JobRunFailedPayload FailedPayload() => new()
    {
        RunId = Guid.NewGuid(),
        JobId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        ScheduledFor = Created,
        Status = JobRunStatus.Failed,
        ErrorSummary = "503 Service Unavailable",
        OccurredAt = Created.AddSeconds(5),
    };

    private static RunOutboxMessage FailureRow(JobRunFailedPayload payload, int shardId = 1) => new()
    {
        Id = Guid.NewGuid(),
        RunId = payload.RunId,
        EventType = RunOutboxEventType.NotifyFailure,
        Payload = JsonSerializer.Serialize(payload, Json.Default),
        ScheduledEnqueueAt = payload.OccurredAt,
        CreatedAt = Created.AddSeconds(5),
        Attempts = 0,
        ShardId = shardId,
    };

    private void Pending(int shardId, params RunOutboxMessage[] rows) =>
        _runs.GetPendingRunOutboxAsync(Arg.Is<int>(s => s == shardId), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(rows);

    [Fact]
    public async Task ExecuteJob_row_is_scheduled_then_its_sequence_number_stored_then_marked_processed()
    {
        var payload = ExecutePayload();
        var row = ExecuteRow(payload);
        Pending(1, row);

        var read = await Relay().RunShardOnceAsync(1, TestContext.Current.CancellationToken);

        Assert.Equal(1, read);
        var expectedKey = new RunKey(payload.RunId, payload.JobId, payload.ScheduledFor);
        Received.InOrder(() =>
        {
            _publisher.ScheduleAsync(
                Arg.Is<OutgoingMessage>(m =>
                    m.Entity == MessagingNames.JobExecution
                    && m.Subject == MessagingNames.ExecuteJob
                    && m.MessageId == payload.RunId.ToString()
                    && m.CorrelationId == payload.RunId.ToString()
                    && m.Source == "job-orchestrator/shard-1"
                    && m.JobId == payload.JobId
                    && m.OccurredAt == row.CreatedAt
                    && m.Body == row.Payload),
                new DateTimeOffset(payload.ScheduledFor, TimeSpan.Zero),
                Arg.Any<CancellationToken>());
            _runs.SetServiceBusSequenceNumberAsync(expectedKey, 42L, Arg.Any<CancellationToken>());
            _runs.MarkRunOutboxProcessedAsync(1, row.Id, row.CreatedAt, Arg.Any<CancellationToken>());
        });
        Assert.True(WorkerTestSupport.Logged(_logger, 4202));
    }

    [Fact]
    public async Task NotifyFailure_row_is_published_to_the_run_events_topic_then_marked_processed()
    {
        var payload = FailedPayload();
        var row = FailureRow(payload, shardId: 0);
        Pending(0, row);

        await Relay().RunShardOnceAsync(0, TestContext.Current.CancellationToken);

        Received.InOrder(() =>
        {
            _publisher.PublishAsync(
                Arg.Is<OutgoingMessage>(m =>
                    m.Entity == MessagingNames.JobRunEvents
                    && m.Subject == MessagingNames.JobRunFailed
                    && m.MessageId == $"{payload.RunId}:failed"
                    && m.CorrelationId == payload.RunId.ToString()
                    && m.Source == "job-orchestrator/shard-0"
                    && m.JobId == payload.JobId
                    && m.Body == row.Payload),
                Arg.Any<CancellationToken>());
            _runs.MarkRunOutboxProcessedAsync(0, row.Id, row.CreatedAt, Arg.Any<CancellationToken>());
        });
        await _runs.DidNotReceive().SetServiceBusSequenceNumberAsync(Arg.Any<RunKey>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_publish_failure_stops_the_batch_and_marks_nothing()
    {
        var first = ExecuteRow(ExecutePayload());
        var second = ExecuteRow(ExecutePayload());
        Pending(1, first, second);
        _publisher.ScheduleAsync(Arg.Any<OutgoingMessage>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("broker down"));

        var read = await Relay().RunShardOnceAsync(1, TestContext.Current.CancellationToken);

        Assert.Equal(2, read);
        Assert.Equal(1, WorkerTestSupport.Calls(_publisher, nameof(IMessagePublisher.ScheduleAsync)));
        await _runs.DidNotReceive().MarkRunOutboxProcessedAsync(Arg.Any<int>(), Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _runs.DidNotReceive().SetServiceBusSequenceNumberAsync(Arg.Any<RunKey>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        Assert.True(WorkerTestSupport.Logged(_logger, 4203));
    }

    [Fact]
    public async Task An_empty_outbox_logs_nothing()
    {
        var read = await Relay().RunShardOnceAsync(0, TestContext.Current.CancellationToken);

        Assert.Equal(0, read);
        Assert.False(WorkerTestSupport.Logged(_logger, 4202));
    }

    [Fact]
    public async Task ExecuteAsync_waits_the_interval_after_a_failed_publish_on_a_full_batch()
    {
        Pending(1, ExecuteRow(ExecutePayload()));
        _publisher.ScheduleAsync(Arg.Any<OutgoingMessage>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("broker down"));
        var relay = Relay(batchSize: 1);
        int Reads() => _runs.ReceivedArgs(nameof(IJobRunRepository.GetPendingRunOutboxAsync)).Count(a => (int)a[0]! == 1);

        await relay.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WorkerTestSupport.UntilAsync(() => Reads() == 1, "the first read of shard 1");
            await WorkerTestSupport.SettleAsync();
            Assert.Equal(1, Reads());

            _time.Advance(new RelayOptions().Interval);

            await WorkerTestSupport.UntilAsync(() => Reads() == 2, "the read after the interval");
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_reads_again_at_once_after_a_full_batch_that_succeeded()
    {
        IReadOnlyList<RunOutboxMessage> one = [ExecuteRow(ExecutePayload())];
        IReadOnlyList<RunOutboxMessage> none = [];
        _runs.GetPendingRunOutboxAsync(Arg.Is<int>(s => s == 1), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(one, none);
        var relay = Relay(batchSize: 1);
        int Reads() => _runs.ReceivedArgs(nameof(IJobRunRepository.GetPendingRunOutboxAsync)).Count(a => (int)a[0]! == 1);

        await relay.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WorkerTestSupport.UntilAsync(() => Reads() == 2, "two reads without waiting");
            await WorkerTestSupport.SettleAsync();
            Assert.Equal(2, Reads());
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }
}
