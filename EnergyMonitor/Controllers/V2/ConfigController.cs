using EnergyMonitor.Data;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers.V2;

[Authorize(Policy = PermissionCodes.ConfigView)]
[ApiController]
[Route("api/v2/config")]
public class ConfigController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICenterAccess _access;
    private readonly DeviceConfigCache _configCache;

    public ConfigController(AppDbContext db, ICenterAccess access, DeviceConfigCache configCache)
    {
        _db = db;
        _access = access;
        _configCache = configCache;
    }

    [HttpGet("{deviceId}")]
    public async Task<IActionResult> Get(string deviceId, CancellationToken ct)
    {
        var centerId = await _access.GetDeviceCenterAsync(deviceId, ct);
        if (centerId is null) return NotFound(new { error = "دستگاه یافت نشد" });
        if (!await _access.CanAccessCenterAsync(centerId.Value, ct)) return Forbid();

        var cfg = await _db.DeviceConfigs.FirstOrDefaultAsync(c => c.DeviceId == deviceId, ct);
        if (cfg is null)
        {
            cfg = new DeviceConfig { DeviceId = deviceId };
            _db.DeviceConfigs.Add(cfg);
            await _db.SaveChangesAsync(ct);
        }
        return Ok(cfg);
    }

    [Authorize(Policy = PermissionCodes.ConfigEdit)]
    [HttpPut("{deviceId}")]
    public async Task<IActionResult> Update(string deviceId, [FromBody] DeviceConfig updated, CancellationToken ct)
    {
        var centerId = await _access.GetDeviceCenterAsync(deviceId, ct);
        if (centerId is null) return NotFound(new { error = "دستگاه یافت نشد" });
        if (!await _access.CanAccessCenterAsync(centerId.Value, ct)) return Forbid();

        var cfg = await _db.DeviceConfigs.FirstOrDefaultAsync(c => c.DeviceId == deviceId, ct);
        if (cfg is null)
        {
            cfg = new DeviceConfig { DeviceId = deviceId };
            _db.DeviceConfigs.Add(cfg);
        }
        // Any change to a rule (range or enable switch) is a new revision, so the meter
        // re-reads the whole set exactly once. Unrelated settings (publish interval,
        // saving switch) do not churn the alarm revision.
        var alarmRulesChanged =
            cfg.OverVoltageThreshold != updated.OverVoltageThreshold
            || cfg.UnderVoltageThreshold != updated.UnderVoltageThreshold
            || cfg.OverCurrentThreshold != updated.OverCurrentThreshold
            || cfg.PhaseImbalanceThreshold != updated.PhaseImbalanceThreshold
            || cfg.LowPFThreshold != updated.LowPFThreshold
            || cfg.FreqMinThreshold != updated.FreqMinThreshold
            || cfg.FreqMaxThreshold != updated.FreqMaxThreshold
            || cfg.HighPowerThreshold != updated.HighPowerThreshold
            || cfg.TemperatureThreshold != updated.TemperatureThreshold
            || cfg.AlarmOverVoltageEnabled != updated.AlarmOverVoltageEnabled
            || cfg.AlarmUnderVoltageEnabled != updated.AlarmUnderVoltageEnabled
            || cfg.AlarmOverCurrentEnabled != updated.AlarmOverCurrentEnabled
            || cfg.AlarmPhaseImbalanceEnabled != updated.AlarmPhaseImbalanceEnabled
            || cfg.AlarmLowPfEnabled != updated.AlarmLowPfEnabled
            || cfg.AlarmFrequencyEnabled != updated.AlarmFrequencyEnabled
            || cfg.AlarmHighPowerEnabled != updated.AlarmHighPowerEnabled
            || cfg.AlarmTemperatureEnabled != updated.AlarmTemperatureEnabled
            || cfg.AlarmPhaseLossEnabled != updated.AlarmPhaseLossEnabled;

        cfg.OverVoltageThreshold = updated.OverVoltageThreshold;
        cfg.UnderVoltageThreshold = updated.UnderVoltageThreshold;
        cfg.OverCurrentThreshold = updated.OverCurrentThreshold;
        cfg.PhaseImbalanceThreshold = updated.PhaseImbalanceThreshold;
        cfg.LowPFThreshold = updated.LowPFThreshold;
        cfg.FreqMinThreshold = updated.FreqMinThreshold;
        cfg.FreqMaxThreshold = updated.FreqMaxThreshold;
        cfg.HighPowerThreshold = updated.HighPowerThreshold;
        cfg.TemperatureThreshold = updated.TemperatureThreshold;
        // Server-owned NTC trim. Pushed with every publish, so no alarm revision bump.
        cfg.TempOffsetC = Math.Clamp(updated.TempOffsetC, -20m, 20m);
        cfg.PublishIntervalMs = updated.PublishIntervalMs;
        cfg.IsSavingEnabled = updated.IsSavingEnabled;
        cfg.AlarmSoundEnabled = updated.AlarmSoundEnabled;
        cfg.AlarmOverVoltageEnabled = updated.AlarmOverVoltageEnabled;
        cfg.AlarmUnderVoltageEnabled = updated.AlarmUnderVoltageEnabled;
        cfg.AlarmOverCurrentEnabled = updated.AlarmOverCurrentEnabled;
        cfg.AlarmPhaseImbalanceEnabled = updated.AlarmPhaseImbalanceEnabled;
        cfg.AlarmLowPfEnabled = updated.AlarmLowPfEnabled;
        cfg.AlarmFrequencyEnabled = updated.AlarmFrequencyEnabled;
        cfg.AlarmHighPowerEnabled = updated.AlarmHighPowerEnabled;
        cfg.AlarmTemperatureEnabled = updated.AlarmTemperatureEnabled;
        cfg.AlarmPhaseLossEnabled = updated.AlarmPhaseLossEnabled;
        if (alarmRulesChanged)
            cfg.AlarmRevision = cfg.AlarmRevision is <= 0 or int.MaxValue ? 1 : cfg.AlarmRevision + 1;
        cfg.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        // The ingestion path serves the thresholds from a 60 s cache; a saved change must be
        // used by the next publish, not the next minute.
        _configCache.Invalidate(deviceId);
        return Ok(cfg);
    }
}
