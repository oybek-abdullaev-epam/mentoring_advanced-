namespace JobScheduler.JobOrchestrator;

public sealed class OrchestratorOptions
{
    public const string SectionName = "JobOrchestrator:Scheduler";

    // The DAL rejects a claim batch above 1000.
    public const int MaxClaimBatchSize = 1000;

    public int ClaimBatchSize { get; set; } = 100;

    public static readonly TimeSpan MaxLookAhead = TimeSpan.FromMinutes(10);

    public TimeSpan RunLease { get; set; } = TimeSpan.FromMinutes(5);

    // How far ahead of its time a run is claimed, so its ExecuteJob message can be scheduled on the broker.
    public TimeSpan LookAhead { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan ClaimInterval { get; set; } = TimeSpan.FromSeconds(5);
}
