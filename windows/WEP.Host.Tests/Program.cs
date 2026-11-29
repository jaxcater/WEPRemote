using System.Net;
using System.Text.Json;
using WEP.Host.Services;

var configPath = Path.Combine(AppContext.BaseDirectory, "manager-test-config.json");
await File.WriteAllTextAsync(configPath, """{"proxy":{"port":8045,"api_key":"fake-api-key","admin_password":"fake-admin-password"}}""");
try
{
    var imageWorkspace = Path.Combine(AppContext.BaseDirectory, "image-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(imageWorkspace);
    var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
    try
    {
        var first = await PromptImageStore.SaveAsync(Convert.ToBase64String(png), imageWorkspace, _ => true);
        var second = await PromptImageStore.SaveAsync(Convert.ToBase64String(png), imageWorkspace, _ => true);
        Check(first != second && first.EndsWith(".png"), "Unique image paths");
        Check((await File.ReadAllBytesAsync(first)).SequenceEqual(png), "Image bytes preserved");
        try { await PromptImageStore.SaveAsync(Convert.ToBase64String(png), imageWorkspace, _ => false); throw new Exception("Disallowed workspace accepted"); }
        catch (ArgumentException) { }
        try { await PromptImageStore.SaveAsync("aGVsbG8=", imageWorkspace, _ => true); throw new Exception("Non-image accepted"); }
        catch (ArgumentException) { }
        try { await PromptImageStore.SaveAsync(new string('A', 8 * 1024 * 1024 + 1), imageWorkspace, _ => true); throw new Exception("Oversize accepted"); }
        catch (ArgumentException) { }
        Console.WriteLine("PASS: Image upload storage, unique paths, original bytes, workspace restriction, format and size validation.");
    }
    finally
    {
        foreach (var file in Directory.GetFiles(Path.Combine(imageWorkspace, ".wep-attachments"))) File.Delete(file);
        Directory.Delete(Path.Combine(imageWorkspace, ".wep-attachments"));
        Directory.Delete(imageWorkspace);
    }
    var handler = new ManagerHandler();
    using var manager = new AntigravityManagerService(configPath, handler);
    var result = JsonSerializer.SerializeToElement(await manager.ListAccountsAsync(default));
    var accounts = result.GetProperty("accounts");
    Check(accounts.GetArrayLength() == 2, "Account count");
    Check(accounts[0].GetProperty("isCurrent").GetBoolean(), "Current account mapping");
    Check(accounts[0].GetProperty("quotas")[0].GetProperty("percentage").GetDouble() == 75, "Quota mapping");
    Check(accounts[1].GetProperty("disabled").GetBoolean(), "Disabled accounts");
    Check(accounts[1].GetProperty("quotas").GetArrayLength() == 0, "Null quota supported");
    Check(!result.GetRawText().Contains("sensitive"), "Credentials stripped");
    await manager.SwitchAsync("account-2", default);
    Check(handler.Switched, "Switch calls Manager with agy target");
    try { await manager.SwitchAsync("", default); throw new Exception("Empty ID accepted"); }
    catch (ArgumentException) { }
    handler.Fail = true;
    try { await manager.ListAccountsAsync(default); throw new Exception("HTTP failure accepted"); }
    catch (InvalidOperationException ex) { Check(!ex.Message.Contains("sensitive"), "Upstream errors do not expose secrets"); }
    Console.WriteLine("PASS: Manager account mapping, null quotas, credential filtering, switch contract, validation, HTTP error sanitization.");

    if (args.Contains("--live-readonly"))
    {
        using var live = new AntigravityManagerService();
        var liveResult = JsonSerializer.SerializeToElement(await live.ListAccountsAsync(default));
        Console.WriteLine($"PASS: Installed Manager read-only connection ({liveResult.GetProperty("accounts").GetArrayLength()} accounts; credentials not printed).");
    }
}
finally { File.Delete(configPath); }

static void Check(bool value, string label)
{
    if (!value) throw new Exception("FAIL: " + label);
}

sealed class ManagerHandler : HttpMessageHandler
{
    public bool Switched { get; private set; }
    public bool Fail { get; set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.Host != "127.0.0.1") throw new Exception("Non-loopback request");
        if (request.Headers.GetValues("x-admin-token").Single() != "fake-admin-password") throw new Exception("Admin authentication missing");
        if (Fail) return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("sensitive-error-token") };
        if (request.Method == HttpMethod.Post)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (request.RequestUri.AbsolutePath != "/api/accounts/switch" ||
                body.RootElement.GetProperty("accountId").GetString() != "account-2" ||
                body.RootElement.GetProperty("targetIde").GetString() != "agy") throw new Exception("Switch contract mismatch");
            Switched = true;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {"current_account_id":"account-1","accounts":[
              {"id":"account-1","name":"Test","email":"test@example.com","token":"sensitive-token",
               "refresh_token":"sensitive-refresh","quota":{"models":[{"name":"gemini","percentage":75,"reset_time":"tomorrow"}]}},
              {"id":"account-2","email":"other@example.com","disabled":true,"quota":null}
            ]}
            """)
        };
    }
}
