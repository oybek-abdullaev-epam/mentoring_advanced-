using JobScheduler.Dal.Connections;

namespace JobScheduler.JobOrchestrator;

// The only place where the Orchestrator picks a consistency level. ReadAfterWrite is never used here: the DAL rejects it.
internal static class OrchestratorConsistency
{
    // Analysis §1.4: the snapshot is only read for display; a lagging replica is acceptable.
    public const ConsistencyLevel SnapshotGet = ConsistencyLevel.Eventual;

    // Analysis §1.4: showing a run is not a decision, so the HA replica is enough.
    public const ConsistencyLevel RunDisplay = ConsistencyLevel.Eventual;

    // Analysis §1.4: a status change is decided from the current status, so it must come from the primary.
    public const ConsistencyLevel RunDecision = ConsistencyLevel.Strong;

    // Analysis §1.4: the DAL fixes these to the reporting replica and the HA replicas; the constants only feed log 3001.
    public const ConsistencyLevel RunHistory = ConsistencyLevel.Eventual;

    public const ConsistencyLevel OverdueScan = ConsistencyLevel.Eventual;
}
