using System.Net.Http.Json;
using EnergyMonitor.Domain.Security;
using Microsoft.JSInterop;

namespace EnergyMonitor.Client.Services;

/// <summary>
/// The "where am I working" context: which centre and which meter the operator is
/// currently looking at. It is shared by every page (via the context bar in the
/// layout), mirrored into localStorage so a refresh keeps the same device, and
/// deliberately reuses the keys the monitoring page already wrote, so old sessions
/// keep working after the upgrade.
/// </summary>
public sealed class WorkspaceService
{
    public const string CenterStorageKey = "dashboard_centerId";
    public const string DeviceStorageKey = "dashboard_deviceId";

    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    private readonly HttpClient _http;
    private readonly IJSRuntime _js;
    private readonly AuthService _auth;

    private List<WorkspaceCenter> _centers = new();
    private List<WorkspaceDevice> _devices = new();
    private DateTime _loadedAt;
    private Task? _load;
    private string? _loadedFor;

    public event Action? Changed;

    public WorkspaceService(HttpClient http, IJSRuntime js, AuthService auth)
    {
        _http = http;
        _js = js;
        _auth = auth;
    }

    public IReadOnlyList<WorkspaceCenter> Centers => _centers;
    public IReadOnlyList<WorkspaceDevice> Devices => _devices;

    /// <summary>Null means "all centres" (only meaningful for a SuperAdmin).</summary>
    public Guid? CenterId { get; private set; }

    /// <summary>Meter number (<c>AYSAD-001</c>) of the selected device, if any.</summary>
    public string? DeviceId { get; private set; }

    public WorkspaceCenter? Center
        => CenterId is Guid id ? _centers.FirstOrDefault(c => c.Id == id) : null;

    public WorkspaceDevice? Device
        => DeviceId is null
            ? null
            : _devices.FirstOrDefault(d => string.Equals(d.DeviceId, DeviceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Devices that belong to the selected centre (all devices when none is selected).</summary>
    public IReadOnlyList<WorkspaceDevice> DevicesInScope
        => CenterId is Guid id ? _devices.Where(d => d.CenterId == id).ToList() : _devices;

    /// <summary>
    /// Loads centres/devices once per session (or after <paramref name="force"/>), and
    /// restores the last selected device. Failures keep the previous snapshot: a context
    /// bar must never take a page down.
    /// </summary>
    public async Task EnsureLoadedAsync(bool force = false)
    {
        if (!_auth.IsLoggedIn) return;

        var user = _auth.CurrentUser?.Username;
        if (!string.Equals(user, _loadedFor, StringComparison.Ordinal))
        {
            force = true;
            _loadedFor = user;
        }

        if (!force && _loadedAt != default && DateTime.UtcNow - _loadedAt < MaxAge) return;

        if (_load is { IsCompleted: false })
        {
            await _load;
            return;
        }

        _load = LoadCoreAsync();
        try { await _load; }
        finally { _load = null; }
    }

    public Task RefreshAsync() => EnsureLoadedAsync(force: true);

    private async Task LoadCoreAsync()
    {
        try
        {
            var centers = await _http.GetFromJsonAsync<List<WorkspaceCenter>>("api/v2/centers");
            _centers = centers ?? new();

            if (_auth.HasPermission(PermissionCodes.DeviceView))
            {
                var devices = await _http.GetFromJsonAsync<List<WorkspaceDevice>>("api/v2/devices");
                _devices = devices ?? new();
            }
            else
            {
                _devices = new();
            }

            await RestoreSelectionAsync();
        }
        catch
        {
            // Keep whatever we had; the bar simply shows the last known context.
        }
        finally
        {
            _loadedAt = DateTime.UtcNow;
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Replaces the cached snapshot with data a page already fetched. This keeps the
    /// context bar up to date after a create/delete without a second round-trip.
    /// </summary>
    public void Prime(IEnumerable<WorkspaceCenter> centers, IEnumerable<WorkspaceDevice> devices)
    {
        _centers = centers.ToList();
        _devices = devices.ToList();
        _loadedAt = DateTime.UtcNow;

        // The bar always points at a centre that actually exists (the user may have
        // deleted the one it was showing), and at a device from that centre.
        if (_centers.Count > 0 && (CenterId is not Guid current || _centers.All(c => c.Id != current)))
            CenterId = _centers[0].Id;

        if (CenterId is Guid centerId && Device?.CenterId != centerId)
            DeviceId = _devices.FirstOrDefault(d => d.CenterId == centerId)?.DeviceId;

        Changed?.Invoke();
    }

    public async Task SelectCenterAsync(Guid? centerId)
    {
        CenterId = centerId;

        if (centerId is Guid id)
        {
            // A centre without a matching selected device would leave the bar pointing at
            // a meter from another centre, so pick that centre's first meter instead.
            var current = DeviceId is null
                ? null
                : _devices.FirstOrDefault(d => string.Equals(d.DeviceId, DeviceId, StringComparison.OrdinalIgnoreCase));
            if (current is null || current.CenterId != id)
                DeviceId = _devices.FirstOrDefault(d => d.CenterId == id)?.DeviceId;
        }

        await PersistAsync();
        Changed?.Invoke();
    }

    public async Task SelectDeviceAsync(string? deviceId)
    {
        DeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        var device = Device;
        if (device is not null) CenterId = device.CenterId;
        await PersistAsync();
        Changed?.Invoke();
    }

    /// <summary>
    /// Applies a context coming from the URL (<c>?center=…&amp;device=…</c>) so a shared
    /// link lands on the right meter and the bar reflects it. Returns true when something
    /// actually changed, letting callers avoid a redundant navigation loop.
    /// </summary>
    public async Task<bool> ApplyFromQueryAsync(Guid? centerId, string? deviceId)
    {
        var changed = false;

        // A stale bookmark may point at a device that has since been deleted. In that
        // case fall through to the centre so the bar still matches the page.
        var device = string.IsNullOrWhiteSpace(deviceId)
            ? null
            : _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));

        if (device is not null)
        {
            if (!string.Equals(DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase)
                || CenterId != device.CenterId)
            {
                DeviceId = device.DeviceId;
                CenterId = device.CenterId;
                changed = true;
            }
        }
        else if (centerId is Guid targetCenter && CenterId != targetCenter)
        {
            CenterId = targetCenter;
            // The previous device may live in another centre; keeping it would make the
            // bar lie about what the page below is showing.
            if (Device?.CenterId != targetCenter)
                DeviceId = _devices.FirstOrDefault(d => d.CenterId == targetCenter)?.DeviceId;
            changed = true;
        }

        if (changed)
        {
            await PersistAsync();
            Changed?.Invoke();
        }
        return changed;
    }

    /// <summary>
    /// Mirrors a selection made inside a page (its own device picker) into the shared
    /// context, without changing what the page already chose. No auto-pick here: the
    /// page's own logic decides the device, and the bar just follows.
    /// </summary>
    public async Task SyncSelectionAsync(Guid? centerId, string? deviceId)
    {
        CenterId = centerId;
        DeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        await PersistAsync();
        Changed?.Invoke();
    }

    /// <summary>Last-known device lookups by number (used by pages for jump links).</summary>
    public WorkspaceCenter? CenterOf(string? deviceId)
    {
        var device = deviceId is null
            ? null
            : _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        return device is null ? null : _centers.FirstOrDefault(c => c.Id == device.CenterId);
    }

    private async Task RestoreSelectionAsync()
    {
        var savedDevice = await ReadStorageAsync(DeviceStorageKey);
        if (!string.IsNullOrWhiteSpace(savedDevice))
        {
            var device = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, savedDevice, StringComparison.OrdinalIgnoreCase));
            if (device is not null)
            {
                DeviceId = device.DeviceId;
                CenterId = device.CenterId;
                return;
            }
        }

        var savedCenter = await ReadStorageAsync(CenterStorageKey);
        if (Guid.TryParse(savedCenter, out var centerId) && _centers.Any(c => c.Id == centerId))
        {
            CenterId = centerId;
            DeviceId = _devices.FirstOrDefault(d => d.CenterId == centerId)?.DeviceId;
            return;
        }

        // A single-centre account has no ambiguity to resolve: preselect it.
        if (_centers.Count == 1)
        {
            CenterId = _centers[0].Id;
            DeviceId = _devices.FirstOrDefault(d => d.CenterId == _centers[0].Id)?.DeviceId;
            return;
        }

        // The bar always describes one concrete centre (the devices list itself is where
        // "all centres" is a meaningful filter), so fall back to the first visible one.
        if (CenterId is null && _centers.Count > 0)
        {
            CenterId = _centers[0].Id;
            DeviceId ??= _devices.FirstOrDefault(d => d.CenterId == _centers[0].Id)?.DeviceId;
        }
    }

    private async Task PersistAsync()
    {
        try
        {
            if (CenterId is Guid id)
                await _js.InvokeVoidAsync("localStorage.setItem", CenterStorageKey, id.ToString());
            else
                await _js.InvokeVoidAsync("localStorage.removeItem", CenterStorageKey);

            if (!string.IsNullOrEmpty(DeviceId))
                await _js.InvokeVoidAsync("localStorage.setItem", DeviceStorageKey, DeviceId);
            else
                await _js.InvokeVoidAsync("localStorage.removeItem", DeviceStorageKey);
        }
        catch
        {
            // Private-mode browsers can block storage; the in-memory context still works.
        }
    }

    private async Task<string?> ReadStorageAsync(string key)
    {
        try { return await _js.InvokeAsync<string?>("localStorage.getItem", key); }
        catch { return null; }
    }

    /// <summary>Clears the cached user data (e.g. after logout).</summary>
    public void Reset()
    {
        _centers = new();
        _devices = new();
        CenterId = null;
        DeviceId = null;
        _loadedAt = default;
        _loadedFor = null;
        Changed?.Invoke();
    }
}

/// <summary>Minimal centre shape returned by <c>api/v2/centers</c>.</summary>
public sealed class WorkspaceCenter
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public string? CityName { get; set; }
    public bool IsActive { get; set; }
}

/// <summary>Minimal device shape returned by <c>api/v2/devices</c>.</summary>
public sealed class WorkspaceDevice
{
    public Guid Id { get; set; }
    public string DeviceId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public Guid CenterId { get; set; }
    public bool IsActive { get; set; }
    public int PhaseCount { get; set; } = 3;
    public DateTime? LastSeenAt { get; set; }

    public bool IsOnline => LastSeenAt is DateTime seen && DateTime.UtcNow - seen.ToUniversalTime() < TimeSpan.FromMinutes(5);
}
