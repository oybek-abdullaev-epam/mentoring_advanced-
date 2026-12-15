namespace JobScheduler.JobOrchestrator.Api.Workers;

internal sealed class StuckRunOptions
{
    public const string SectionName = "JobOrchestrator:StuckRuns";

    public const int MaxLimit = 1000;

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(10);

    public int Limit { get; set; } = 1000;
}
