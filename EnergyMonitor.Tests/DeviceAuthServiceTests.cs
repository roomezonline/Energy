using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EnergyMonitor.Tests;

public class DeviceAuthServiceTests
{
    private static AppDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static DeviceAuthService Service(AppDbContext db, IngestionSecurityOptions options)
        => new(db, Options.Create(options), NullLogger<DeviceAuthService>.Instance);

    private static DeviceInfo Device(string id, string? keyHash = null, bool active = true) => new()
    {
        DeviceId = id,
        DisplayName = id,
        CenterId = Guid.NewGuid(),
        ApiKeyHash = keyHash,
        IsActive = active
    };

    [Fact]
    public async Task UnknownDevice_IsRejected_ByDefault()
    {
        using var db = NewDb();
        var svc = Service(db, new IngestionSecurityOptions());

        var result = await svc.AuthenticateAsync("ghost", "any");

        Assert.False(result.Allowed);
        Assert.Equal("unknown_device", result.ErrorCode);
    }

    [Fact]
    public async Task UnknownDevice_CanBeAllowedExplicitly()
    {
        using var db = NewDb();
        var svc = Service(db, new IngestionSecurityOptions { AllowUnknownDevices = true });

        var result = await svc.AuthenticateAsync("ghost", null);

        Assert.True(result.Allowed);
    }

    [Fact]
    public async Task ProvisionedDevice_RequiresMatchingKey()
    {
        var key = DeviceAuthService.GenerateKey();
        using var db = NewDb();
        db.Devices.Add(Device("meter-1", DeviceAuthService.HashKey(key)));
        await db.SaveChangesAsync();
        var svc = Service(db, new IngestionSecurityOptions());

        Assert.True((await svc.AuthenticateAsync("meter-1", key)).Allowed);
        Assert.Equal("invalid_api_key", (await svc.AuthenticateAsync("meter-1", key + "x")).ErrorCode);
        Assert.Equal("missing_api_key", (await svc.AuthenticateAsync("meter-1", null)).ErrorCode);
    }

    [Fact]
    public async Task DeviceWithoutKey_IsRejected_WhenAuthIsRequired()
    {
        using var db = NewDb();
        db.Devices.Add(Device("meter-2"));
        await db.SaveChangesAsync();
        var svc = Service(db, new IngestionSecurityOptions { RequireDeviceAuth = true });

        var result = await svc.AuthenticateAsync("meter-2", null);

        Assert.False(result.Allowed);
        Assert.Equal("device_not_provisioned", result.ErrorCode);
    }

    [Fact]
    public async Task DeviceWithoutKey_CanUseSharedSecret()
    {
        using var db = NewDb();
        db.Devices.Add(Device("meter-3"));
        await db.SaveChangesAsync();
        var svc = Service(db, new IngestionSecurityOptions
        {
            RequireDeviceAuth = true,
            SharedSecret = "rollout-secret"
        });

        Assert.True((await svc.AuthenticateAsync("meter-3", "rollout-secret")).Allowed);
        Assert.Equal("invalid_api_key", (await svc.AuthenticateAsync("meter-3", "wrong")).ErrorCode);
    }

    [Fact]
    public async Task InactiveDevice_IsRejected()
    {
        using var db = NewDb();
        db.Devices.Add(Device("meter-4", DeviceAuthService.HashKey("k"), active: false));
        await db.SaveChangesAsync();
        var svc = Service(db, new IngestionSecurityOptions { AllowInactiveDevices = false });

        var result = await svc.AuthenticateAsync("meter-4", "k");

        Assert.False(result.Allowed);
        Assert.Equal("device_inactive", result.ErrorCode);
    }

    [Fact]
    public void HashKey_IsDeterministic_AndKeyIsRandom()
    {
        Assert.Equal(DeviceAuthService.HashKey("abc"), DeviceAuthService.HashKey("abc"));
        Assert.NotEqual(DeviceAuthService.HashKey("abc"), DeviceAuthService.HashKey("abd"));
        Assert.NotEqual(DeviceAuthService.GenerateKey(), DeviceAuthService.GenerateKey());
    }
}
