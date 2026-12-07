using EnergyMonitor.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> opts) : base(opts) { }

    public DbSet<Center> Centers => Set<Center>();
    public DbSet<User> Users => Set<User>();
    public DbSet<AlarmLog> AlarmLogs => Set<AlarmLog>();
    public DbSet<EnergySnapshot> EnergySnapshots => Set<EnergySnapshot>();
    public DbSet<DeviceConfig> DeviceConfigs => Set<DeviceConfig>();
    public DbSet<DeviceInfo> Devices => Set<DeviceInfo>();
    public DbSet<FirmwareRelease> FirmwareReleases => Set<FirmwareRelease>();
    public DbSet<FirmwareUpdateJob> FirmwareUpdateJobs => Set<FirmwareUpdateJob>();
    public DbSet<BoardType> BoardTypes => Set<BoardType>();
    public DbSet<DeviceEnrollmentRequest> DeviceEnrollmentRequests => Set<DeviceEnrollmentRequest>();
    public DbSet<EnergyConsumption> EnergyConsumptions => Set<EnergyConsumption>();
    public DbSet<EnergyBackfillEpisode> EnergyBackfillEpisodes => Set<EnergyBackfillEpisode>();
    public DbSet<EnergyChainAnchor> EnergyChainAnchors => Set<EnergyChainAnchor>();
    public DbSet<EnergySnapshotRetentionRoot> EnergySnapshotRetentionRoots => Set<EnergySnapshotRetentionRoot>();
    public DbSet<EnergyLimit> EnergyLimits => Set<EnergyLimit>();
    public DbSet<NewsArticle> NewsArticles => Set<NewsArticle>();
    public DbSet<SliderImage> SliderImages => Set<SliderImage>();
    public DbSet<Tariff> Tariffs => Set<Tariff>();
    public DbSet<TariffRate> TariffRates => Set<TariffRate>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceDetail> InvoiceDetails => Set<InvoiceDetail>();
    public DbSet<Region> Regions => Set<Region>();
    public DbSet<Province> Provinces => Set<Province>();
    public DbSet<City> Cities => Set<City>();
    public DbSet<DeviceGroup> DeviceGroups => Set<DeviceGroup>();
    public DbSet<TieredRate> TieredRates => Set<TieredRate>();
    public DbSet<UserCenter> UserCenters => Set<UserCenter>();

    // New entities for Iran tariff system
    public DbSet<ConsumerType> ConsumerTypes => Set<ConsumerType>();
    public DbSet<YearlyBaseRate> YearlyBaseRates => Set<YearlyBaseRate>();
    public DbSet<ConsumerTypeYearlyConfig> ConsumerTypeYearlyConfigs => Set<ConsumerTypeYearlyConfig>();
    public DbSet<ConsumerTypeTieredRate> ConsumerTypeTieredRates => Set<ConsumerTypeTieredRate>();
    public DbSet<ResidentialTariffBand> ResidentialTariffBands => Set<ResidentialTariffBand>();
    public DbSet<TariffOverride> TariffOverrides => Set<TariffOverride>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        // One schema for every table. Historically the SQL login's default schema was not
        // dbo, so unqualified names landed in a second schema and name resolution depended
        // on the login. Pinning dbo here makes the model (and EnsureCreated on a fresh
        // database) independent of the login's default schema.
        model.HasDefaultSchema("dbo");

        model.Entity<Region>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Code).IsUnique();
        });
        model.Entity<Province>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Code).IsUnique();
            e.HasOne(x => x.Region).WithMany(x => x.Provinces).HasForeignKey(x => x.RegionId);
        });
        model.Entity<City>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Code).IsUnique();
            e.HasOne(x => x.Province).WithMany(x => x.Cities).HasForeignKey(x => x.ProvinceId);
        });
        model.Entity<DeviceGroup>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne(x => x.Center).WithMany(x => x.DeviceGroups).HasForeignKey(x => x.CenterId);
        });
        model.Entity<Center>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne(x => x.City).WithMany(x => x.Centers).HasForeignKey(x => x.CityId);
        });
        model.Entity<User>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Username).IsUnique();
            e.HasOne(x => x.Center).WithMany(x => x.Users).HasForeignKey(x => x.CenterId);
            e.HasOne(x => x.Region).WithMany().HasForeignKey(x => x.RegionId);
        });
        model.Entity<AlarmLog>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.HasOne(x => x.Center).WithMany().HasForeignKey(x => x.CenterId);
        });
        model.Entity<EnergySnapshot>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.HasIndex(x => new { x.DeviceId, x.Timestamp }).IsUnique();
            e.Property(x => x.PrevHash).HasMaxLength(64);
            e.Property(x => x.RecordHash).HasMaxLength(64);
        });
        model.Entity<EnergyConsumption>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            // One row per (device, interval). Legacy retries left duplicates in old
            // databases; Program.cs deletes them once and then enforces this index, so the
            // dashboard, reports and the invoice can never total the same interval twice.
            e.HasIndex(x => new { x.DeviceId, x.Timestamp }).IsUnique();
        });
        model.Entity<EnergyBackfillEpisode>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.DeviceId).HasMaxLength(100).IsRequired();
            e.Property(x => x.Source).HasMaxLength(16).IsRequired();
            e.Property(x => x.KWhA).HasPrecision(18, 4);
            e.Property(x => x.KWhB).HasPrecision(18, 4);
            e.Property(x => x.KWhC).HasPrecision(18, 4);
            // One recovered gap is one row; the pair (device, gap end) is unique because
            // ingestion only ever accepts a strictly newer timestamp for a device.
            e.HasIndex(x => new { x.DeviceId, x.ToUtc }).IsUnique();
            e.HasIndex(x => x.DetectedAtUtc);
        });
        model.Entity<EnergyChainAnchor>(e =>
        {
            // Explicit schema: this table must be readable regardless of the login's default
            // schema, because a missed read would silently report "no anchor" (weaker evidence).
            e.ToTable("EnergyChainAnchors", "dbo");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.DeviceId).HasMaxLength(100).IsRequired();
            e.Property(x => x.HeadHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Signature).HasMaxLength(64).IsRequired();
            e.Property(x => x.Note).HasMaxLength(400);
            e.HasIndex(x => new { x.DeviceId, x.CreatedAtUtc });
        });
        model.Entity<EnergySnapshotRetentionRoot>(e =>
        {
            e.ToTable("EnergySnapshotRetentionRoots", "dbo");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.DeviceId).HasMaxLength(100).IsRequired();
            e.Property(x => x.FirstRetainedPrevHash).HasMaxLength(64);
            e.Property(x => x.PrunedThroughHash).HasMaxLength(64);
            e.Property(x => x.Signature).HasMaxLength(64).IsRequired();
            e.Property(x => x.Note).HasMaxLength(400);
            e.HasIndex(x => new { x.DeviceId, x.CreatedAtUtc });
        });
        model.Entity<Invoice>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.HasOne(x => x.Center).WithMany().HasForeignKey(x => x.CenterId);
            e.HasOne(x => x.Tariff).WithMany().HasForeignKey(x => x.TariffId);
            e.HasMany(x => x.Details).WithOne(x => x.Invoice).HasForeignKey(x => x.InvoiceId);
        });
        model.Entity<InvoiceDetail>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
        });
        model.Entity<DeviceConfig>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.DeviceId).IsUnique();
        });
        model.Entity<DeviceInfo>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.DeviceId).IsUnique();
            e.Property(x => x.HardwareTag).HasMaxLength(32);

            // Calibration factors must not be truncated: decimal(18,2) would turn 1.0157
            // into 1.02 and every stored value would drift. Four decimals is the same
            // precision the firmware prints and the device stores.
            static void Factor(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<decimal> p)
                => p.HasColumnType("decimal(9,4)");

            Factor(e.Property(x => x.CalVA)); Factor(e.Property(x => x.CalIA));
            Factor(e.Property(x => x.CalPA)); Factor(e.Property(x => x.CalPfA));
            Factor(e.Property(x => x.CalEA)); Factor(e.Property(x => x.CalOA));
            Factor(e.Property(x => x.CalVB)); Factor(e.Property(x => x.CalIB));
            Factor(e.Property(x => x.CalPB)); Factor(e.Property(x => x.CalPfB));
            Factor(e.Property(x => x.CalEB)); Factor(e.Property(x => x.CalOB));
            Factor(e.Property(x => x.CalVC)); Factor(e.Property(x => x.CalIC));
            Factor(e.Property(x => x.CalPC)); Factor(e.Property(x => x.CalPfC));
            Factor(e.Property(x => x.CalEC)); Factor(e.Property(x => x.CalOC));

            e.HasOne<Center>().WithMany().HasForeignKey(x => x.CenterId);
            e.HasOne(x => x.DeviceGroup).WithMany(x => x.Devices).HasForeignKey(x => x.DeviceGroupId);
            e.HasOne<BoardType>().WithMany().HasForeignKey(x => x.BoardTypeId);
        });
        model.Entity<DeviceEnrollmentRequest>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.DeviceId).IsUnique();
        });
        model.Entity<BoardType>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Code).HasMaxLength(60).IsRequired();
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.HardwareTag).HasMaxLength(32).IsRequired();
            e.Property(x => x.VersionFile).HasMaxLength(64).IsRequired();
            e.Property(x => x.StableBin).HasMaxLength(128).IsRequired();
            e.Property(x => x.Notes).HasMaxLength(500);
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.HasIndex(x => x.Code).IsUnique();
            e.HasIndex(x => x.HardwareTag).IsUnique();
        });
        model.Entity<FirmwareRelease>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Model).HasMaxLength(60);
            e.Property(x => x.Version).HasMaxLength(32);
            e.Property(x => x.FileName).HasMaxLength(200);
            e.Property(x => x.FilePath).HasMaxLength(400);
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.HasIndex(x => new { x.Model, x.Version }).IsUnique();
            // Bind the relationship through the navigation property. Using
            // HasOne<BoardType>() here left FirmwareRelease.BoardType unpaired, so EF
            // convention created a second relationship with a shadow FK (BoardTypeId1)
            // and every query failed with "Invalid column name 'BoardTypeId1'".
            e.HasOne(x => x.BoardType).WithMany().HasForeignKey(x => x.BoardTypeId);
        });
        model.Entity<FirmwareUpdateJob>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.DeviceId).HasMaxLength(100);
            e.Property(x => x.FromVersion).HasMaxLength(32);
            e.Property(x => x.TargetVersion).HasMaxLength(32);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Error).HasMaxLength(500);
            e.Property(x => x.Message).HasMaxLength(200);
            e.HasIndex(x => new { x.DeviceId, x.Status });
            e.HasIndex(x => x.CreatedAt);
        });
        model.Entity<EnergyLimit>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne(x => x.Center).WithMany().HasForeignKey(x => x.CenterId);
        });
        model.Entity<NewsArticle>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.SortOrder);
        });
        model.Entity<SliderImage>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.SortOrder);
        });
        model.Entity<Tariff>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.RateDerivationMode).HasConversion<string>().HasMaxLength(20);
        });
        model.Entity<TariffRate>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne(x => x.Tariff).WithMany(x => x.Rates).HasForeignKey(x => x.TariffId);
        });
        model.Entity<UserCenter>(e =>
        {
            e.HasKey(x => new { x.UserId, x.CenterId });
            // This legacy context has its own User/Center types. The Domain User now links to
            // the role graph (Role -> RolePermission), which this context does not map, so
            // leaving the navigations in would drag those tables into the model and break it.
            // Only the two keys are ever read here.
            e.Ignore(x => x.User);
            e.Ignore(x => x.Center);
        });

        // New entity configurations (minimal — keep in sync with Infrastructure configs)
        model.Entity<ConsumerType>(e =>
        {
            e.HasKey(x => x.Code);
            // Must match the dependent FK column (nvarchar(20)) and the DDL in Program.cs.
            // Without this, EF makes the principal key nvarchar(450) and a clean-database
            // EnsureCreated fails on the foreign key ("not the same length or scale").
            e.Property(x => x.Code).HasMaxLength(20).IsRequired();
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Category).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.BillingModel).HasConversion<string>().HasMaxLength(20);
        });
        model.Entity<YearlyBaseRate>(e =>
        {
            e.HasKey(x => x.Year);
            e.Property(x => x.BaseRatePerKwh).HasColumnType("decimal(14,2)").IsRequired();
        });
        model.Entity<ConsumerTypeYearlyConfig>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.ConsumerTypeCode).HasMaxLength(20).IsRequired();
            e.Property(x => x.Year).IsRequired();
            e.HasOne(x => x.ConsumerType).WithMany(x => x.YearlyConfigs).HasForeignKey(x => x.ConsumerTypeCode);
            e.HasMany(x => x.TieredRates).WithOne(x => x.ConsumerTypeYearlyConfig).HasForeignKey(x => x.ConsumerTypeYearlyConfigId);
            e.HasIndex(x => new { x.ConsumerTypeCode, x.Year });
        });
        model.Entity<ConsumerTypeTieredRate>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ConsumerTypeYearlyConfigId, x.SortOrder });
        });
        model.Entity<ResidentialTariffBand>(e =>
        {
            // Pin the schema: the login's default schema is not dbo on production, and the
            // schema-upgrade seed creates dbo.ResidentialTariffBands. Without this an
            // unqualified table name could resolve to a second, empty table.
            e.ToTable("ResidentialTariffBands", "dbo");
            e.HasKey(x => x.Id);
            e.Property(x => x.RegionCode).HasMaxLength(10).IsRequired();
            e.Property(x => x.Season).HasMaxLength(10).IsRequired();
            e.Property(x => x.Scenario).HasMaxLength(20).IsRequired();
            e.Property(x => x.PatternFromKWh).HasColumnType("decimal(10,2)");
            e.Property(x => x.PatternToKWh).HasColumnType("decimal(10,2)");
            e.Property(x => x.BandFromKWh).HasColumnType("decimal(10,2)");
            e.Property(x => x.BandToKWh).HasColumnType("decimal(10,2)");
            e.Property(x => x.Coefficient).HasColumnType("decimal(10,4)");
            e.Property(x => x.TariffFactor).HasColumnType("decimal(10,4)");
            e.Property(x => x.SourceDocument).HasMaxLength(500);
            e.Property(x => x.Description).HasMaxLength(1000);
            e.HasIndex(x => new { x.Year, x.RegionCode, x.Season, x.Scenario, x.SortOrder });
        });
        model.Entity<TariffOverride>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.FieldName).HasMaxLength(100);
        });

        // Default precision for all decimal properties not explicitly configured
        foreach (var entity in model.Model.GetEntityTypes())
        {
            foreach (var prop in entity.GetProperties())
            {
                if ((prop.ClrType == typeof(decimal) || prop.ClrType == typeof(decimal?))
                    && prop.GetPrecision() is null && prop.GetColumnType() is null)
                {
                    prop.SetPrecision(18);
                    prop.SetScale(4);
                }
            }
        }
    }
}
