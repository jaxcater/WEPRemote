using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace WEP.Host.Services;

// Credentials stay on the PC. Never forward Manager account/token objects to the phone.
public sealed class AntigravityManagerService : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _configPath;

    public AntigravityManagerService(string? configPath = null, HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(12) };
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile)) profile = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
        _configPath = configPath ?? Path.Combine(profile, ".antigravity_tools", "gui_config.json");
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, bool admin, CancellationToken ct)
    {
        if (!File.Exists(_configPath)) throw new InvalidOperationException("Không tìm thấy cấu hình Antigravity Tools trên PC.");
        using var config = JsonDocument.Parse(await File.ReadAllTextAsync(_configPath, ct));
        var proxy = config.RootElement.GetProperty("proxy");
        var port = proxy.TryGetProperty("port", out var p) ? p.GetInt32() : 8045;
        var key = Text(proxy, "api_key");
        var adminPassword = Text(proxy, "admin_password");
        using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{port}/{path}");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (admin && !string.IsNullOrEmpty(adminPassword) ? adminPassword : key));
        if (admin) request.Headers.TryAddWithoutValidation("x-admin-token", string.IsNullOrEmpty(adminPassword) ? key : adminPassword);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Antigravity Manager trả về HTTP {(int)response.StatusCode}. Kiểm tra dịch vụ API / API Proxy và khóa truy cập trên PC.");
        var json = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(json) ? JsonSerializer.SerializeToElement(new { }) : JsonSerializer.Deserialize<JsonElement>(json);
    }

    public async Task<object> ListAccountsAsync(CancellationToken ct)
    {
        var root = await SendAsync(HttpMethod.Get, "api/accounts", null, true, ct);
        var accounts = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("accounts");
        var current = Text(root, "current_account_id");
        return new
        {
            accounts = accounts.EnumerateArray().Select(a => new
            {
                id = Text(a, "id"), email = Text(a, "email"), name = Text(a, "name"),
                isCurrent = Text(a, "id") == current || Flag(a, "is_current"),
                disabled = Flag(a, "disabled") || Flag(a, "banned") || Flag(a, "validation_blocked"),
                quotas = a.TryGetProperty("quota", out var q) && q.ValueKind == JsonValueKind.Object && q.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array
                    ? models.EnumerateArray().Select(m => new { name = Text(m, "name"), percentage = m.TryGetProperty("percentage", out var v) ? v.GetDouble() : 0 }).ToArray()
                    : Array.Empty<object>()
            }).ToArray()
        };
    }

    public async Task SwitchAsync(string accountId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(accountId) || accountId.Length > 200) throw new ArgumentException("Tài khoản không hợp lệ.");
        await SendAsync(HttpMethod.Post, "api/accounts/switch", new { accountId, targetIde = "agy" }, true, ct);
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    public void Dispose() => _http.Dispose();
}
