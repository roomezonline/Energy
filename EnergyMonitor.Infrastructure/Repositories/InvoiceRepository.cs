using System.Data;
using System.Globalization;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Interfaces;
using EnergyMonitor.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Infrastructure.Repositories;

public class InvoiceRepository : Repository<Invoice>, IInvoiceRepository
{
    private const string InvoiceNumberSequence = "InvoiceNumberSeq";

    public InvoiceRepository(AppDbContext db) : base(db) { }

    public async Task<Invoice?> GetByIdempotencyKeyAsync(Guid key, CancellationToken ct = default)
    {
        return await _db.Invoices
            .Include(i => i.Details)
            .Include(i => i.TariffSnapshot)
            .FirstOrDefaultAsync(i => i.IdempotencyKey == key, ct);
    }

    public async Task<List<Invoice>> GetByCenterAsync(Guid centerId, CancellationToken ct = default)
    {
        return await _db.Invoices
            .Where(i => i.CenterId == centerId)
            .OrderByDescending(i => i.CreatedAt)
            .AsNoTracking()
            .ToListAsync(ct);
    }

    /// <summary>
    /// Allocates the next invoice number.
    ///
    /// The previous implementation used COUNT(*) + 1, which is not atomic (two concurrent
    /// saves got the same number and one hit the unique index) and re-uses numbers after a
    /// delete. A SQL sequence is atomic and monotonic; Program.cs creates it at startup.
    /// If the sequence is missing (very old database), fall back to max+1 of the numbers
    /// already stored, which is still monotonic.
    /// </summary>
    public async Task<string> GetNextInvoiceNumberAsync(CancellationToken ct = default)
    {
        var next = await NextSequenceValueAsync(ct);
        var now = DateTime.UtcNow;
        return $"INV-{now:yyyyMMdd}-{next:D4}";
    }

    private async Task<long> NextSequenceValueAsync(CancellationToken ct)
    {
        var connection = _db.Database.GetDbConnection();
        var openedHere = false;

        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(ct);
            openedHere = true;
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT NEXT VALUE FOR {InvoiceNumberSequence}";
            var value = await cmd.ExecuteScalarAsync(ct);
            return Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            // Sequence unavailable: derive a monotonic value from stored invoice numbers.
            var numbers = await _db.Invoices.AsNoTracking()
                .Select(i => i.InvoiceNumber)
                .ToListAsync(ct);

            long max = 0;
            foreach (var number in numbers)
            {
                // Format: INV-yyyyMMdd-NNNN (the sequence part is everything after the 2nd dash)
                if (string.IsNullOrEmpty(number)) continue;
                var firstDash = number.IndexOf('-');
                if (firstDash < 0) continue;
                var secondDash = number.IndexOf('-', firstDash + 1);
                if (secondDash < 0) continue;
                var suffix = number[(secondDash + 1)..];
                if (long.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    max = Math.Max(max, parsed);
            }
            return max + 1;
        }
        finally
        {
            if (openedHere) await connection.CloseAsync();
        }
    }
}
