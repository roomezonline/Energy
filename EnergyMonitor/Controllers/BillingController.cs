using System.ComponentModel.DataAnnotations;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Domain.Interfaces;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EnergyMonitor.Controllers;

/// <summary>
/// Legacy <c>api/billing</c> entry point, kept for backwards compatibility.
///
/// It used to contain a completely separate billing engine (hourly SQL aggregation,
/// only the first device of the center, a different TOU classifier and a different
/// sanity limit) and wrote invoices into the old <c>Invoices</c> table. Two engines
/// producing different totals for the same period is exactly the inconsistency the
/// system is being rebuilt to remove, so this controller now delegates to the one
/// authoritative service used by <c>api/v2/billing</c>.
/// </summary>
[Authorize]
[ApiController]
[Route("api/billing")]
public class BillingController : ControllerBase
{
    private readonly IBillingService _billing;
    private readonly IInvoiceRepository _invoices;
    private readonly ICurrentUserService _currentUser;

    public BillingController(IBillingService billing, IInvoiceRepository invoices, ICurrentUserService currentUser)
    {
        _billing = billing;
        _invoices = invoices;
        _currentUser = currentUser;
    }

    [HttpPost("calculate")]
    public async Task<IActionResult> Calculate([FromBody] BillingRequest request, CancellationToken ct)
    {
        if (!_currentUser.CanAccessCenter(request.CenterId)) return Forbid();

        try
        {
            var result = await _billing.CalculateAsync(new BillingCalculationRequest
            {
                CenterId = request.CenterId,
                TariffId = request.TariffId,
                FromDate = request.FromDate,
                ToDate = request.ToDate
            }, ct);

            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("invoices/{centerId:guid}")]
    public async Task<IActionResult> GetInvoices(Guid centerId, CancellationToken ct)
    {
        if (!_currentUser.CanAccessCenter(centerId)) return Forbid();

        // Read the authoritative invoice store (InvoiceRecords), not the legacy table.
        var invoices = await _invoices.GetByCenterAsync(centerId, ct);

        return Ok(invoices.Select(i => new
        {
            i.Id,
            i.InvoiceNumber,
            i.CenterId,
            i.DeviceId,
            i.FromDate,
            i.ToDate,
            i.TotalKWh,
            i.SubTotal,
            i.TaxAmount,
            i.GrandTotal,
            i.Status,
            i.CreatedAt
        }));
    }
}

public class BillingRequest
{
    [Required(ErrorMessage = "شناسه مرکز الزامی است")]
    public Guid CenterId { get; set; }
    [Required(ErrorMessage = "تاریخ شروع الزامی است")]
    public string FromDate { get; set; } = "";
    [Required(ErrorMessage = "تاریخ پایان الزامی است")]
    public string ToDate { get; set; } = "";
    public Guid? TariffId { get; set; }
}
