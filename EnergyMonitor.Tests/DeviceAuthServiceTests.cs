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

    // ---- zero-touch enrolment + SuperAdmin approval ---------------------------

    private static IngestionSecurityOptions EnrollmentOptions() => new()
    {
        RequireDeviceAuth = true,
        AutoProvisionKeys = true,
        AutoProvisionUntilUtc = DateTime.UtcNow.AddDays(30),
        EnrollmentSecret = new string('s', 40)
    };

    [Fact]
    public async Task Enrolment_FirstContactIssuesPendingKey_ButNothingIsTrustedYet()
    {
        using var db = NewDb();
        db.Devices.Add(Device("meter-e1"));
        await db.SaveChangesAsync();
        var svc = Service(db, EnrollmentOptions());

        var first = await svc.AuthenticateAsync("meter-e1", null, "aa:bb:cc:dd:ee:01", null);

        Assert.True(first.Allowed);
        Assert.NotNull(first.IssuedApiKey);
        Assert.True(first.AwaitingApproval);

        var device = await db.Devices.SingleAsync(d => d.DeviceId == "meter-e1");
        Assert.Equal(DeviceAuthService.HashKey(first.IssuedApiKey!), device.ApiKeyHash);
        Assert.Null(device.ApiKeyApprovedAt);              // pending
        Assert.NotNull(device.ApiKeyIssuedAt);

        var request = await db.DeviceEnrollmentRequests.SingleAsync(r => r.DeviceId == "meter-e1");
        Assert.Equal(EnrollmentStatus.Pending, request.Status);
        Assert.Equal("AA:BB:CC:DD:EE:01", request.MacAddress);
    }

    [Fact]
    public async Task PendingKey_CanTalk_ButIsNeverFullyTrusted()
    {
        using var db = NewDb();
        db.Devices.Add(Device("meter-e2"));
        await db.SaveChangesAsync();
        var svc = Service(db, EnrollmentOptions());

        var issued = (await svc.AuthenticateAsync("meter-e2", null, "aa:bb:cc:dd:ee:02", null)).IssuedApiKey;

        var pending = await svc.AuthenticateAsync("meter-e2", issued);
        Assert.True(pending.Allowed);
        Assert.True(pending.AwaitingApproval);

        // Approval flips the same key to full trust.
        var device = await db.Devices.SingleAsync(d => d.DeviceId == "meter-e2");
        device.ApiKeyApprovedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var approved = await svc.AuthenticateAsync("meter-e2", issued);
        Assert.True(approved.Allowed);
        Assert.False(approved.AwaitingApproval);

        // ...and only the matching key is accepted.
        Assert.Equal("invalid_api_key", (await svc.AuthenticateAsync("meter-e2", issued + "x")).ErrorCode);
        Assert.Equal("missing_api_key", (await svc.AuthenticateAsync("meter-e2", null)).ErrorCode);
    }

    [Fact]
    public async Task RejectedEnrolment_IsRefused_AndDoesNotFallBack()
    {
        using var db = NewDb();
        db.Devices.Add(Device("meter-e3"));
        await db.SaveChangesAsync();
        var svc = Service(db, EnrollmentOptions());

        var issued = (await svc.AuthenticateAsync("meter-e3", null, "aa:bb:cc:dd:ee:03", null)).IssuedApiKey;

        var device = await db.Devices.SingleAsync(d => d.DeviceId == "meter-e3");
        device.ApiKeyHash = null;                 // what the reject endpoint does
        device.ApiKeyApprovedAt = null;
        var request = await db.DeviceEnrollmentRequests.SingleAsync(r => r.DeviceId == "meter-e3");
        request.Status = EnrollmentStatus.Rejected;
        await db.SaveChangesAsync();

        Assert.Equal("enrollment_rejected",
            (await svc.AuthenticateAsync("meter-e3", issued, "aa:bb:cc:dd:ee:03", null)).ErrorCode);
        Assert.Equal("enrollment_rejected",
            (await svc.AuthenticateAsync("meter-e3", null, "aa:bb:cc:dd:ee:03", null)).ErrorCode);
    }

    [Fact]
    public async Task LegacyKeyless_IsOnlyForDevicesThatNeverHeldAKey()
    {
        using var db = NewDb();
        db.Devices.Add(Device("meter-e4"));
        db.Devices.Add(new DeviceInfo
        {
            DeviceId = "meter-e5",
            DisplayName = "meter-e5",
            CenterId = Guid.NewGuid(),
            ApiKeyIssuedAt = DateTime.UtcNow.AddDays(-1)   // was provisioned once
        });
        await db.SaveChangesAsync();
        var svc = Service(db, EnrollmentOptions());

        var legacy = await svc.AuthenticateAsync("meter-e4", null);
        Assert.True(legacy.Allowed);
        Assert.True(legacy.LegacyKeyless);

        Assert.Equal("enrollment_required", (await svc.AuthenticateAsync("meter-e5", null)).ErrorCode);
    }

    [Fact]
    public async Task DerivedKey_IsStable_SoAFactoryResetDeviceCanRecover()
    {
        using var db = NewDb();
        db.Devices.Add(Device("meter-e6"));
        await db.SaveChangesAsync();
        var svc = Service(db, EnrollmentOptions());

        var issued = (await svc.AuthenticateAsync("meter-e6", null, "aa:bb:cc:dd:ee:06", null)).IssuedApiKey;

        Assert.Equal(issued, svc.DeriveDeviceKey("meter-e6"));
    }

    // ---- same device id moved to new hardware --------------------------------

    [Fact]
    public async Task ReplacedHardware_NeedsAnAdminRefresh_ThenTheMacIsRebound()
    {
        using var db = NewDb();
        var approvedKey = "old-board-key";
        var d = Device("meter-r1", DeviceAuthService.HashKey(approvedKey));
        d.MacAddress = "D4:8A:FC:C7:76:C0";                  // the old board
        d.ApiKeyIssuedAt = DateTime.UtcNow.AddDays(-30);
        d.ApiKeyApprovedAt = DateTime.UtcNow.AddDays(-30);
        db.Devices.Add(d);
        await db.SaveChangesAsync();
        var svc = Service(db, EnrollmentOptions());

        // A new board reuses the device id: different MAC and it does not hold the old key.
        // Without a human decision this must stay denied — the MAC contradicts the record.
        var denied = await svc.AuthenticateAsync("meter-r1", "wrong-key", "68:25:DD:47:68:04", null);
        Assert.False(denied.Allowed);
        Assert.Equal("invalid_api_key", denied.ErrorCode);

        // ...but the panel must be able to see WHICH hardware is asking.
        var request = await db.DeviceEnrollmentRequests.SingleAsync(r => r.DeviceId == "meter-r1");
        Assert.True(request.MacMismatch);
        Assert.Equal("68:25:DD:47:68:04", request.LastMacSeen);

        // The admin presses "push key" in the panel. That decision is the human check and
        // must take effect on the very next publish, not after the 2-minute throttle.
        var device = await db.Devices.SingleAsync(x => x.DeviceId == "meter-r1");
        device.ApiKeyRefreshAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var recovered = await svc.AuthenticateAsync("meter-r1", "wrong-key", "68:25:DD:47:68:04", null);
        Assert.True(recovered.Allowed);
        Assert.Equal(svc.DeriveDeviceKey("meter-r1"), recovered.IssuedApiKey);

        // The binding follows the hardware that proved it holds the key.
        device = await db.Devices.SingleAsync(x => x.DeviceId == "meter-r1");
        Assert.Equal("68:25:DD:47:68:04", device.MacAddress);

        // And the meter keeps working with the key it was handed.
        Assert.True((await svc.AuthenticateAsync("meter-r1", recovered.IssuedApiKey, "68:25:DD:47:68:04", null)).Allowed);
    }
}
