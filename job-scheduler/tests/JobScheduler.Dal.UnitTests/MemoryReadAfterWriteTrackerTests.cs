using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Consistency;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace JobScheduler.Dal.UnitTests;

public class MemoryReadAfterWriteTrackerTests
{
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private MemoryReadAfterWriteTracker Create() => new(
        new MemoryCache(new MemoryCacheOptions()),
        Options.Create(new JobSchedulerDalOptions { ReadAfterWrite = new ReadAfterWriteOptions { CooldownPeriod = Cooldown } }),
        _time);

    [Fact]
    public void UnknownKey_IsNotInCooldown() =>
        Assert.False(Create().IsInCooldown("user:x"));

    [Fact]
    public void JustTracked_IsInCooldown()
    {
        var tracker = Create();

        tracker.TrackWrite("user:x");

        Assert.True(tracker.IsInCooldown("user:x"));
    }

    [Fact]
    public void BeforeTheCooldownEnds_IsStillInCooldown()
    {
        var tracker = Create();
        tracker.TrackWrite("user:x");

        _time.Advance(Cooldown - TimeSpan.FromMilliseconds(1));

        Assert.True(tracker.IsInCooldown("user:x"));
    }

    [Fact]
    public void ExactlyAtTheCooldown_IsNotInCooldown()
    {
        var tracker = Create();
        tracker.TrackWrite("user:x");

        _time.Advance(Cooldown);

        Assert.False(tracker.IsInCooldown("user:x"));
    }

    [Fact]
    public void TrackingAgain_ExtendsTheWindow()
    {
        var tracker = Create();
        tracker.TrackWrite("user:x");
        _time.Advance(TimeSpan.FromSeconds(3));
        tracker.TrackWrite("user:x");

        _time.Advance(TimeSpan.FromSeconds(3));

        Assert.True(tracker.IsInCooldown("user:x"));
    }

    [Fact]
    public void Keys_AreIndependent()
    {
        var tracker = Create();

        tracker.TrackWrite("user:a");

        Assert.True(tracker.IsInCooldown("user:a"));
        Assert.False(tracker.IsInCooldown("user:b"));
        Assert.False(tracker.IsInCooldown("job:a"));
    }

    [Fact]
    public void Keys_UseTheCompactGuidFormat()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");

        Assert.Equal("user:11111111222233334444555555555555", ReadAfterWriteKeys.User(id));
        Assert.Equal("job:11111111222233334444555555555555", ReadAfterWriteKeys.Job(id));
    }
}
