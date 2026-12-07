using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace EnergyMonitor.Controllers;

/// <summary>
/// Center-level consumption summary used by the monitoring screen.
///
/// It now aggregates *every* active device of the center (the old code used only the
/// first one), applies the shared sanity bounds, honours device-scoped limits and
/// evaluates each limit on its real period (Saturday-based weeks, Persian months).
/// </summary>
[Authorize(Policy = PermissionCodes.MonitorView)]
[ApiController]
[Route("api/consumption")]
public class ConsumptionController : ControllerBase
{
    private const decimal MaxPeakCurrentA = 100m;        // PZEM-004T range
    private const decimal MaxPeakPowerW = 25_000m;       // 230 V × 100 A ≈ 23 kW

    private readonly AppDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public ConsumptionController(AppDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    [HttpGet("{centerId}")]
    public async Task<IActionResult> GetCurrent(Guid centerId)
    {
        if (!_currentUser.CanAccessCenter(centerId)) return Forbid();

        var center = await _db.Centers.FindAsync(centerId);
        if (center is null) return NotFound();

        var devices = await _db.Devices.AsNoTracking()
            .Where(d => d.CenterId == centerId && d.IsActive)
            .Select(d => new { d.Id, d.DeviceId })
            .ToListAsync();
        if (devices.Count == 0)
            return NotFound(new { error = "مرکز فاقد دستگاه فعال است" });

        var deviceIds = devices.Select(d => d.DeviceId).Distinct().ToList();

        var now = DateTime.UtcNow;
        var iranTz = TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");
        var iranNow = TimeZoneInfo.ConvertTimeFromUtc(now, iranTz);
        var pc = new PersianCalendar();

        var todayStart = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(iranNow.Date, DateTimeKind.Unspecified), iranTz);
        var monthStart = LimitPeriods.StartUtc(LimitPeriods.Monthly, iranNow, iranTz, pc)!.Value;

        var todayTotal = await SumAsync(deviceIds, todayStart);
        var monthTotal = await SumAsync(deviceIds, monthStart);

        var todayPeak = await _db.EnergyConsumptions
            .Where(e => deviceIds.Contains(e.DeviceId) && e.Timestamp >= todayStart)
            .GroupBy(e => 1)
            .Select(g => new
            {
                peakA = g.Max(e => e.PeakCurrentA),
                peakB = g.Max(e => e.PeakCurrentB),
                peakC = g.Max(e => e.PeakCurrentC),
                peakWA = g.Max(e => e.PeakPowerA),
                peakWB = g.Max(e => e.PeakPowerB),
                peakWC = g.Max(e => e.PeakPowerC)
            }).FirstOrDefaultAsync();

        decimal Cap(decimal v, decimal max) => v < 0 || v > max ? 0 : v;

        var limits = await _db.EnergyLimits.AsNoTracking()
            .Where(l => l.CenterId == centerId && l.IsActive)
            .ToListAsync();

        var deviceIdById = devices.ToDictionary(d => d.Id, d => d.DeviceId);
        var limitViews = new List<object>(limits.Count);

        foreach (var l in limits)
        {
            var scope = l.DeviceId.HasValue
                ? (deviceIdById.TryGetValue(l.DeviceId.Value, out var one) ? new List<string> { one } : new List<string>())
                : deviceIds;
            if (scope.Count == 0) continue;

            decimal value;
            if (string.Equals(l.LimitType, "Power", StringComparison.OrdinalIgnoreCase))
            {
                var latestW = await _db.EnergySnapshots.AsNoTracking()
                    .Where(s => scope.Contains(s.DeviceId) && s.TotalPower >= 0 && s.TotalPower <= EnergyDeltaEngine.MaxStoredRowPowerW)
                    .OrderByDescending(s => s.Timestamp)
                    .Select(s => (decimal?)s.TotalPower)
                    .FirstOrDefaultAsync() ?? 0m;
                value = Math.Round(latestW / 1000m, 3);
            }
            else
            {
                var start = LimitPeriods.StartUtc(l.PeriodType, iranNow, iranTz, pc);
                value = start is null ? 0m : await SumAsync(scope, start.Value);
            }

            limitViews.Add(new
            {
                l.Id,
                l.LimitType,
                l.PeriodType,
                l.MaxValue,
                l.AlertThresholdPercent,
                deviceId = l.DeviceId.HasValue
                    ? (deviceIdById.TryGetValue(l.DeviceId.Value, out var scopedId) ? scopedId : null)
                    : null,
                currentValue = Math.Round(value, 2),
                usagePercent = LimitPeriods.UsagePercent(value, l.MaxValue)
            });
        }

        return Ok(new
        {
            centerId,
            deviceId = deviceIds[0],
            centerName = center.Name,
            deviceCount = deviceIds.Count,
            today = new
            {
                totalKWh = Math.Round(todayTotal, 4),
                peakCurrent = new
                {
                    phaseA = Math.Round(Cap(todayPeak?.peakA ?? 0, MaxPeakCurrentA), 2),
                    phaseB = Math.Round(Cap(todayPeak?.peakB ?? 0, MaxPeakCurrentA), 2),
                    phaseC = Math.Round(Cap(todayPeak?.peakC ?? 0, MaxPeakCurrentA), 2)
                },
                peakPower = new
                {
                    phaseA = Math.Round(Cap(todayPeak?.peakWA ?? 0, MaxPeakPowerW), 1),
                    phaseB = Math.Round(Cap(todayPeak?.peakWB ?? 0, MaxPeakPowerW), 1),
                    phaseC = Math.Round(Cap(todayPeak?.peakWC ?? 0, MaxPeakPowerW), 1)
                }
            },
            month = new
            {
                totalKWh = Math.Round(monthTotal, 4)
            },
            limits = limitViews
        });
    }

    [HttpGet("{centerId}/history")]
    public async Task<IActionResult> GetHistory(Guid centerId, int months = 12)
    {
        if (!_currentUser.CanAccessCenter(centerId)) return Forbid();

        var center = await _db.Centers.FindAsync(centerId);
        if (center is null) return NotFound();

        if (months < 1) months = 1;
        if (months > 60) months = 60; // bounded work

        var deviceIds = await _db.Devices.AsNoTracking()
            .Where(d => d.CenterId == centerId && d.IsActive)
            .Select(d => d.DeviceId)
            .Distinct()
            .ToListAsync();
        if (deviceIds.Count == 0)
            return NotFound(new { error = "مرکز فاقد دستگاه فعال است" });

        var iranTz = TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");
        var iranNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, iranTz);
        var pc = new PersianCalendar();
        var currentMonthStart = pc.ToDateTime(pc.GetYear(iranNow), pc.GetMonth(iranNow), 1, 0, 0, 0, 0);

        var overallStart = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(pc.AddMonths(currentMonthStart, -(months - 1)), DateTimeKind.Unspecified), iranTz);

        // Load once (bounded by the month window) instead of querying per month.
        var allCons = await _db.EnergyConsumptions.AsNoTracking()
            .Where(e => deviceIds.Contains(e.DeviceId) && e.Timestamp >= overallStart
                        && e.DeltaA >= 0 && e.DeltaA <= EnergyDeltaEngine.MaxStoredRowKWh
                        && e.DeltaB >= 0 && e.DeltaB <= EnergyDeltaEngine.MaxStoredRowKWh
                        && e.DeltaC >= 0 && e.DeltaC <= EnergyDeltaEngine.MaxStoredRowKWh)
            .Select(e => new { e.Timestamp, e.DeltaA, e.DeltaB, e.DeltaC })
            .ToListAsync();

        var monthlyData = new List<object>();
        for (int i = 0; i < months; i++)
        {
            var startIran = pc.AddMonths(currentMonthStart, -(months - 1 - i));
            var start = TimeZoneInfo.ConvertTimeToUtc(
                DateTime.SpecifyKind(startIran, DateTimeKind.Unspecified), iranTz);
            var end = TimeZoneInfo.ConvertTimeToUtc(
                DateTime.SpecifyKind(pc.AddMonths(startIran, 1), DateTimeKind.Unspecified), iranTz);

            var totalKWh = allCons
                .Where(e => e.Timestamp >= start && e.Timestamp < end)
                .Sum(e => e.DeltaA + e.DeltaB + e.DeltaC);

            monthlyData.Add(new
            {
                year = pc.GetYear(startIran),
                month = pc.GetMonth(startIran),
                totalKWh = Math.Round(totalKWh, 4)
            });
        }

        return Ok(monthlyData);
    }

    private Task<decimal> SumAsync(List<string> deviceIds, DateTime fromUtc)
        => _db.EnergyConsumptions
            .Where(e => deviceIds.Contains(e.DeviceId) && e.Timestamp >= fromUtc
                        && e.DeltaA >= 0 && e.DeltaA <= EnergyDeltaEngine.MaxStoredRowKWh
                        && e.DeltaB >= 0 && e.DeltaB <= EnergyDeltaEngine.MaxStoredRowKWh
                        && e.DeltaC >= 0 && e.DeltaC <= EnergyDeltaEngine.MaxStoredRowKWh)
            .SumAsync(e => e.DeltaA + e.DeltaB + e.DeltaC);
}
