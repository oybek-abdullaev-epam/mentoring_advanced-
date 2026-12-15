using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.JobOrchestrator.Api.Workers;
using JobScheduler.Messaging;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace JobScheduler.JobOrchestrator.Tests;

public sealed class RunStatusHandlerTests
{
    private readonly IRunService _runs = Substitute.For<IRunService>();
    private readonly FakeLogger<RunStatusHandler> _logger = new();
    private readonly RunStatusHandler _handler;

    public RunStatusHandlerTests() => _handler = new(_runs, _logger);

    private static IncomingMessage Message(RunStatusMessage status) =>
        new("id-1", MessagingNames.RunCompleted, JsonSerializer.Serialize(status, Json.Default), 1, status.JobId, DateTimeOffset.UnixEpoch, _ => Task.CompletedTask);

    [Theory]
    [InlineData(StatusEventOutcome.Applied, MessageDisposition.Complete)]
    [InlineData(StatusEventOutcome.AlreadyApplied, MessageDisposition.Complete)]
    [InlineData(StatusEventOutcome.Late, MessageDisposition.Complete)]
    [InlineData(StatusEventOutcome.Retry, MessageDisposition.Abandon)]
    [InlineData(StatusEventOutcome.NotFound, MessageDisposition.Abandon)]
    public async Task Each_outcome_maps_to_a_disposition_and_is_logged(StatusEventOutcome outcome, MessageDisposition expected)
    {
        _runs.ApplyStatusEventAsync(Arg.Any<RunKey>(), Arg.Any<JobRunStatus>(), Arg.Any<DateTime>(), Arg.Any<DateTime?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(outcome);
        var status = Status();

        var disposition = await _handler.HandleAsync(Message(status), TestContext.Current.CancellationToken);

        Assert.Equal(expected, disposition);
        Assert.True(WorkerTestSupport.Logged(_logger, 4204));
    }

    [Fact]
    public async Task Message_fields_reach_the_run_service()
    {
        var status = Status();
        _runs.ApplyStatusEventAsync(Arg.Any<RunKey>(), Arg.Any<JobRunStatus>(), Arg.Any<DateTime>(), Arg.Any<DateTime?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(StatusEventOutcome.Applied);

        await _handler.HandleAsync(Message(status), TestContext.Current.CancellationToken);

        await _runs.Received(1).ApplyStatusEventAsync(
            new RunKey(status.RunId, status.JobId, status.ScheduledFor),
            JobRunStatus.Failed,
            status.StartedAt,
            status.FinishedAt,
            "503 Service Unavailable",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_empty_body_throws_so_the_dispatcher_abandons()
    {
        var message = new IncomingMessage("id-1", MessagingNames.RunStarted, "null", 1, null, DateTimeOffset.UnixEpoch, _ => Task.CompletedTask);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _handler.HandleAsync(message, TestContext.Current.CancellationToken));
    }

    private static RunStatusMessage Status() => new()
    {
        RunId = Guid.NewGuid(),
        JobId = Guid.NewGuid(),
        ScheduledFor = Runs.ScheduledFor,
        Status = JobRunStatus.Failed,
        StartedAt = Runs.ScheduledFor.AddSeconds(1),
        FinishedAt = Runs.ScheduledFor.AddSeconds(2),
        HttpStatusCode = 503,
        ErrorSummary = "503 Service Unavailable",
    };
}
