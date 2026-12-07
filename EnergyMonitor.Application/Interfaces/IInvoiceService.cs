using EnergyMonitor.Domain.Entities;

namespace EnergyMonitor.Application.Interfaces;

public class BillingOverrideItem
{
    public string FieldName { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public decimal? OverrideValue { get; set; }
    public string? OverrideReason { get; set; }
}

public class SaveInvoiceRequest
{
    public Guid CenterId { get; set; }
    /// <summary>Optional device scope; must belong to <see cref="CenterId"/>.</summary>
    public string? DeviceId { get; set; }
    public Guid? TariffId { get; set; }
    public string FromDate { get; set; } = string.Empty;
    public string ToDate { get; set; } = string.Empty;
    public Guid? IdempotencyKey { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public List<BillingOverrideItem>? Overrides { get; set; }

    /// <summary>
    /// The operator has explicitly accepted issuing this invoice from a device whose
    /// calibration was never validated against a reference meter.
    ///
    /// Manual multiplicative calibration is the normal, supported way to operate the
    /// meter: the factors live on the device and the numbers it sends are already
    /// calibrated. The reference-meter certificate is an OPTIONAL seal, not a
    /// prerequisite for billing. Without this flag the server still refuses, so an
    /// automated caller can never produce an uncalibrated "final" invoice by accident;
    /// with it, the human decision is recorded in the log.
    /// </summary>
    public bool AcknowledgeUncalibrated { get; set; }
}

public class SaveInvoiceResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public Invoice? Invoice { get; set; }
    public bool IsDuplicate { get; set; }
}

public interface IInvoiceService
{
    Task<SaveInvoiceResult> SaveInvoiceAsync(SaveInvoiceRequest request, CancellationToken ct = default);
}
