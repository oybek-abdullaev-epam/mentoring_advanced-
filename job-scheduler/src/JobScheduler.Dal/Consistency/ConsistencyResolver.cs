using JobScheduler.Dal.Connections;

namespace JobScheduler.Dal.Consistency;

internal readonly record struct ConsistencyDecision(ConsistencyLevel Requested, ConsistencyLevel Effective, DbRole Role, string Reason);

internal static class ConsistencyResolver
{
    public const string RequestedReason = "requested";
    public const string RecentWriteReason = "recent-write";
    public const string NoRecentWriteReason = "no-recent-write";
    public const string FixedReason = "fixed";

    // eventualRole is chosen by the calling method: ReadOnly, or Reporting for history.
    public static ConsistencyDecision Resolve(ConsistencyLevel requested, DbRole eventualRole, IReadAfterWriteTracker tracker, string? key) => requested switch
    {
        ConsistencyLevel.Strong => new(requested, ConsistencyLevel.Strong, DbRole.ReadWrite, RequestedReason),
        ConsistencyLevel.Eventual => new(requested, ConsistencyLevel.Eventual, eventualRole, RequestedReason),
        ConsistencyLevel.ReadAfterWrite when key is not null && tracker.IsInCooldown(key) =>
            new(requested, ConsistencyLevel.Strong, DbRole.ReadWrite, RecentWriteReason),
        ConsistencyLevel.ReadAfterWrite => new(requested, ConsistencyLevel.Eventual, eventualRole, NoRecentWriteReason),
        _ => throw new ArgumentOutOfRangeException(nameof(requested), requested, null),
    };

    // For reads with nothing to track (orchestrator): ReadAfterWrite is rejected before any connection is requested.
    public static ConsistencyDecision ResolveUntracked(ConsistencyLevel requested, DbRole eventualRole) => requested switch
    {
        ConsistencyLevel.Strong => new(requested, ConsistencyLevel.Strong, DbRole.ReadWrite, RequestedReason),
        ConsistencyLevel.Eventual => new(requested, ConsistencyLevel.Eventual, eventualRole, RequestedReason),
        _ => throw new ArgumentOutOfRangeException(nameof(requested), requested, "ReadAfterWrite is not supported for this read."),
    };

    // For reads whose consistency is fixed by design (no parameter on the method).
    public static ConsistencyDecision Fixed(DbRole role) =>
        new(RequestedLevel(role), RequestedLevel(role), role, FixedReason);

    private static ConsistencyLevel RequestedLevel(DbRole role) => role == DbRole.ReadWrite ? ConsistencyLevel.Strong : ConsistencyLevel.Eventual;
}
