using System.Globalization;
using JobScheduler.Dal.Common;

namespace JobScheduler.Dal.Sharding;

public static class PartitionKeys
{
    public const string None = "none";

    public static DateOnly Day(DateTime utc)
    {
        DateTimeGuard.ThrowIfLocal(utc, nameof(utc));
        return DateOnly.FromDateTime(utc);
    }

    public static string JobRun(DateTime scheduledFor) => Format("JobRun", scheduledFor);

    public static string JobRunOutbox(DateTime createdAt) => Format("JobRunOutbox", createdAt);

    // DATETIME2(3) keeps whole milliseconds, so a key must be cut the same way to round-trip exactly.
    public static DateTime TruncateToMilliseconds(DateTime value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, value.Kind);

    private static string Format(string table, DateTime utc) =>
        string.Create(CultureInfo.InvariantCulture, $"{table}@{Day(utc):yyyy-MM-dd}");
}
