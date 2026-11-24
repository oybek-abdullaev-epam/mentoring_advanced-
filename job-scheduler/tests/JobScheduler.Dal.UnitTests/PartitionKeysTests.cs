using JobScheduler.Dal.Sharding;

namespace JobScheduler.Dal.UnitTests;

public class PartitionKeysTests
{
    [Fact]
    public void Keys_NameTheTableAndTheUtcDay()
    {
        var at = new DateTime(2026, 11, 23, 14, 5, 6, DateTimeKind.Utc);

        Assert.Equal("JobRun@2026-11-23", PartitionKeys.JobRun(at));
        Assert.Equal("JobRunOutbox@2026-11-23", PartitionKeys.JobRunOutbox(at));
    }

    [Fact]
    public void Day_SwitchesAtUtcMidnight()
    {
        var lastMoment = new DateTime(2026, 11, 23, 23, 59, 59, 999, DateTimeKind.Utc);
        var midnight = new DateTime(2026, 11, 24, 0, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateOnly(2026, 11, 23), PartitionKeys.Day(lastMoment));
        Assert.Equal(new DateOnly(2026, 11, 24), PartitionKeys.Day(midnight));
        Assert.Equal("JobRun@2026-11-23", PartitionKeys.JobRun(lastMoment));
        Assert.Equal("JobRun@2026-11-24", PartitionKeys.JobRun(midnight));
    }

    [Fact]
    public void Day_UnspecifiedKind_IsTreatedAsUtc() =>
        Assert.Equal(new DateOnly(2026, 1, 2), PartitionKeys.Day(new DateTime(2026, 1, 2, 23, 0, 0, DateTimeKind.Unspecified)));

    [Fact]
    public void Keys_LocalDateTime_AreRejected()
    {
        var local = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Local);

        Assert.Throws<ArgumentException>(() => PartitionKeys.Day(local));
        Assert.Throws<ArgumentException>(() => PartitionKeys.JobRun(local));
        Assert.Throws<ArgumentException>(() => PartitionKeys.JobRunOutbox(local));
    }

    [Fact]
    public void TruncateToMilliseconds_DropsSubMillisecondTicksAndKeepsKind()
    {
        var value = new DateTime(2026, 11, 23, 10, 0, 0, 123, DateTimeKind.Utc).AddTicks(9_999);

        var truncated = PartitionKeys.TruncateToMilliseconds(value);

        Assert.Equal(new DateTime(2026, 11, 23, 10, 0, 0, 123, DateTimeKind.Utc), truncated);
        Assert.Equal(DateTimeKind.Utc, truncated.Kind);
    }

    [Fact]
    public void TruncateToMilliseconds_WholeMillisecondValue_IsUnchanged()
    {
        var value = new DateTime(2026, 11, 23, 10, 0, 0, 5, DateTimeKind.Unspecified);

        Assert.Equal(value, PartitionKeys.TruncateToMilliseconds(value));
    }
}
