using JobScheduler.Dal.Connections;

namespace JobScheduler.JobManager;

// The only place where Job Manager picks a consistency level. API consumers never send one.
internal static class JobManagerConsistency
{
    // Analysis §1.3: the author opens a job right after saving it, so a lagging replica must not hide it.
    public const ConsistencyLevel GetJob = ConsistencyLevel.ReadAfterWrite;

    // Analysis §1.3: the list is where a just-created job must show up; other users' lists may lag.
    public const ConsistencyLevel ListJobs = ConsistencyLevel.ReadAfterWrite;
}
