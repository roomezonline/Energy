using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace EnergyMonitor.Controllers.V2;

[Authorize(Policy = PermissionCodes.ReportView)]
[ApiController]
[Route("api/v2/reports")]
public class ReportsController : ControllerBase
{
    /// <summary>
    /// Iran is fixed at UTC+03:30 (no DST since 2022), so a local day boundary can be
    /// expressed as a constant offset inside a SQL GROUP BY. Deriving it from
    /// TimeZoneInfo keeps it in sync with the rest of the pipeline instead of hard-coding
    /// 210 in the query.
    /// </summary>
    private static readonly int IranOffsetMinutes =
        (int)TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time").BaseUtcOffset.TotalMinutes;

    private readonly AppDbContext _db;
    private readonly ILogger<ReportsController> _log;
    private readonly ICurrentUserService _currentUser;
    private readonly ICenterAccess _access;

    public ReportsController(AppDbContext db, ILogger<ReportsController> log, ICurrentUserService currentUser, ICenterAccess access)
    {
        _db = db;
        _log = log;
        _currentUser = currentUser;
        _access = access;
    }

    [HttpGet("{centerId}/daily")]
    public async Task<IActionResult> GetDaily(Guid centerId, [FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? deviceId)
    {
        if (!await _access.CanAccessCenterAsync(centerId)) return Forbid();
        var center = await _db.Centers.FindAsync(centerId);
        if (center is null) return NotFound();

        var deviceIds = await GetDeviceIdsAsync(centerId, deviceId);
        if (deviceIds.Count == 0) return Ok(new List<object>());

        var (fromUtc, toUtc) = ResolveRange(from, to);
        var rows = await DailyTotalsAsync(deviceIds, fromUtc, toUtc);

        var pc = new PersianCalendar();
        var daily = rows.Select(r => new
        {
            date = FormatJalali(r.Date, pc),
            phaseAKWh = Math.Round(r.A, 4),
            phaseBKWh = Math.Round(r.B, 4),
            phaseCKWh = Math.Round(r.C, 4),
            totalKWh = Math.Round(r.Total, 4)
        }).ToList<object>();
        return Ok(daily);
    }

    [HttpGet("{centerId}/monthly")]
    public async Task<IActionResult> GetMonthly(Guid centerId, [FromQuery] int year, [FromQuery] int? compareTo, [FromQuery] string? deviceId)
    {
        if (!await _access.CanAccessCenterAsync(centerId)) return Forbid();
        var center = await _db.Centers.FindAsync(centerId);
        if (center is null) return NotFound();

        var deviceIds = await GetDeviceIdsAsync(centerId, deviceId);
        var iranTz = TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");
        var pc = new PersianCalendar();

        Dictionary<int, decimal> monthTotals = new();
        Dictionary<int, decimal>? compareTotals = null;

        if (deviceIds.Count > 0)
        {
            var yearStart = TimeZoneInfo.ConvertTimeToUtc(pc.ToDateTime(year, 1, 1, 0, 0, 0, 0), iranTz);
            var yearEnd = TimeZoneInfo.ConvertTimeToUtc(pc.ToDateTime(year + 1, 1, 1, 0, 0, 0, 0), iranTz);
            monthTotals = await MonthlyTotalsAsync(deviceIds, yearStart, yearEnd, pc);

            if (compareTo.HasValue)
            {
                var cStart = TimeZoneInfo.ConvertTimeToUtc(pc.ToDateTime(compareTo.Value, 1, 1, 0, 0, 0, 0), iranTz);
                var cEnd = TimeZoneInfo.ConvertTimeToUtc(pc.ToDateTime(compareTo.Value + 1, 1, 1, 0, 0, 0, 0), iranTz);
                compareTotals = await MonthlyTotalsAsync(deviceIds, cStart, cEnd, pc);
            }
        }

        var result = new List<object>();
        for (int m = 1; m <= 12; m++)
        {
            monthTotals.TryGetValue(m, out var total);
            decimal? compareTotal = null;
            if (compareTotals != null && compareTotals.TryGetValue(m, out var ct)) compareTotal = ct;
            result.Add(new { month = m, year, totalKWh = Math.Round(total, 4), compareToYear = compareTo, compareToKWh = compareTotal.HasValue ? (decimal?)Math.Round(compareTotal.Value, 4) : null });
        }
        return Ok(result);
    }

    [HttpGet("{centerId}/peak")]
    public async Task<IActionResult> GetPeak(Guid centerId, [FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? deviceId)
    {
        if (!await _access.CanAccessCenterAsync(centerId)) return Forbid();
        var center = await _db.Centers.FindAsync(centerId);
        if (center is null) return NotFound();

        var deviceIds = await GetDeviceIdsAsync(centerId, deviceId);
        if (deviceIds.Count == 0)
            return Ok(new { peakKWh = 0, peakDate = "", peakHour = -1 });

        var (fromUtc, toUtc) = ResolveRange(from, to);

        // Peak interval = highest summed total across devices at the same timestamp.
        // Fully aggregated in SQL (GROUP BY Timestamp + TOP 1) — no rows loaded into memory.
        var peak = await QuerySanitized(deviceIds, fromUtc, toUtc)
            .GroupBy(c => c.Timestamp)
            .Select(g => new { Timestamp = g.Key, Total = g.Sum(c => c.DeltaA + c.DeltaB + c.DeltaC) })
            .OrderByDescending(g => g.Total)
            .FirstOrDefaultAsync();

        if (peak is null)
            return Ok(new { peakKWh = 0, peakDate = "", peakHour = -1 });

        var iranTz = TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");
        var pc = new PersianCalendar();
        var iranPt = TimeZoneInfo.ConvertTimeFromUtc(peak.Timestamp, iranTz);
        return Ok(new { peakKWh = Math.Round(peak.Total, 4), peakDate = FormatJalali(iranPt.Date, pc), peakHour = iranPt.Hour });
    }

    [HttpGet("{centerId}/comparison")]
    public async Task<IActionResult> Compare(Guid centerId,
        [FromQuery] string from1, [FromQuery] string to1,
        [FromQuery] string from2, [FromQuery] string to2,
        [FromQuery] string? deviceId)
    {
        if (!await _access.CanAccessCenterAsync(centerId)) return Forbid();
        var center = await _db.Centers.FindAsync(centerId);
        if (center is null) return NotFound();

        var deviceIds = await GetDeviceIdsAsync(centerId, deviceId);

        async Task<decimal> PeriodTotalAsync(string fStr, string tStr)
        {
            if (deviceIds.Count == 0) return 0m;
            var (fUtc, tUtc) = ResolveRange(fStr, tStr);
            return await QuerySanitized(deviceIds, fUtc, tUtc)
                .SumAsync(x => x.DeltaA + x.DeltaB + x.DeltaC);
        }

        var total1 = await PeriodTotalAsync(from1, to1);
        var total2 = await PeriodTotalAsync(from2, to2);
        var delta = total1 - total2;
        var deltaPercent = total2 > 0 ? (delta / total2 * 100) : 0;
        return Ok(new
        {
            period1 = new { from = from1, to = to1, totalKWh = Math.Round(total1, 4) },
            period2 = new { from = from2, to = to2, totalKWh = Math.Round(total2, 4) },
            deltaKWh = Math.Round(delta, 4),
            deltaPercent = Math.Round(deltaPercent, 1)
        });
    }

    [HttpGet("{centerId}/export")]
    public async Task<IActionResult> ExportCsv(Guid centerId, [FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? deviceId)
    {
        if (!await _access.CanAccessCenterAsync(centerId)) return Forbid();
        var center = await _db.Centers.FindAsync(centerId);
        if (center is null) return NotFound();

        var deviceIds = await GetDeviceIdsAsync(centerId, deviceId);
        var (fromUtc, toUtc) = ResolveRange(from, to);
        var rows = deviceIds.Count == 0
            ? new List<DailyTotalRow>()
            : await DailyTotalsAsync(deviceIds, fromUtc, toUtc);

        var pc = new PersianCalendar();
        var csv = new System.Text.StringBuilder();
        csv.AppendLine("تاریخ,فاز A (kWh),فاز B (kWh),فاز C (kWh),جمع کل (kWh)");
        foreach (var r in rows)
            csv.AppendLine($"{FormatJalali(r.Date, pc)},{r.A:F4},{r.B:F4},{r.C:F4},{r.Total:F4}");
        var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        return File(bytes, "text/csv", $"consumption_{center.Name}_{from}_{to}.csv");
    }

    private async Task<List<string>> GetActiveDeviceIdsAsync(Guid centerId)
        => await GetDeviceIdsAsync(centerId, null);

    private async Task<List<string>> GetDeviceIdsAsync(Guid centerId, string? deviceId)
    {
        var query = _db.Devices.AsNoTracking().Where(d => d.CenterId == centerId && d.IsActive);
        if (!string.IsNullOrEmpty(deviceId))
            query = query.Where(d => d.DeviceId == deviceId);
        return await query.OrderBy(d => d.DisplayName).Select(d => d.DeviceId).ToListAsync();
    }

    // Server-side aggregation by Iran-local day, returning one row per day.
    private async Task<List<DailyTotalRow>> DailyTotalsAsync(List<string> deviceIds, DateTime fromUtc, DateTime toUtc)
        => await QuerySanitized(deviceIds, fromUtc, toUtc)
            .GroupBy(c => c.Timestamp.AddMinutes(IranOffsetMinutes).Date)
            .Select(g => new DailyTotalRow
            {
                Date = g.Key,
                A = g.Sum(c => c.DeltaA),
                B = g.Sum(c => c.DeltaB),
                C = g.Sum(c => c.DeltaC),
                Total = g.Sum(c => c.DeltaA + c.DeltaB + c.DeltaC)
            })
            .OrderBy(r => r.Date)
            .ToListAsync();

    // Two aggregated queries per year (day-level), then Persian-month grouping in memory (≤366 rows).
    private async Task<Dictionary<int, decimal>> MonthlyTotalsAsync(List<string> deviceIds, DateTime fromUtc, DateTime toUtc, PersianCalendar pc)
    {
        var daily = await DailyTotalsAsync(deviceIds, fromUtc, toUtc);
        return daily.GroupBy(r => pc.GetMonth(r.Date))
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Total));
    }

    // Same sanity bounds as billing/dashboard/monitor, from one shared constant.
    private IQueryable<EnergyConsumption> QuerySanitized(List<string> deviceIds, DateTime fromUtc, DateTime toUtc)
        => _db.EnergyConsumptions.Where(c => deviceIds.Contains(c.DeviceId)
            && c.Timestamp >= fromUtc && c.Timestamp < toUtc
            && c.DeltaA >= 0 && c.DeltaA <= EnergyDeltaEngine.MaxStoredRowKWh
            && c.DeltaB >= 0 && c.DeltaB <= EnergyDeltaEngine.MaxStoredRowKWh
            && c.DeltaC >= 0 && c.DeltaC <= EnergyDeltaEngine.MaxStoredRowKWh);

    private static string FormatJalali(DateTime date, PersianCalendar pc)
        => $"{pc.GetYear(date):D4}/{pc.GetMonth(date):D2}/{pc.GetDayOfMonth(date):D2}";

    private static (DateTime fromUtc, DateTime toUtc) ResolveRange(string? from, string? to)
    {
        var iranTz = TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");
        var pc = new PersianCalendar();
        var iranNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, iranTz);
        var fromDate = string.IsNullOrEmpty(from)
            ? pc.ToDateTime(pc.GetYear(iranNow), pc.GetMonth(iranNow), 1, 0, 0, 0, 0)
            : ParsePersianDate(from, pc);
        var toDate = string.IsNullOrEmpty(to) ? iranNow : ParsePersianDate(to, pc).AddDays(1);
        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(fromDate, iranTz);
        var toUtc = TimeZoneInfo.ConvertTimeToUtc(toDate, iranTz);
        return (fromUtc, toUtc);
    }

    private static DateTime ParsePersianDate(string persianDate, PersianCalendar pc)
    {
        persianDate = persianDate.Trim();
        // Accept Persian/Arabic-Indic digits (e.g. ۱۴۰۵/۰۷/۲۱) sent by the datepicker
        var sb = new System.Text.StringBuilder(persianDate.Length);
        foreach (var ch in persianDate)
        {
            sb.Append(ch switch
            {
                >= '۰' and <= '۹' => (char)('0' + (ch - '۰')),
                >= '٠' and <= '٩' => (char)('0' + (ch - '٠')),
                _ => ch
            });
        }
        var parts = sb.ToString().Split('/');
        if (parts.Length != 3) throw new ArgumentException("تاریخ نامعتبر است");
        return pc.ToDateTime(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), 0, 0, 0, 0);
    }

    private sealed class DailyTotalRow
    {
        public DateTime Date { get; set; }
        public decimal A { get; set; }
        public decimal B { get; set; }
        public decimal C { get; set; }
        public decimal Total { get; set; }
    }
}
