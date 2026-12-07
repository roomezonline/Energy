using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers;

[Authorize]
[ApiController]
[Route("api/config")]
public class ConfigController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly DeviceConfigCache _configCache;

    public ConfigController(AppDbContext db, DeviceConfigCache configCache)
    {
        _db = db;
        _configCache = configCache;
    }

    [HttpGet("{deviceId}")]
    public async Task<IActionResult> Get(string deviceId)
    {
        var cfg = await _db.DeviceConfigs
            .FirstOrDefaultAsync(c => c.DeviceId == deviceId);

        if (cfg is null)
        {
            cfg = new DeviceConfig { DeviceId = deviceId };
            _db.DeviceConfigs.Add(cfg);
            await _db.SaveChangesAsync();
        }

        return Ok(cfg);
    }

    [HttpPut("{deviceId}")]
    public async Task<IActionResult> Update(string deviceId, [FromBody] DeviceConfig updated)
    {
        var cfg = await _db.DeviceConfigs
            .FirstOrDefaultAsync(c => c.DeviceId == deviceId);

        if (cfg is null)
        {
            cfg = new DeviceConfig { DeviceId = deviceId };
            _db.DeviceConfigs.Add(cfg);
        }

        // A rule change (range or enable switch) is a new revision; see the V2 controller.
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

        await _db.SaveChangesAsync();
        _configCache.Invalidate(deviceId);
        return Ok(cfg);
    }
}
