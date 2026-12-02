using System.Text.Json;
using JobScheduler.Dal.Contracts;

namespace JobScheduler.JobManager.Api.Contracts;

public sealed record ScheduleRequest(
    ScheduleType ScheduleType,
    DateTime StartAt,
    int? RepeatStepSize = null,
    RepeatStepUnit? RepeatStepUnit = null);

public sealed record LaunchDetailsRequest(
    string Endpoint,
    LaunchHttpMethod HttpMethod,
    Dictionary<string, string>? Headers = null,
    JsonElement? Payload = null);

public sealed record CreateJobRequest(
    string Name,
    ConcurrencyMode ConcurrencyMode,
    ScheduleRequest Schedule,
    LaunchDetailsRequest LaunchDetails,
    string? Description = null);
