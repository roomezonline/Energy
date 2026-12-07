using System.Collections.Concurrent;

namespace EnergyMonitor.Services;

/// <summary>
/// Per-device publish rate limit.
///
/// The device publishes every 15 seconds, i.e. 4 publishes/minute. A budget of 60/min is
/// ~15x the real rate: it never interferes with normal operation or with a short burst of
/// retries after a network hiccup, but it stops a firmware bug that loops on HTTP send or a
/// sender that reuses a device key to hammer the database.
///
/// This is applied *after* authentication so the table contains only known, authenticated
/// device ids. A limiter keyed on the raw request body would let an attacker grow the table
/// without bound by inventing ids.
///
/// A rejected publish is answered exactly like a busy device (429 + retry hint): the device
/// re-sends the same cumulative counter, which is idempotent, so nothing is double counted.
///
/// Why not <c>PartitionedRateLimiter</c>: it creates one limiter object per partition and, with
/// auto-replenishment, one <see cref="Timer"/> per partition. That is fine for a handful of
/// keys and wasteful for a fleet - tens of thousands of timers ticking every minute on the same
/// server that must accept the publishes. The token bucket below is refilled lazily on access,
/// holds a single small object per device, and needs no timer at all.
/// </summary>
public sealed class DeviceRateLimiter
{
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly double _capacity;
    private readonly double _tokensPerTick;

    /// <summary>Ids seen within this window are kept; older ones are dropped by the prune.</summary>
    private static readonly long IdleEvictionTicks = TimeSpan.FromMinutes(10).Ticks;

    private const int PruneThreshold = 20_000;
    private static int _pruning;

    public DeviceRateLimiter(IConfiguration? config = null)
    {
        var perMinute = Math.Clamp(
            config?.GetValue("Ingestion:DevicePublishesPerMinute", 60) ?? 60, 4, 6000);

        _capacity = perMinute;
        _tokensPerTick = perMinute / (double)TimeSpan.TicksPerMinute;
    }

    /// <summary>
    /// Takes one token for this device. Returns false when the device has exceeded its budget;
    /// the caller answers 429 and the device retries later with the same payload.
    /// </summary>
    public bool TryAcquire(string deviceId)
    {
        var now = DateTime.UtcNow.Ticks;

        if (_buckets.Count >= PruneThreshold &&
            Interlocked.CompareExchange(ref _pruning, 1, 0) == 0)
        {
            try { PruneIdle(now); }
            finally { Volatile.Write(ref _pruning, 0); }
        }

        var bucket = _buckets.GetOrAdd(deviceId, _ => new Bucket { Tokens = _capacity, LastTicks = now });

        lock (bucket)
        {
            var elapsed = now - bucket.LastTicks;
            if (elapsed > 0)
            {
                bucket.Tokens = Math.Min(_capacity, bucket.Tokens + elapsed * _tokensPerTick);
                bucket.LastTicks = now;
            }

            if (bucket.Tokens < 1d) return false;

            bucket.Tokens -= 1d;
            return true;
        }
    }

    /// <summary>
    /// Drops buckets that have not been used for ten minutes. A bucket left alone for longer
    /// than a minute has already refilled to full, so removing it is exactly equivalent to
    /// keeping it: the next publish recreates it full.
    /// </summary>
    private void PruneIdle(long nowTicks)
    {
        foreach (var pair in _buckets)
        {
            if (nowTicks - Volatile.Read(ref pair.Value.LastTicks) > IdleEvictionTicks)
                _buckets.TryRemove(pair.Key, out _);
        }
    }

    private sealed class Bucket
    {
        public double Tokens;
        public long LastTicks;
    }
}
