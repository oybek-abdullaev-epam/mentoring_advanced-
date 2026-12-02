using System.Text.Json;
using JobScheduler.Dal.Contracts;

namespace JobScheduler.JobManager.Api.Contracts;

public sealed record ScheduleResponse(
    ScheduleType ScheduleType,
    DateTime StartAt,
    int? RepeatStepSize,
    RepeatStepUnit? RepeatStepUnit);

public sealed record LaunchDetailsResponse(
    string Endpoint,
    LaunchHttpMethod HttpMethod,
    IReadOnlyDictionary<string, string>? Headers,
    JsonElement? Payload);

public sealed record JobResponse(
    Guid Id,
    string Name,
    string? Description,
    JobStatus Status,
    ConcurrencyMode ConcurrencyMode,
    int Version,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    ScheduleResponse Schedule,
    LaunchDetailsResponse LaunchDetails);
