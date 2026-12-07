using System.ComponentModel.DataAnnotations;
using EnergyMonitor.Data;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using EnergyMonitor.Domain.Security;

namespace EnergyMonitor.Controllers.V2;

[Authorize(Policy = PermissionCodes.BillingView)]
[ApiController]
[Route("api/v2/consumer-types")]
public class ConsumerTypesController : ControllerBase
{
    private readonly AppDbContext _db;

    public ConsumerTypesController(AppDbContext db) => _db = db;

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var list = await _db.ConsumerTypes.OrderBy(c => c.SortOrder).ToListAsync(ct);
        return Ok(list);
    }

    [HttpGet("{code}")]
    public async Task<IActionResult> Get(string code, CancellationToken ct)
    {
        var item = await _db.ConsumerTypes.FindAsync([code], ct);
        if (item is null) return NotFound();
        return Ok(item);
    }

    [Authorize(Policy = PermissionCodes.BillingManage)]

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] ConsumerTypeRequest dto, CancellationToken ct)
    {
        if (await _db.ConsumerTypes.AnyAsync(c => c.Code == dto.Code, ct))
            return Conflict(new { error = "کد تکراری است" });

        var entity = new ConsumerType
        {
            Code = dto.Code,
            Name = dto.Name,
            Description = dto.Description,
            Category = Enum.TryParse<ConsumerCategory>(dto.Category, out var cat) ? cat : ConsumerCategory.Other,
            BillingModel = Enum.TryParse<BillingModel>(dto.BillingModel, out var bm) ? bm : BillingModel.TOU,
            HasTOU = dto.HasTOU,
            HasTieredRates = dto.HasTieredRates,
            SortOrder = dto.SortOrder,
            IsActive = dto.IsActive
        };
        _db.ConsumerTypes.Add(entity);
        await _db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(Get), new { code = entity.Code }, entity);
    }

    [Authorize(Policy = PermissionCodes.BillingManage)]

    [HttpPut("{code}")]
    public async Task<IActionResult> Update(string code, [FromBody] ConsumerTypeRequest dto, CancellationToken ct)
    {
        var entity = await _db.ConsumerTypes.FindAsync([code], ct);
        if (entity is null) return NotFound();

        entity.Name = dto.Name;
        entity.Description = dto.Description;
        entity.Category = Enum.TryParse<ConsumerCategory>(dto.Category, out var cat) ? cat : ConsumerCategory.Other;
        entity.BillingModel = Enum.TryParse<BillingModel>(dto.BillingModel, out var bm) ? bm : BillingModel.TOU;
        entity.HasTOU = dto.HasTOU;
        entity.HasTieredRates = dto.HasTieredRates;
        entity.SortOrder = dto.SortOrder;
        entity.IsActive = dto.IsActive;
        await _db.SaveChangesAsync(ct);
        return Ok(entity);
    }

    [Authorize(Policy = PermissionCodes.BillingManage)]

    [HttpDelete("{code}")]
    public async Task<IActionResult> Delete(string code, CancellationToken ct)
    {
        var entity = await _db.ConsumerTypes.FindAsync([code], ct);
        if (entity is null) return NotFound();
        _db.ConsumerTypes.Remove(entity);
        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    // ===== Tiered Rate Management =====

    [HttpGet("{code}/tiers/{year}")]
    public async Task<IActionResult> GetTiers(string code, int year, CancellationToken ct)
    {
        var config = await _db.ConsumerTypeYearlyConfigs
            .Include(c => c.TieredRates.OrderBy(t => t.SortOrder))
            .FirstOrDefaultAsync(c => c.ConsumerTypeCode == code && c.Year == year, ct);
        if (config is null)
            return Ok(Array.Empty<TieredRateDto>());
        return Ok(config.TieredRates.Select(t => new TieredRateDto
        {
            TierFrom = t.TierFrom,
            TierTo = t.TierTo,
            Coefficient = t.Coefficient ?? 0,
            RatePerKwh = t.RatePerKwh,
            SortOrder = t.SortOrder
        }).ToList());
    }

    [Authorize(Policy = PermissionCodes.BillingManage)]

    [HttpPut("{code}/tiers/{year}")]
    public async Task<IActionResult> SaveTiers(string code, int year, [FromBody] List<TieredRateDto> tiers, CancellationToken ct)
    {
        if (tiers.Count == 0)
            return BadRequest("حداقل یک پله باید تعریف شود.");

        var errors = new List<string>();
        for (int i = 0; i < tiers.Count; i++)
        {
            var t = tiers[i];
            if (t.TierFrom < 0) errors.Add($"پله {i + 1}: «از» نمی‌تواند منفی باشد.");
            if (t.TierTo < 0) errors.Add($"پله {i + 1}: «تا» نمی‌تواند منفی باشد.");
            if (t.TierTo > 0 && t.TierTo <= t.TierFrom) errors.Add($"پله {i + 1}: «تا» باید بزرگ‌تر از «از» باشد.");
            if (t.Coefficient < 0) errors.Add($"پله {i + 1}: ضریب نمی‌تواند منفی باشد.");
            if (t.RatePerKwh < 0) errors.Add($"پله {i + 1}: نرخ نمی‌تواند منفی باشد.");
            if (i > 0 && t.TierFrom < tiers[i - 1].TierTo)
                errors.Add($"تداخل پله‌ها: پله {i} تا {tiers[i - 1].TierTo} تعریف شده ولی پله {i + 1} از {t.TierFrom} شروع می‌شود.");
        }
        if (errors.Count > 0) return BadRequest(string.Join(" | ", errors));

        try
        {
            var config = await _db.ConsumerTypeYearlyConfigs
                .FirstOrDefaultAsync(c => c.ConsumerTypeCode == code && c.Year == year, ct);
            if (config is null)
            {
                config = new ConsumerTypeYearlyConfig { ConsumerTypeCode = code, Year = year };
                _db.ConsumerTypeYearlyConfigs.Add(config);
                await _db.SaveChangesAsync(ct);
            }

            var oldTiers = await _db.ConsumerTypeTieredRates
                .Where(t => t.ConsumerTypeYearlyConfigId == config.Id)
                .ToListAsync(ct);
            _db.ConsumerTypeTieredRates.RemoveRange(oldTiers);

            int sort = 1;
            foreach (var t in tiers)
            {
                _db.ConsumerTypeTieredRates.Add(new ConsumerTypeTieredRate
                {
                    ConsumerTypeYearlyConfigId = config.Id,
                    TierFrom = t.TierFrom,
                    TierTo = t.TierTo,
                    Coefficient = t.Coefficient,
                    RatePerKwh = t.RatePerKwh,
                    SortOrder = sort++
                });
            }

            await _db.SaveChangesAsync(ct);

            var saved = await _db.ConsumerTypeTieredRates
                .Where(t => t.ConsumerTypeYearlyConfigId == config.Id)
                .OrderBy(t => t.SortOrder)
                .Select(t => new TieredRateDto
                {
                    TierFrom = t.TierFrom,
                    TierTo = t.TierTo,
                    Coefficient = t.Coefficient ?? 0,
                    RatePerKwh = t.RatePerKwh,
                    SortOrder = t.SortOrder
                }).ToListAsync(ct);
            return Ok(saved);
        }
        catch (Exception ex)
        {
            return StatusCode(500, ex.GetBaseException().Message);
        }
    }

    // ===== Official Residential Tariff Tables =====

    /// <summary>
    /// The 1405 residential tables, exactly as stored in the database. The panel uses this
    /// to show the user which region/season/pattern table produced an invoice line.
    /// </summary>
    [HttpGet("residential-bands/{year}")]
    public async Task<IActionResult> GetResidentialBands(int year, CancellationToken ct)
    {
        var bands = await _db.ResidentialTariffBands
            .Where(b => b.Year == year)
            .OrderBy(b => b.RegionCode)
            .ThenBy(b => b.Season)
            .ThenBy(b => b.Scenario)
            .ThenBy(b => b.SortOrder)
            .Select(b => new ResidentialBandDto
            {
                Id = b.Id,
                Year = b.Year,
                RegionCode = b.RegionCode,
                Season = b.Season,
                Scenario = b.Scenario,
                PatternFromKWh = b.PatternFromKWh,
                PatternToKWh = b.PatternToKWh,
                BandFromKWh = b.BandFromKWh,
                BandToKWh = b.BandToKWh,
                Coefficient = b.Coefficient,
                TariffFactor = b.TariffFactor,
                SortOrder = b.SortOrder,
                SourceDocument = b.SourceDocument,
                Description = b.Description
            })
            .ToListAsync(ct);

        return Ok(bands);
    }
}

public class ResidentialBandDto
{
    public Guid Id { get; set; }
    public int Year { get; set; }
    public string RegionCode { get; set; } = "";
    public string Season { get; set; } = "";
    public string Scenario { get; set; } = "";
    public decimal PatternFromKWh { get; set; }
    public decimal PatternToKWh { get; set; }
    public decimal BandFromKWh { get; set; }
    public decimal BandToKWh { get; set; }
    public decimal Coefficient { get; set; }
    public decimal TariffFactor { get; set; }
    public int SortOrder { get; set; }
    public string? SourceDocument { get; set; }
    public string? Description { get; set; }
}

public class TieredRateDto
{
    public decimal TierFrom { get; set; }
    public decimal TierTo { get; set; }
    public decimal Coefficient { get; set; }
    public decimal RatePerKwh { get; set; }
    public int SortOrder { get; set; }
}

public class ConsumerTypeRequest
{
    [Required] public string Code { get; set; } = "";
    [Required] public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Category { get; set; } = "Industrial";
    public string BillingModel { get; set; } = "TOU";
    public bool HasTOU { get; set; } = true;
    public bool HasTieredRates { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}
