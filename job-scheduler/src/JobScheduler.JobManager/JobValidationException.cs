namespace JobScheduler.JobManager;

public sealed class JobValidationException(IReadOnlyDictionary<string, string[]> errors)
    : Exception("The job is not valid: " + string.Join(", ", errors.Keys))
{
    public IReadOnlyDictionary<string, string[]> Errors { get; } = errors;
}
