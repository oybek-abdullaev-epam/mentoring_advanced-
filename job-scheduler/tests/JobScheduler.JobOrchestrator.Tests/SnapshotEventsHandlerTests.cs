using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.JobOrchestrator.Api.Workers;
using JobScheduler.Messaging;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace JobScheduler.JobOrchestrator.Tests;

public sealed class SnapshotEventsHandlerTests
{
    private readonly ISnapshotService _snapshots = Substitute.For<ISnapshotService>();
    private readonly SnapshotEventsHandler _handler;

    public SnapshotEventsHandlerTests() => _handler = new(_snapshots, new FakeLogger<SnapshotEventsHandler>());

    private static JobSnapshotPayload Payload() => new()
    {
        JobId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Version = 3,
        Status = JobStatus.Active,
        ConcurrencyMode = ConcurrencyMode.Singleton,
        ScheduleType = ScheduleType.OneTime,
        StartAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        LaunchDetails = new LaunchDetailsPayload { Endpoint = "https://example.com/hook", HttpMethod = LaunchHttpMethod.POST },
    };

    private static IncomingMessage Message(string? subject, string body) =>
        new("id-1", subject, body, 1, null, DateTimeOffset.UnixEpoch, _ => Task.CompletedTask);

    [Theory]
    [InlineData(SnapshotUpsertResult.Inserted)]
    [InlineData(SnapshotUpsertResult.Updated)]
    [InlineData(SnapshotUpsertResult.IgnoredStale)]
    public async Task Handled_subjects_upsert_the_payload_and_complete(SnapshotUpsertResult result)
    {
        var payload = Payload();
        _snapshots.UpsertAsync(Arg.Any<JobSnapshotPayload>(), Arg.Any<CancellationToken>()).Returns(result);

        var disposition = await _handler.HandleAsync(
            Message(MessagingNames.JobCreated, JsonSerializer.Serialize(payload, Json.Default)), TestContext.Current.CancellationToken);

        Assert.Equal(MessageDisposition.Complete, disposition);
        await _snapshots.Received(1).UpsertAsync(Arg.Is<JobSnapshotPayload>(p => p == payload), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(MessagingNames.JobUpdated)]
    [InlineData(MessagingNames.JobDeleted)]
    public async Task Update_and_delete_subjects_are_handled_like_create(string subject)
    {
        var disposition = await _handler.HandleAsync(
            Message(subject, JsonSerializer.Serialize(Payload(), Json.Default)), TestContext.Current.CancellationToken);

        Assert.Equal(MessageDisposition.Complete, disposition);
    }

    [Theory]
    [InlineData("SomethingElse")]
    [InlineData(null)]
    public async Task Unknown_subject_is_abandoned_without_touching_the_snapshot(string? subject)
    {
        var disposition = await _handler.HandleAsync(
            Message(subject, JsonSerializer.Serialize(Payload(), Json.Default)), TestContext.Current.CancellationToken);

        Assert.Equal(MessageDisposition.Abandon, disposition);
        Assert.Empty(_snapshots.ReceivedCalls());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    public async Task Invalid_body_throws_so_the_dispatcher_abandons(string body)
    {
        await Assert.ThrowsAnyAsync<Exception>(() =>
            _handler.HandleAsync(Message(MessagingNames.JobCreated, body), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_validation_failure_propagates()
    {
        _snapshots.UpsertAsync(Arg.Any<JobSnapshotPayload>(), Arg.Any<CancellationToken>()).ThrowsAsync(new OrchestratorValidationException("payload", "bad"));

        await Assert.ThrowsAsync<OrchestratorValidationException>(() =>
            _handler.HandleAsync(
                Message(MessagingNames.JobCreated, JsonSerializer.Serialize(Payload(), Json.Default)), TestContext.Current.CancellationToken));
    }
}
