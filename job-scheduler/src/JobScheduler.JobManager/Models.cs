using System.Text.Json;
using JobScheduler.Dal.Contracts;

namespace JobScheduler.JobManager;

public sealed record ScheduleCommand(
    ScheduleType ScheduleType,
    DateTime StartAt,
    int? RepeatStepSize,
    RepeatStepUnit? RepeatStepUnit);

public sealed record LaunchDetailsCommand(
    string Endpoint,
    LaunchHttpMethod HttpMethod,
    IReadOnlyDictionary<string, string>? Headers,
    JsonElement? Payload);

public sealed record CreateJobCommand(
    string Name,
    string? Description,
    ConcurrencyMode ConcurrencyMode,
    ScheduleCommand Schedule,
    LaunchDetailsCommand LaunchDetails);

public sealed record JobResult(
    Guid Id,
    string Name,
    string? Description,
    JobStatus Status,
    ConcurrencyMode ConcurrencyMode,
    int Version,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    ScheduleCommand Schedule,
    LaunchDetailsCommand LaunchDetails);
