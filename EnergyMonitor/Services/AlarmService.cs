using EnergyMonitor.Application.Energy;
using EnergyMonitor.Controllers;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

public class AlarmService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AlarmService> _log;

    public AlarmService(IServiceScopeFactory scopeFactory, ILogger<AlarmService> log)
    {
        _scopeFactory = scopeFactory;
        _log = log;
    }

    // -------------------------------------------------------------------------------
    //  Low-PF alarm gate
    //
    //  The PZEM power-factor register (0x0008) is only meaningful while the phase is
    //  actually carrying load. At very low current it is noise (0.00, or a value that
    //  jumps between readings), so evaluating it below these floors raised false
    //  "low power factor" alarms on lightly-loaded phases. These floors gate the ALARM
    //  only: they never change stored voltage/current/power/PF or any energy total.
    // -------------------------------------------------------------------------------
    public const decimal LowPfMinCurrentA = 0.10m;
    public const decimal LowPfMinPowerW = 10m;

    /// <summary>
    /// True when a low-PF alarm should be raised for one phase. The phase must carry a
    /// real load first; otherwise the module's PF register is not evidence of anything.
    /// </summary>
    public static bool IsLowPowerFactor(decimal pf, decimal current, decimal power, DeviceConfig cfg)
        => cfg.AlarmLowPfEnabled
           && pf > 0
           && pf < cfg.LowPFThreshold
           && current >= LowPfMinCurrentA
           && power >= LowPfMinPowerW;

    public async Task ProcessAlarms(DeviceConfig cfg, EnergyDataDto data, Guid centerId, string? deviceId = null, int phaseCount = 3)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;

        var activeAlarms = await db.AlarmLogs
            .Where(a => a.CenterId == centerId && !a.IsResolved
                        // Only this device's alarms may be judged by this device's data.
                        // Resolving a center-wide set would let device A's healthy publish
                        // close device B's over-voltage alarm (a false "resolved"), and the
                        // dedupe below would let B's open alarm suppress A's real one.
                        && a.DeviceId == deviceId
                        // Liveness ("قطع ارسال داده") is owned by DeviceSilenceMonitor: resolving
                        // it here, on the next publish of any device of this center, would erase
                        // the only signal that a meter has stopped producing data.
                        && a.Title != DeviceSilencePolicy.AlarmTitle)
            .ToListAsync();

        var triggered = EvaluateConditions(cfg, data, phaseCount);

        foreach (var alarm in activeAlarms)
        {
            if (!triggered.Contains((alarm.Title, alarm.Phase ?? "")))
            {
                if (alarm.Title == "قطع فاز" && cfg.AlarmPhaseLossEnabled)
                {
                    bool recentReconnect = await db.AlarmLogs.AnyAsync(a =>
                        a.CenterId == centerId && a.Title == "اتصال فاز"
                        && a.Phase == alarm.Phase && a.OccurredAt >= now.AddMinutes(-5));
                    if (!recentReconnect)
                    {
                        db.AlarmLogs.Add(new AlarmLog
                        {
                            CenterId = centerId,
                            DeviceId = deviceId,
                            Severity = "Info",
                            Title = "اتصال فاز",
                            Message = $"{alarm.Phase} مجدداً وصل شد",
                            Phase = alarm.Phase,
                            OccurredAt = now,
                            IsResolved = true,
                            ResolvedAt = now
                        });
                    }
                }

                alarm.IsResolved = true;
                alarm.ResolvedAt = now;
                _log.LogInformation("Resolved alarm: {Title}/{Phase}", alarm.Title, alarm.Phase);
            }
        }

        foreach (var (title, phase) in triggered)
        {
            if (!activeAlarms.Any(a => a.Title == title && a.Phase == phase))
            {
                var msg = GetMessage(title, phase);
                db.AlarmLogs.Add(new AlarmLog
                {
                    CenterId = centerId,
                    DeviceId = deviceId,
                    Severity = GetSeverity(title),
                    Title = title,
                    Message = msg,
                    Phase = phase,
                    OccurredAt = now
                });
                _log.LogWarning("New alarm: {Title} - {Msg}", title, msg);
            }
        }

        await db.SaveChangesAsync();
    }

    private HashSet<(string title, string phase)> EvaluateConditions(DeviceConfig cfg, EnergyDataDto data, int phaseCount = 3)
    {
        var set = new HashSet<(string, string)>();

        void Check(string phaseName, decimal? v, decimal? i, decimal? p, decimal? pf, bool connected)
        {
            // Each rule is independent and may be switched off from the server panel.
            // A disabled rule never raises an alarm; ProcessAlarms then resolves any open
            // alarm of that title because it is absent from the triggered set.
            if (cfg.AlarmPhaseLossEnabled && !connected) set.Add(("قطع فاز", phaseName));
            if (cfg.AlarmOverVoltageEnabled && v > cfg.OverVoltageThreshold) set.Add(("ولتاژ بالا", phaseName));
            if (cfg.AlarmUnderVoltageEnabled && v > 0 && v < cfg.UnderVoltageThreshold) set.Add(("ولتاژ پایین", phaseName));
            if (cfg.AlarmOverCurrentEnabled && i > cfg.OverCurrentThreshold) set.Add(("جریان بالا", phaseName));
            if (cfg.AlarmHighPowerEnabled && p > cfg.HighPowerThreshold) set.Add(("توان بالا", phaseName));
            if (IsLowPowerFactor(pf ?? 0, i ?? 0, p ?? 0, cfg)) set.Add(("ضریب توان پایین", phaseName));
        }

        var phases = new[] { ("فاز A", data.PhaseA), ("فاز B", data.PhaseB), ("فاز C", data.PhaseC) };
        for (int i = 0; i < phaseCount && i < phases.Length; i++)
        {
            var (name, phase) = phases[i];
            Check(name, (decimal?)phase?.Voltage, (decimal?)phase?.Current, (decimal?)phase?.Power, (decimal?)phase?.Pf, phase?.Connected ?? true);
        }

        var voltages = new decimal?[]
        {
            (data.PhaseA?.Connected ?? true) ? (decimal?)data.PhaseA?.Voltage : null,
            (data.PhaseB?.Connected ?? true) ? (decimal?)data.PhaseB?.Voltage : null,
            (data.PhaseC?.Connected ?? true) ? (decimal?)data.PhaseC?.Voltage : null
        }.Where(v => v.HasValue && v > 0).ToArray();

        if (voltages.Length >= 2)
        {
            var diff = voltages.Max()!.Value - voltages.Min()!.Value;
            if (cfg.AlarmPhaseImbalanceEnabled && diff > cfg.PhaseImbalanceThreshold)
                set.Add(("عدم تعادل ولتاژ", "عمومی"));
        }

        if (cfg.AlarmFrequencyEnabled && data.Frequency > 0
            && ((decimal)data.Frequency < cfg.FreqMinThreshold || (decimal)data.Frequency > cfg.FreqMaxThreshold))
            set.Add(("فرکانس نامعتبر", "عمومی"));

        // Ambient temperature from the NTC. 0 means "no reading" and -127 is the
        // firmware's "sensor missing" sentinel after a minute of invalid samples, so
        // only a positive value can be an over-heat condition.
        if (cfg.AlarmTemperatureEnabled && data.Temperature > 0
            && (decimal)data.Temperature > cfg.TemperatureThreshold)
            set.Add(("دمای بالا", "عمومی"));

        return set;
    }

    private static string GetMessage(string title, string phase)
    {
        return title switch
        {
            "قطع فاز" => $"{phase} قطع شده است",
            "ولتاژ بالا" => $"ولتاژ {phase} از حد مجاز فراتر رفت",
            "ولتاژ پایین" => $"ولتاژ {phase} کمتر از حد مجاز است",
            "جریان بالا" => $"جریان {phase} از حد مجاز فراتر رفت",
            "توان بالا" => $"توان {phase} از حد مجاز فراتر رفت",
            "ضریب توان پایین" => $"ضریب توان {phase} کمتر از حد مجاز است",
            "عدم تعادل ولتاژ" => "اختلاف ولتاژ فازها از حد مجاز فراتر رفت",
            "فرکانس نامعتبر" => "فرکانس شبکه از محدوده مجاز خارج شد",
            "دمای بالا" => "دمای محیط از حد مجاز فراتر رفت",
            _ => $"{title}: {phase}"
        };
    }

    private static string GetSeverity(string title)
    {
        return title switch
        {
            "قطع فاز" or "ولتاژ بالا" or "ولتاژ پایین" or "فرکانس نامعتبر" or "دمای بالا" => "Critical",
            _ => "Warning"
        };
    }
}
