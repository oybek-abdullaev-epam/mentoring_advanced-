using JobScheduler.Dal.Consistency;
using JobScheduler.Dal.Sharding;

namespace JobScheduler.Dal.Connections;

public sealed class JobSchedulerDalOptions
{
    public const string SectionName = "JobSchedulerDal";

    public DatabaseOptions JobDetails { get; set; } = new();

    public DatabaseOptions JobOrchestrator { get; set; } = new();

    public List<ShardOptions> JobOrchestratorShards { get; set; } = [];

    public SqlRetryOptions Retry { get; set; } = new();

    public ReadAfterWriteOptions ReadAfterWrite { get; set; } = new();
}
