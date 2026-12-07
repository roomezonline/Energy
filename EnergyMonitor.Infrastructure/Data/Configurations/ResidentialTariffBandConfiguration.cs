using EnergyMonitor.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EnergyMonitor.Infrastructure.Data.Configurations;

public class ResidentialTariffBandConfiguration : IEntityTypeConfiguration<ResidentialTariffBand>
{
    public void Configure(EntityTypeBuilder<ResidentialTariffBand> builder)
    {
        // Pin the schema. The SQL login's default schema on production is not dbo, so an
        // unqualified CREATE from EnsureCreated() would land in the default schema while the
        // schema-upgrade step seeds dbo.ResidentialTariffBands — two tables, and the empty
        // one would win name resolution. An explicit schema keeps both paths on one table.
        builder.ToTable("ResidentialTariffBands", "dbo");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.RegionCode).HasMaxLength(10).IsRequired();
        builder.Property(x => x.Season).HasMaxLength(10).IsRequired();
        builder.Property(x => x.Scenario).HasMaxLength(20).IsRequired();
        builder.Property(x => x.PatternFromKWh).HasColumnType("decimal(10,2)");
        builder.Property(x => x.PatternToKWh).HasColumnType("decimal(10,2)");
        builder.Property(x => x.BandFromKWh).HasColumnType("decimal(10,2)");
        builder.Property(x => x.BandToKWh).HasColumnType("decimal(10,2)");
        builder.Property(x => x.Coefficient).HasColumnType("decimal(10,4)");
        builder.Property(x => x.TariffFactor).HasColumnType("decimal(10,4)");
        builder.Property(x => x.SourceDocument).HasMaxLength(500);
        builder.Property(x => x.Description).HasMaxLength(1000);
        builder.HasIndex(x => new { x.Year, x.RegionCode, x.Season, x.Scenario, x.SortOrder });
    }
}
