namespace JobScheduler.Dal.Consistency;

internal static class ReadAfterWriteKeys
{
    public static string User(Guid userId) => $"user:{userId:N}";

    public static string Job(Guid jobId) => $"job:{jobId:N}";
}
