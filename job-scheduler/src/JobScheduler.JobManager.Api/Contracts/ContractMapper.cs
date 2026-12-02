namespace JobScheduler.JobManager.Api.Contracts;

internal static class ContractMapper
{
    public static CreateJobCommand ToCommand(this CreateJobRequest r) => new(
        r.Name,
        r.Description,
        r.ConcurrencyMode,
        new ScheduleCommand(r.Schedule.ScheduleType, r.Schedule.StartAt, r.Schedule.RepeatStepSize, r.Schedule.RepeatStepUnit),
        new LaunchDetailsCommand(r.LaunchDetails.Endpoint, r.LaunchDetails.HttpMethod, r.LaunchDetails.Headers, r.LaunchDetails.Payload));

    public static JobResponse ToResponse(this JobResult j) => new(
        j.Id,
        j.Name,
        j.Description,
        j.Status,
        j.ConcurrencyMode,
        j.Version,
        j.CreatedAt,
        j.UpdatedAt,
        new ScheduleResponse(j.Schedule.ScheduleType, j.Schedule.StartAt, j.Schedule.RepeatStepSize, j.Schedule.RepeatStepUnit),
        new LaunchDetailsResponse(j.LaunchDetails.Endpoint, j.LaunchDetails.HttpMethod, j.LaunchDetails.Headers, j.LaunchDetails.Payload));
}
