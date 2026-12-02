namespace JobScheduler.Dal.Consistency;

public interface IReadAfterWriteTracker
{
    // Must not throw: a tracking problem must never fail the write that already committed.
    void TrackWrite(string key);

    // False on any store problem (fail open): the read then goes to the replica, as without the feature.
    bool IsInCooldown(string key);
}
