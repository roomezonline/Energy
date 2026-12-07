using EnergyMonitor.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EnergyMonitor.Infrastructure.Data.Configurations;

public class BoardTypeConfiguration : IEntityTypeConfiguration<BoardType>
{
    public void Configure(EntityTypeBuilder<BoardType> builder)
    {
        builder.ToTable("BoardTypes");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(60).IsRequired();
        builder.Property(x => x.Name).HasMaxLength(120).IsRequired();
        builder.Property(x => x.HardwareTag).HasMaxLength(32).IsRequired();
        builder.Property(x => x.VersionFile).HasMaxLength(64).IsRequired();
        builder.Property(x => x.StableBin).HasMaxLength(128).IsRequired();
        builder.Property(x => x.Notes).HasMaxLength(500);
        builder.Property(x => x.CreatedBy).HasMaxLength(256);
        builder.HasIndex(x => x.Code).IsUnique();
        builder.HasIndex(x => x.HardwareTag).IsUnique();
    }
}
