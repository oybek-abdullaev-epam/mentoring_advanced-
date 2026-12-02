using JobScheduler.Dal.Connections;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace JobScheduler.Dal.Consistency;

internal sealed class MemoryReadAfterWriteTracker(IMemoryCache cache, IOptions<JobSchedulerDalOptions> options, TimeProvider timeProvider) : IReadAfterWriteTracker
{
    private readonly TimeSpan _cooldown = options.Value.ReadAfterWrite.CooldownPeriod;

    public void TrackWrite(string key)
    {
        try
        {
            // The expiry only evicts old entries; IsInCooldown decides with TimeProvider, so the window is testable.
            cache.Set(key, timeProvider.GetUtcNow(), new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = _cooldown });
        }
        catch (Exception)
        {
            // Swallowed on purpose: the write is already committed.
        }
    }

    public bool IsInCooldown(string key)
    {
        try
        {
            return cache.TryGetValue(key, out DateTimeOffset writtenAt) && timeProvider.GetUtcNow() - writtenAt < _cooldown;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
