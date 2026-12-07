using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components;

namespace EnergyMonitor.Client.Services;

public class AuthService
{
    private readonly HttpClient _http;
    private readonly NavigationManager _nav;
    private readonly TokenStorage _storage;

    public UserInfo? CurrentUser { get; private set; }
    public bool IsLoggedIn => CurrentUser is not null;
    public event Action? StateChanged;

    public AuthService(HttpClient http, NavigationManager nav, TokenStorage storage)
    {
        _http = http;
        _nav = nav;
        _storage = storage;
    }

    public async Task<bool> LoginAsync(string username, string password)
    {
        try
        {
            var response = await _http.PostAsJsonAsync("api/v2/auth/login", new { username, password });
            if (!response.IsSuccessStatusCode) return false;

            var json = await response.Content.ReadFromJsonAsync<LoginResponse>();
            if (json is null || string.IsNullOrEmpty(json.Token)) return false;

            await _storage.SetTokenAsync(json.Token);
            _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", json.Token);
            CurrentUser = new UserInfo
            {
                UserId = json.UserId,
                Username = json.Username,
                FullName = json.FullName,
                Role = json.Role,
                RoleName = json.RoleName,
                CenterId = json.CenterId,
                CenterIds = json.CenterIds,
                Permissions = json.Permissions
            };
            StateChanged?.Invoke();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task TryLoadFromStorageAsync()
    {
        var token = await _storage.GetTokenAsync();
        if (string.IsNullOrEmpty(token)) return;

        _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        try
        {
            var me = await _http.GetFromJsonAsync<JsonElement>("api/v2/auth/me");
            var info = new UserInfo
            {
                UserId = me.GetProperty("id").GetGuid(),
                Username = me.GetProperty("username").GetString() ?? "",
                FullName = me.TryGetProperty("fullName", out var fn) ? fn.GetString() ?? "" : "",
                Role = me.GetProperty("role").GetString() ?? "",
            };
            if (me.TryGetProperty("roleName", out var rn)) info.RoleName = rn.GetString() ?? info.Role;
            if (me.TryGetProperty("centerId", out var cid) && cid.ValueKind == JsonValueKind.String)
                info.CenterId = cid.GetGuid();
            if (me.TryGetProperty("centerIds", out var cids) && cids.ValueKind == JsonValueKind.Array)
                info.CenterIds = JsonSerializer.Deserialize<List<Guid>>(cids.GetRawText()) ?? new();
            if (me.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Array)
                info.Permissions = JsonSerializer.Deserialize<List<string>>(perms.GetRawText()) ?? new();

            CurrentUser = info;
            StateChanged?.Invoke();
        }
        catch
        {
            await LogoutAsync();
        }
    }

    public async Task LogoutAsync()
    {
        await _storage.RemoveTokenAsync();
        CurrentUser = null;
        _http.DefaultRequestHeaders.Authorization = null;
        StateChanged?.Invoke();
        _nav.NavigateTo("/login", true);
    }

    public bool IsInRole(string role)
    {
        if (CurrentUser?.Role is null) return false;
        if (CurrentUser.Role.Equals("SuperAdmin", StringComparison.OrdinalIgnoreCase)) return true;
        return CurrentUser.Role.Equals(role, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// UI-side permission check. The server enforces the same codes independently; this
    /// only decides what to *show*. SuperAdmin always passes, so the owner of the system
    /// can never lock itself out of a page.
    /// </summary>
    public bool HasPermission(string permission)
    {
        if (CurrentUser is null) return false;
        if (CurrentUser.Role.Equals("SuperAdmin", StringComparison.OrdinalIgnoreCase)) return true;
        return CurrentUser.Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase);
    }

    public bool HasAny(params string[] permissions) => permissions.Any(HasPermission);
}

public class UserInfo
{
    public Guid UserId { get; set; }
    public string Username { get; set; } = "";
    public string FullName { get; set; } = "";
    /// <summary>Role code (e.g. "Admin", "Technician").</summary>
    public string Role { get; set; } = "";
    /// <summary>Persian display name of the role.</summary>
    public string RoleName { get; set; } = "";
    public Guid? CenterId { get; set; }
    public List<Guid> CenterIds { get; set; } = new();
    public List<string> Permissions { get; set; } = new();
}

public class LoginResponse
{
    public string Token { get; set; } = "";
    public Guid UserId { get; set; }
    public string Username { get; set; } = "";
    public string FullName { get; set; } = "";
    public string Role { get; set; } = "";
    public string RoleName { get; set; } = "";
    public Guid? CenterId { get; set; }
    public List<Guid> CenterIds { get; set; } = new();
    public List<string> Permissions { get; set; } = new();
}
