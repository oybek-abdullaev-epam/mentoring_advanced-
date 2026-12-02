using System.Text.Json;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobDetails;
using NSubstitute;

namespace JobScheduler.JobManager.Tests;

internal static class Builders
{
    public static CreateJobCommand Command(
        string name = "nightly",
        ScheduleType type = ScheduleType.Recurring,
        DateTime? startAt = null,
        int? size = 1,
        RepeatStepUnit? unit = RepeatStepUnit.Day,
        string endpoint = "https://example.com/hook",
        IReadOnlyDictionary<string, string>? headers = null,
        JsonElement? payload = null) => new(
        name,
        "desc",
        ConcurrencyMode.Singleton,
        new ScheduleCommand(type, startAt ?? new DateTime(2030, 1, 1, 2, 0, 0, DateTimeKind.Utc), size, unit),
        new LaunchDetailsCommand(endpoint, LaunchHttpMethod.POST, headers, payload));

    // Explicit defaults: a bare substitute would hand back auto-substituted views and lists instead of null and empty.
    public static IJobRepository Repository()
    {
        var repository = Substitute.For<IJobRepository>();
        repository.CreateJobAsync(default!, default).ReturnsForAnyArgs(call => ViewOf(call.Arg<NewJob>()));
        repository.GetJobAsync(default, default, default).ReturnsForAnyArgs((JobDetailsView?)null);
        repository.ListJobsByUserAsync(default, default, default).ReturnsForAnyArgs<IReadOnlyList<JobDetailsView>>([]);
        return repository;
    }

    public static IEnumerable<string> CallNames(this IJobRepository repository) =>
        repository.ReceivedCalls().Select(call => call.GetMethodInfo().Name);

    public static NewJob CreatedJob(this IJobRepository repository) =>
        repository.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IJobRepository.CreateJobAsync))
            .Select(call => (NewJob)call.GetArguments()[0]!)
            .Single();

    public static JobDetailsView ViewOf(NewJob job) => new()
    {
        Id = Guid.NewGuid(),
        UserId = job.UserId,
        Name = job.Name,
        Description = job.Description,
        Status = JobStatus.Active,
        ConcurrencyMode = job.ConcurrencyMode,
        Version = 1,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
        ScheduleType = job.Schedule.ScheduleType,
        StartAt = job.Schedule.StartAt,
        RepeatStepSize = job.Schedule.RepeatStepSize,
        RepeatStepUnit = job.Schedule.RepeatStepUnit,
        Endpoint = job.LaunchDetails.Endpoint,
        HttpMethod = job.LaunchDetails.HttpMethod,
        Headers = job.LaunchDetails.Headers,
        Payload = job.LaunchDetails.Payload,
    };

    public static JobDetailsView View(Guid userId, JobStatus status = JobStatus.Active, string? headers = null, string? payload = null) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        Name = "nightly",
        Status = status,
        ConcurrencyMode = ConcurrencyMode.Singleton,
        Version = 3,
        CreatedAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        UpdatedAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        ScheduleType = ScheduleType.OneTime,
        StartAt = new DateTime(2030, 1, 1, 2, 0, 0, DateTimeKind.Utc),
        Endpoint = "https://example.com/hook",
        HttpMethod = LaunchHttpMethod.GET,
        Headers = headers,
        Payload = payload,
    };
}
