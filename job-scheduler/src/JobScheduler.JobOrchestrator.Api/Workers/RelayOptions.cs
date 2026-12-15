namespace JobScheduler.JobOrchestrator.Api.Workers;

internal sealed class RelayOptions
{
    public const string SectionName = "JobOrchestrator:Relay";

    public const int MaxBatchSize = 1000;

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);

    public int BatchSize { get; set; } = 100;
}
