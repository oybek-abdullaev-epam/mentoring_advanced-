namespace JobScheduler.Dal.Consistency;

public sealed class ReadAfterWriteOptions
{
    public TimeSpan CooldownPeriod { get; set; } = TimeSpan.FromSeconds(5);
}
