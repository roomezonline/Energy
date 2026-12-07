using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Controllers.V2;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Enums;
using EnergyMonitor.Domain.Interfaces;
using EnergyMonitor.Domain.Security;
using NewDbContext = EnergyMonitor.Infrastructure.Data.AppDbContext;
using LegacyDbContext = EnergyMonitor.Data.AppDbContext;
using LegacyDevice = EnergyMonitor.Data.DeviceInfo;
using LegacyAlarm = EnergyMonitor.Data.AlarmLog;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Tests;

/// <summary>
/// Cross-centre isolation. The whole point of the per-centre panels is that a centre user
/// can never see or touch another centre's data even if it guesses an id, so these tests
/// pin the negative case (403 / empty list) rather than the happy path.
/// </summary>
public class CenterIsolationTests
{
    private static readonly Guid CenterA = Guid.NewGuid();
    private static readonly Guid CenterB = Guid.NewGuid();

    // ---------------------------------------------------------------- helpers

    private static NewDbContext NewDb()
        => new(new DbContextOptionsBuilder<NewDbContext>()
            .UseInMemoryDatabase("isolation-" + Guid.NewGuid())
            .Options);

    private sealed class StubUser : ICurrentUserService
    {
        public Guid? UserId { get; init; }
        public string Username { get; init; } = "tester";
        public string RoleCode { get; init; } = "Admin";
        public UserRole Role { get; init; } = UserRole.Admin;
        public Guid? CenterId { get; init; }
        public List<Guid> CenterIds { get; init; } = new();
        public Guid? RegionId { get; init; }
        public bool IsSuperAdmin { get; init; }
        public bool HasPermission(string permission) => true;
        public bool IsInRole(UserRole role) => Role == role;
        public bool IsInAnyRole(params UserRole[] roles) => roles.Contains(Role);
        public bool CanAccessCenter(Guid centerId) => IsSuperAdmin || CenterId == centerId;
    }

    private sealed class FakeDevices : IDeviceRepository
    {
        public List<Device> Items { get; } = new();
        public Device? Removed { get; private set; }

        public Task<Device?> GetByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(Items.FirstOrDefault(d => d.Id == id));
        public Task<List<Device>> GetAllAsync(CancellationToken ct = default)
            => Task.FromResult(Items.ToList());
        public Task<List<Device>> FindAsync(System.Linq.Expressions.Expression<Func<Device, bool>> predicate, CancellationToken ct = default)
            => Task.FromResult(Items.AsQueryable().Where(predicate).ToList());
        public Task<Device?> FirstOrDefaultAsync(System.Linq.Expressions.Expression<Func<Device, bool>> predicate, CancellationToken ct = default)
            => Task.FromResult(Items.AsQueryable().FirstOrDefault(predicate));
        public Task<bool> AnyAsync(System.Linq.Expressions.Expression<Func<Device, bool>> predicate, CancellationToken ct = default)
            => Task.FromResult(Items.AsQueryable().Any(predicate));
        public Task<int> CountAsync(System.Linq.Expressions.Expression<Func<Device, bool>> predicate, CancellationToken ct = default)
            => Task.FromResult(Items.AsQueryable().Count(predicate));
        public void Add(Device entity) => Items.Add(entity);
        public void AddRange(IEnumerable<Device> entities) => Items.AddRange(entities);
        public void Update(Device entity) { }
        public void Remove(Device entity) { Removed = entity; Items.Remove(entity); }
        public void RemoveRange(IEnumerable<Device> entities) { foreach (var e in entities.ToList()) Remove(e); }
        public Task<int> SaveChangesAsync(CancellationToken ct = default) => Task.FromResult(0);

        public Task<Device?> GetByDeviceIdAsync(string deviceId, CancellationToken ct = default)
            => Task.FromResult(Items.FirstOrDefault(d => d.DeviceId == deviceId));
        public Task<List<Device>> GetByCenterAsync(Guid centerId, CancellationToken ct = default)
            => Task.FromResult(Items.Where(d => d.CenterId == centerId).ToList());
    }

    private sealed class FakeCenters : ICenterRepository
    {
        public List<Center> Items { get; } = new();
        public Task<Center?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Items.FirstOrDefault(c => c.Id == id));
        public Task<List<Center>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(Items.ToList());
        public Task<List<Center>> FindAsync(System.Linq.Expressions.Expression<Func<Center, bool>> predicate, CancellationToken ct = default)
            => Task.FromResult(Items.AsQueryable().Where(predicate).ToList());
        public Task<Center?> FirstOrDefaultAsync(System.Linq.Expressions.Expression<Func<Center, bool>> predicate, CancellationToken ct = default)
            => Task.FromResult(Items.AsQueryable().FirstOrDefault(predicate));
        public Task<bool> AnyAsync(System.Linq.Expressions.Expression<Func<Center, bool>> predicate, CancellationToken ct = default)
            => Task.FromResult(Items.AsQueryable().Any(predicate));
        public Task<int> CountAsync(System.Linq.Expressions.Expression<Func<Center, bool>> predicate, CancellationToken ct = default)
            => Task.FromResult(Items.AsQueryable().Count(predicate));
        public void Add(Center entity) => Items.Add(entity);
        public void AddRange(IEnumerable<Center> entities) => Items.AddRange(entities);
        public void Update(Center entity) { }
        public void Remove(Center entity) => Items.Remove(entity);
        public void RemoveRange(IEnumerable<Center> entities) { foreach (var e in entities.ToList()) Remove(e); }
        public Task<int> SaveChangesAsync(CancellationToken ct = default) => Task.FromResult(0);
        public Task<Center?> GetByCodeAsync(string code, CancellationToken ct = default) => Task.FromResult(Items.FirstOrDefault(c => c.Code == code));
        public Task<List<Center>> GetActiveCentersAsync(CancellationToken ct = default) => Task.FromResult(Items.Where(c => c.IsActive).ToList());
    }

    private sealed class FakeUow : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken ct = default) => Task.FromResult(0);
        public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task CommitTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RollbackTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static Device NewDevice(Guid centerId, string deviceId)
        => new() { DeviceId = deviceId, DisplayName = deviceId, CenterId = centerId };

    // ------------------------------------------------- centre access service

    [Fact]
    public async Task AllowedCenterIds_ForCenterUser_IsOnlyItsOwnCenter()
    {
        await using var db = NewDb();
        var user = new StubUser { CenterId = CenterA };
        var access = new CenterAccess(db, user);

        var allowed = await access.AllowedCenterIdsAsync();

        Assert.NotNull(allowed);
        Assert.Equal(new[] { CenterA }, allowed!);
    }

    [Fact]
    public async Task AllowedCenterIds_ForSuperAdmin_IsNullMeaningEverything()
    {
        await using var db = NewDb();
        var access = new CenterAccess(db, new StubUser { IsSuperAdmin = true, RoleCode = "SuperAdmin" });

        Assert.Null(await access.AllowedCenterIdsAsync());
        Assert.True(await access.CanAccessCenterAsync(CenterB));
    }

    [Fact]
    public async Task DeviceAccess_OtherCentresDevice_IsDenied()
    {
        await using var db = NewDb();
        db.Devices.AddRange(NewDevice(CenterA, "A-1"), NewDevice(CenterB, "B-1"));
        await db.SaveChangesAsync();

        var access = new CenterAccess(db, new StubUser { CenterId = CenterA });

        Assert.True(await access.CanAccessDeviceAsync("A-1"));
        Assert.False(await access.CanAccessDeviceAsync("B-1"));
        Assert.False(await access.CanAccessDeviceAsync("does-not-exist"));
    }

    // ------------------------------------------------------ devices endpoint

    /// <summary>
    /// A real <see cref="DeviceAuthService"/> over a throwaway in-memory context. The
    /// isolation tests never call key endpoints; the dependency only has to exist.
    /// </summary>
    private static DeviceAuthService NewAuthService()
    {
        var options = new DbContextOptionsBuilder<LegacyDbContext>()
            .UseInMemoryDatabase("auth-" + Guid.NewGuid())
            .Options;
        return new DeviceAuthService(
            new LegacyDbContext(options),
            Microsoft.Extensions.Options.Options.Create(new IngestionSecurityOptions
            {
                AutoProvisionKeys = true,
                EnrollmentSecret = new string('k', 40)
            }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceAuthService>.Instance);
    }

    private static (DevicesController controller, FakeDevices devices) NewDevicesController(
        ICurrentUserService user, NewDbContext db)
    {
        var devices = new FakeDevices();
        devices.Items.AddRange(new[] { NewDevice(CenterA, "A-1"), NewDevice(CenterB, "B-1") });
        var controller = new DevicesController(devices, new FakeCenters(), new FakeUow(), user,
            new CenterAccess(db, user), NewAuthService(), db);
        return (controller, devices);
    }

    [Fact]
    public async Task DevicesList_NeverContainsAnotherCentresDevice()
    {
        await using var db = NewDb();
        var (controller, _) = NewDevicesController(new StubUser { CenterId = CenterA }, db);

        var result = await controller.GetAll(CancellationToken.None) as OkObjectResult;
        Assert.NotNull(result);

        var json = System.Text.Json.JsonSerializer.Serialize(result!.Value);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var ids = doc.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("DeviceId").GetString())
            .ToList();

        Assert.Equal(new[] { "A-1" }, ids);
    }

    [Fact]
    public async Task DeviceById_FromAnotherCentre_IsForbidden()
    {
        await using var db = NewDb();
        var (controller, devices) = NewDevicesController(new StubUser { CenterId = CenterA }, db);
        var foreign = devices.Items.Single(d => d.DeviceId == "B-1");

        var result = await controller.Get(foreign.Id, CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task DeviceDelete_FromAnotherCentre_IsForbiddenAndLeavesTheDevice()
    {
        await using var db = NewDb();
        var (controller, devices) = NewDevicesController(new StubUser { CenterId = CenterA }, db);
        var foreign = devices.Items.Single(d => d.DeviceId == "B-1");

        var result = await controller.Delete(foreign.Id, CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
        Assert.Contains(devices.Items, d => d.DeviceId == "B-1");
    }

    // ------------------------------------------- legacy api/devices endpoint

    private sealed class StubSnapshotReader : IEnergySnapshotReader
    {
        public Task<IReadOnlyList<EnergySnapshotRowDto>> GetRangeAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<EnergySnapshotRowDto>>(Array.Empty<EnergySnapshotRowDto>());

        public async IAsyncEnumerable<EnergySnapshotRowDto> StreamRangeAsync(string deviceId, DateTime fromUtc, DateTime toUtc,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<IReadOnlyList<SnapshotHourCount>> GetHourlySnapshotCountsAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SnapshotHourCount>>(Array.Empty<SnapshotHourCount>());

        public Task<IReadOnlyList<RecoveredPeriod>> GetRecoveredPeriodsAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RecoveredPeriod>>(Array.Empty<RecoveredPeriod>());

        public Task<ConsumptionTotals> GetDedupedTotalsAsync(IReadOnlyCollection<string> deviceIds, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
            => Task.FromResult(new ConsumptionTotals());

        public Task<IReadOnlyList<PowerSampleRowDto>> GetPowerSamplesAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PowerSampleRowDto>>(Array.Empty<PowerSampleRowDto>());

        public async IAsyncEnumerable<PowerSampleRowDto> StreamPowerSamplesAsync(string deviceId, DateTime fromUtc, DateTime toUtc,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<WeightedPfSums?> GetWeightedPfAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
            => Task.FromResult<WeightedPfSums?>(null);
    }

    private static (EnergyMonitor.Controllers.DevicesController controller, LegacyDbContext db)
        NewLegacyDevicesController(ICurrentUserService user, NewDbContext accessDb)
    {
        var options = new DbContextOptionsBuilder<LegacyDbContext>()
            .UseInMemoryDatabase("legacy-isolation-" + Guid.NewGuid())
            .Options;
        var db = new LegacyDbContext(options);
        db.Devices.AddRange(
            new LegacyDevice { DeviceId = "L-A-1", DisplayName = "L-A-1", CenterId = CenterA },
            new LegacyDevice { DeviceId = "L-B-1", DisplayName = "L-B-1", CenterId = CenterB });
        db.SaveChanges();

        var controller = new EnergyMonitor.Controllers.DevicesController(
            db,
            new StubSnapshotReader(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EnergyMonitor.Controllers.DevicesController>.Instance,
            new CenterAccess(accessDb, user),
            NewAuthService());
        return (controller, db);
    }

    [Fact]
    public async Task LegacyDevicesList_NeverContainsAnotherCentresDevice()
    {
        await using var accessDb = NewDb();
        var user = new StubUser { CenterId = CenterA };
        var (controller, db) = NewLegacyDevicesController(user, accessDb);
        await using var _ = db;

        var result = await controller.GetAll(CancellationToken.None) as OkObjectResult;
        Assert.NotNull(result);

        var json = System.Text.Json.JsonSerializer.Serialize(result!.Value);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var ids = doc.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("DeviceId").GetString())
            .ToList();

        Assert.Equal(new[] { "L-A-1" }, ids);
    }

    [Fact]
    public async Task LegacyDeviceById_FromAnotherCentre_IsForbidden()
    {
        await using var accessDb = NewDb();
        var user = new StubUser { CenterId = CenterA };
        var (controller, db) = NewLegacyDevicesController(user, accessDb);
        await using var _ = db;
        var foreign = db.Devices.Single(d => d.DeviceId == "L-B-1");

        var result = await controller.GetById(foreign.Id, CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task LegacyDeviceDelete_FromAnotherCentre_IsForbiddenAndLeavesTheDevice()
    {
        await using var accessDb = NewDb();
        var user = new StubUser { CenterId = CenterA };
        var (controller, db) = NewLegacyDevicesController(user, accessDb);
        await using var _ = db;
        var foreign = db.Devices.Single(d => d.DeviceId == "L-B-1");

        var result = await controller.Delete(foreign.Id, CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
        Assert.Contains(db.Devices, d => d.DeviceId == "L-B-1");
    }

    [Fact]
    public async Task LegacyDeviceCreate_ForAnotherCentre_IsForbidden()
    {
        await using var accessDb = NewDb();
        var user = new StubUser { CenterId = CenterA };
        var (controller, db) = NewLegacyDevicesController(user, accessDb);
        await using var _ = db;

        var dto = new EnergyMonitor.Controllers.DeviceCreateDto
        {
            DeviceId = "L-B-2",
            DisplayName = "L-B-2",
            CenterId = CenterB
        };

        var result = await controller.Create(dto, CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
        Assert.DoesNotContain(db.Devices, d => d.DeviceId == "L-B-2");
    }

    // ------------------------------------------- legacy api/alarms endpoint

    private static (EnergyMonitor.Controllers.AlarmsController controller, LegacyDbContext db)
        NewLegacyAlarmsController(ICurrentUserService user, NewDbContext accessDb)
    {
        var options = new DbContextOptionsBuilder<LegacyDbContext>()
            .UseInMemoryDatabase("legacy-alarms-" + Guid.NewGuid())
            .Options;
        var db = new LegacyDbContext(options);
        db.AlarmLogs.AddRange(
            new LegacyAlarm { CenterId = CenterA, Title = "A", Message = "A", Severity = "Info" },
            new LegacyAlarm { CenterId = CenterB, Title = "B", Message = "B", Severity = "Info" });
        db.SaveChanges();

        return (new EnergyMonitor.Controllers.AlarmsController(db, new CenterAccess(accessDb, user)), db);
    }

    [Fact]
    public async Task LegacyAlarms_OnlyOwnCentresAlarmsAreReturned()
    {
        await using var accessDb = NewDb();
        var (controller, db) = NewLegacyAlarmsController(new StubUser { CenterId = CenterA }, accessDb);
        await using var _ = db;

        var result = await controller.GetAll(null, null, null, CancellationToken.None) as OkObjectResult;
        Assert.NotNull(result);

        var json = System.Text.Json.JsonSerializer.Serialize(result!.Value);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var titles = doc.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("Title").GetString())
            .ToList();

        Assert.Equal(new[] { "A" }, titles);
    }

    [Fact]
    public async Task LegacyAlarmResolve_ForAnotherCentre_IsForbidden()
    {
        await using var accessDb = NewDb();
        var (controller, db) = NewLegacyAlarmsController(new StubUser { CenterId = CenterA }, accessDb);
        await using var _ = db;
        var foreign = db.AlarmLogs.Single(a => a.CenterId == CenterB);

        var result = await controller.Resolve(foreign.Id, CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
        Assert.False(db.AlarmLogs.Single(a => a.CenterId == CenterB).IsResolved);
    }

    // ------------------------------------------------------ role permissions

    [Fact]
    public async Task RolePermissions_AreReadFromTheDatabase()
    {
        await using var db = NewDb();
        var code = "Auditor" + Guid.NewGuid().ToString("N")[..6];
        var role = new Role { Code = code, Name = "Auditor", Rank = 20 };
        role.Permissions.Add(new RolePermission { RoleId = role.Id, Permission = PermissionCodes.ReportView });
        role.Permissions.Add(new RolePermission { RoleId = role.Id, Permission = PermissionCodes.AlarmView });
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        var provider = new RolePermissionProvider(db);
        var perms = provider.GetPermissions(code);

        Assert.Equal(
            new[] { PermissionCodes.AlarmView, PermissionCodes.ReportView },
            perms.OrderBy(p => p).ToArray());
    }

    [Fact]
    public async Task SuperAdminRole_AlwaysHasEveryPermission_EvenWithoutRows()
    {
        await using var db = NewDb();
        var provider = new RolePermissionProvider(db);

        var perms = provider.GetPermissions("SuperAdmin");

        Assert.Equal(PermissionCatalog.AllCodes.Length, perms.Count);
    }

    [Fact]
    public async Task UnknownRole_GetsNoPermission()
    {
        await using var db = NewDb();
        var provider = new RolePermissionProvider(db);

        Assert.Empty(provider.GetPermissions("NoSuchRole-" + Guid.NewGuid().ToString("N")[..6]));
        Assert.Empty(provider.GetPermissions(null));
        Assert.Empty(provider.GetPermissions(""));
    }
}
