namespace JobScheduler.JobOrchestrator;

public sealed class OrchestratorOptions
{
    public const string SectionName = "JobOrchestrator:Scheduler";

    // The DAL rejects a claim batch above 1000.
    public const int MaxClaimBatchSize = 1000;

    public int ClaimBatchSize { get; set; } = 100;

    public TimeSpan RunLease { get; set; } = TimeSpan.FromMinutes(5);
}
