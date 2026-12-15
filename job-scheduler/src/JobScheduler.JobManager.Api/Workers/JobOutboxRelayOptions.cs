namespace JobScheduler.JobManager.Api.Workers;

internal sealed class JobOutboxRelayOptions
{
    public const string SectionName = "JobManager:OutboxRelay";

    public const int MaxBatchSize = 1000;

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);

    public int BatchSize { get; set; } = 100;
}
