using JobScheduler.Dal.Contracts;

namespace JobScheduler.JobManager;

internal static class JobValidator
{
    public const int MaxNameLength = 200;

    public static void ThrowIfInvalid(CreateJobCommand command)
    {
        var errors = new Dictionary<string, List<string>>();

        var name = command.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            Add(errors, "name", "Name must not be empty.");
        }
        else if (name.Length > MaxNameLength)
        {
            Add(errors, "name", $"Name must be at most {MaxNameLength} characters.");
        }

        ValidateSchedule(command.Schedule, errors);

        // https only: the Runner sends the job's headers and payload to this endpoint (04_01 §3.1).
        var endpointOk = Uri.TryCreate(command.LaunchDetails.Endpoint, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps;
        if (!endpointOk)
        {
            Add(errors, "launchDetails.endpoint", "Endpoint must be an absolute https URI.");
        }

        if (errors.Count > 0)
        {
            throw new JobValidationException(errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
        }
    }

    private static void ValidateSchedule(ScheduleCommand schedule, Dictionary<string, List<string>> errors)
    {
        if (schedule.StartAt.Kind != DateTimeKind.Utc)
        {
            Add(errors, "schedule.startAt", "StartAt must be a UTC time (end it with 'Z').");
        }

        switch (schedule.ScheduleType)
        {
            case ScheduleType.Recurring:
                if (schedule.RepeatStepSize is not > 0)
                {
                    Add(errors, "schedule.repeatStepSize", "A recurring schedule needs RepeatStepSize greater than zero.");
                }

                if (schedule.RepeatStepUnit is null)
                {
                    Add(errors, "schedule.repeatStepUnit", "A recurring schedule needs RepeatStepUnit.");
                }

                break;
            case ScheduleType.OneTime:
                if (schedule.RepeatStepSize is not null)
                {
                    Add(errors, "schedule.repeatStepSize", "A one-time schedule must not have RepeatStepSize.");
                }

                if (schedule.RepeatStepUnit is not null)
                {
                    Add(errors, "schedule.repeatStepUnit", "A one-time schedule must not have RepeatStepUnit.");
                }

                break;
            default:
                Add(errors, "schedule.scheduleType", $"Unknown schedule type '{schedule.ScheduleType}'.");
                break;
        }
    }

    private static void Add(Dictionary<string, List<string>> errors, string field, string message)
    {
        if (!errors.TryGetValue(field, out var list))
        {
            errors[field] = list = [];
        }

        list.Add(message);
    }
}
