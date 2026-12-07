using System.Collections.Concurrent;

namespace EnergyMonitor.Services;

/// <summary>
/// In-process counters for the ingestion path.
///
/// Purpose: answer "is the fleet reporting?" and "what is failing?" without grepping logs.
/// The values are intentionally cheap (Interlocked + a small dictionary) and reset when the
/// process restarts — a stale counter after a restart is better than a database write per
/// publish. Exposed anonymously at <c>/health</c> with no device-identifying detail beyond
/// the ids the panel already shows.
/// </summary>
public sealed class IngestionMetrics
{
    private long _accepted;
    private long _persisted;
    private long _duplicates;
    private long _rejected;
    private long _busy;
    private long _outageMerged;

    /// <summary>Newest LastSeenUtc as ticks, maintained on write so /health does not scan.</summary>
    private long _lastSeenTicks;

    private readonly ConcurrentDictionary<string, DevicePulse> _devices =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Upper bound on the per-device table. The publish endpoint is unauthenticated until
    /// the device is identified, and rejected ids are recorded too, so without a cap an
    /// attacker could grow this dictionary until the process runs out of memory. Past the
    /// limit the table is pruned; if every entry is recent, new ids are simply not tracked
    /// (the aggregate counters above still count them).
    /// </summary>
    private const int DeviceTableLimit = 20_000;

    private static int _pruning;

    private DevicePulse? PulseFor(string deviceId)
    {
        if (_devices.TryGetValue(deviceId, out var existing)) return existing;

        if (_devices.Count >= DeviceTableLimit)
        {
            if (Interlocked.CompareExchange(ref _pruning, 1, 0) == 0)
            {
                try { Prune(DateTime.UtcNow.AddMinutes(-30)); }
                finally { Volatile.Write(ref _pruning, 0); }
            }
            if (_devices.Count >= DeviceTableLimit) return null;
        }

        return _devices.GetOrAdd(deviceId, static _ => new DevicePulse());
    }

    private void Prune(DateTime cutoffUtc)
    {
        foreach (var pair in _devices)
        {
            if (pair.Value.LastSeenUtc < cutoffUtc) _devices.TryRemove(pair.Key, out _);
        }
    }

    public void Accepted(string deviceId, bool persisted)
    {
        Interlocked.Increment(ref _accepted);
        if (persisted) Interlocked.Increment(ref _persisted);

        var pulse = PulseFor(deviceId);
        if (pulse is null) return;
        Touch(pulse, DateTime.UtcNow);
        pulse.LastResult = persisted ? "persisted" : "heartbeat";
        pulse.Count++;
    }

    public void Duplicate(string deviceId)
    {
        Interlocked.Increment(ref _duplicates);
        var pulse = PulseFor(deviceId);
        if (pulse is null) return;
        Touch(pulse, DateTime.UtcNow);
        pulse.LastResult = "duplicate";
    }

    public void Rejected(string deviceId, string? code)
    {
        Interlocked.Increment(ref _rejected);
        var pulse = PulseFor(deviceId);
        if (pulse is null) return;
        pulse.LastResult = "rejected:" + (code ?? "unknown");
    }

    public void Busy(string deviceId)
    {
        Interlocked.Increment(ref _busy);
        var pulse = PulseFor(deviceId);
        if (pulse is null) return;
        pulse.LastResult = "busy";
    }

    public void OutageMerged() => Interlocked.Increment(ref _outageMerged);

    /// <summary>Most recent publish from any device (null until the first one after start).</summary>
    public DateTime? LastSeenUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastSeenTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// Records a sighting on the device row and advances the process-wide "last seen" stamp.
    /// The stamp is a max-reduce with Interlocked, so a device that publishes concurrently with
    /// another cannot move it backwards.
    /// </summary>
    private void Touch(DevicePulse pulse, DateTime utc)
    {
        pulse.LastSeenUtc = utc;

        var ticks = utc.Ticks;
        var current = Interlocked.Read(ref _lastSeenTicks);
        while (ticks > current)
        {
            var prior = Interlocked.CompareExchange(ref _lastSeenTicks, ticks, current);
            if (prior == current) return;
            current = prior;
        }
    }

    public object Snapshot(int deviceLimit = 50) => new
    {
        accepted = Interlocked.Read(ref _accepted),
        persisted = Interlocked.Read(ref _persisted),
        duplicates = Interlocked.Read(ref _duplicates),
        rejected = Interlocked.Read(ref _rejected),
        busy = Interlocked.Read(ref _busy),
        outageMerged = Interlocked.Read(ref _outageMerged),
        devices = _devices
            .OrderByDescending(kv => kv.Value.LastSeenUtc)
            .Take(deviceLimit)
            .Select(kv => new
            {
                deviceId = kv.Key,
                lastSeenUtc = kv.Value.LastSeenUtc,
                lastResult = kv.Value.LastResult,
                count = kv.Value.Count
            })
            .ToArray()
    };

    private sealed class DevicePulse
    {
        public DateTime LastSeenUtc;
        public string LastResult = "";
        public long Count;
    }
}
