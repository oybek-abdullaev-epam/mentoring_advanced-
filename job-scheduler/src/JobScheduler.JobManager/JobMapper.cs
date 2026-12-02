using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.JobDetails;

namespace JobScheduler.JobManager;

internal static class JobMapper
{
    public static NewJob ToNewJob(Guid userId, CreateJobCommand command) => new()
    {
        UserId = userId,
        Name = command.Name.Trim(),
        Description = command.Description,
        ConcurrencyMode = command.ConcurrencyMode,
        Schedule = new JobScheduleSpec
        {
            ScheduleType = command.Schedule.ScheduleType,
            StartAt = command.Schedule.StartAt,
            RepeatStepSize = command.Schedule.RepeatStepSize,
            RepeatStepUnit = command.Schedule.RepeatStepUnit,
        },
        LaunchDetails = new LaunchDetailsSpec
        {
            Endpoint = command.LaunchDetails.Endpoint,
            HttpMethod = command.LaunchDetails.HttpMethod,
            Headers = SerializeHeaders(command.LaunchDetails.Headers),
            Payload = SerializePayload(command.LaunchDetails.Payload),
        },
    };

    public static JobResult ToResult(JobDetailsView view) => new(
        view.Id,
        view.Name,
        view.Description,
        view.Status,
        view.ConcurrencyMode,
        view.Version,
        view.CreatedAt,
        view.UpdatedAt,
        new ScheduleCommand(view.ScheduleType, view.StartAt, view.RepeatStepSize, view.RepeatStepUnit),
        new LaunchDetailsCommand(view.Endpoint, view.HttpMethod, DeserializeHeaders(view.Headers), DeserializePayload(view.Payload)));

    private static string? SerializeHeaders(IReadOnlyDictionary<string, string>? headers) =>
        headers is { Count: > 0 } ? JsonSerializer.Serialize(headers, Json.Default) : null;

    private static string? SerializePayload(JsonElement? payload) =>
        payload is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } p ? p.GetRawText() : null;

    private static Dictionary<string, string>? DeserializeHeaders(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(json, Json.Default);

    private static JsonElement? DeserializePayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
