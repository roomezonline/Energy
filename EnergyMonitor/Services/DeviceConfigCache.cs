using System.Collections.Concurrent;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

/// <summary>
/// Short-lived cache for <see cref="DeviceConfig"/> on the ingestion path.
///
/// Every publish needs the saving switch and the alarm thresholds, and the database is
/// remote: that lookup is a network round-trip per publish, per device. The row changes only
/// when an operator edits settings, so a 60-second copy is stale only if someone toggles a
/// threshold and expects it within the same minute.
///
/// Correctness rules:
///   * the cached object is a detached *snapshot*: callers must only read it, never attach
///     it to a DbContext;
///   * both config write endpoints call <see cref="Invalidate"/>, so a saved change is used by
///     the very next publish (the 60 s is a safety net, not the invalidation mechanism);
///   * a device whose row does not exist yet is reported as "not existing" so the ingestion
///     path still creates it — the cache never invents a persisted row.
/// </summary>
public sealed class DeviceConfigCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    private const int PruneThreshold = 512;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public readonly record struct Lookup(DeviceConfig Config, bool Existed);

    /// <summary>
    /// Returns the cached config, or loads it. <see cref="Lookup.Existed"/> is false when the
    /// database has no row: the caller must add and save it, then call <see cref="Set"/>.
    /// </summary>
    public async Task<Lookup> GetAsync(AppDbContext db, string deviceId, DateTime nowUtc, CancellationToken ct)
    {
        if (_entries.TryGetValue(deviceId, out var entry) && entry.ExpiresUtc > nowUtc)
            return new Lookup(entry.Config.Clone(), true);

        var cfg = await db.DeviceConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.DeviceId == deviceId, ct);

        if (cfg is null)
            return new Lookup(new DeviceConfig { DeviceId = deviceId, UpdatedAt = nowUtc }, false);

        Set(cfg);
        return new Lookup(cfg.Clone(), true);
    }

    /// <summary>Caches a config that was just read (or created and saved).</summary>
    public void Set(DeviceConfig cfg)
    {
        if (_entries.Count > PruneThreshold) Prune();
        _entries[cfg.DeviceId] = new Entry(cfg.Clone(), DateTime.UtcNow + Ttl);
    }

    /// <summary>Called by every endpoint that writes a config row.</summary>
    public void Invalidate(string deviceId) => _entries.TryRemove(deviceId, out _);

    private void Prune()
    {
        var now = DateTime.UtcNow;
        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresUtc <= now) _entries.TryRemove(pair.Key, out _);
        }
    }

    private sealed record Entry(DeviceConfig Config, DateTime ExpiresUtc);
}
