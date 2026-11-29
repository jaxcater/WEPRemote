using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using WEP.Host.Models;

namespace WEP.Host.Services;

public sealed class WebApiServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class WsClientConnection : IDisposable
    {
        public required string ClientId { get; init; }
        public required string DeviceId { get; init; }
        public required string DeviceName { get; init; }
        public required WebSocket Socket { get; init; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;

        public async Task<bool> SendTextAsync(byte[] utf8Bytes, CancellationToken ct = default)
        {
            if (Socket.State != WebSocketState.Open) return false;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            var locked = false;
            try
            {
                await SendLock.WaitAsync(timeoutCts.Token);
                locked = true;
                if (Socket.State != WebSocketState.Open) return false;

                await Socket.SendAsync(
                    new ArraySegment<byte>(utf8Bytes),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    timeoutCts.Token);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (locked)
                {
                    try { SendLock.Release(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            SendLock.Dispose();
            Socket.Dispose();
        }
    }

    private readonly ConfigService _config;
    private readonly SessionStore _sessions;
    private readonly WorkspaceService _workspace;
    private readonly AgyRunnerService _agy;
    private readonly TunnelService _tunnel;
    private readonly CursorExtensionService _cursorExt;
    private readonly RendezvousService _rendezvous;
    private readonly UpdateService _update;
    private readonly LogService _log;
    private readonly AntigravityManagerService _manager = new();

    private readonly ConcurrentDictionary<string, WsClientConnection> _wsClients = new();
    private WebApplication? _app;
    private string? _cachedLanUrl;
    private string? _cachedTailscaleUrl;
    private List<string> _cachedLanUrls = new();
    private Func<Task>? _requestAppExitAsync;

    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }
    public int ConnectedClientsCount => _wsClients.Count;

    public event Action? ClientsChanged;
    public event Action? ServerStateChanged;

    public WebApiServer(
        ConfigService config,
        SessionStore sessions,
        WorkspaceService workspace,
        AgyRunnerService agy,
        TunnelService tunnel,
        CursorExtensionService cursorExt,
        RendezvousService rendezvous,
        UpdateService update,
        LogService log)
    {
        _config = config;
        _sessions = sessions;
        _workspace = workspace;
        _agy = agy;
        _tunnel = tunnel;
        _cursorExt = cursorExt;
        _rendezvous = rendezvous;
        _update = update;
        _log = log;

        _agy.BroadcastEvent += BroadcastWsAsync;
        _tunnel.StateChanged += OnTunnelStateChanged;
        _update.UpdateAvailableDetected += OnUpdateAvailableDetected;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        _rendezvous.BindEndpointProvider(() => (
            _tunnel.PublicUrl,
            GetLanUrl(),
            GetTailscaleUrl(),
            GetAllLanUrls()));
    }

    public void SetAppExitCallback(Func<Task> exitCallback)
    {
        _requestAppExitAsync = exitCallback;
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (!IsRunning) return;
        RefreshNetworkUrls();
        _rendezvous.SchedulePublish();
        _ = BroadcastEndpointsUpdatedAsync();
    }

    private void OnTunnelStateChanged()
    {
        if (!IsRunning) return;
        _rendezvous.SchedulePublish();
        _ = BroadcastEndpointsUpdatedAsync();
    }

    private void OnUpdateAvailableDetected(RemoteVersionManifest manifest)
    {
        if (!IsRunning || _wsClients.IsEmpty) return;
        _ = BroadcastWsAsync("host.update_available", new
        {
            version = manifest.Version,
            buildNumber = manifest.BuildNumber,
            commitSha = manifest.CommitSha,
            commitMessage = manifest.CommitMessage,
            iosIpaUrl = manifest.IosIpaUrl,
            iosManifestUrl = manifest.IosManifestUrl,
            windowsSetupUrl = manifest.WindowsSetupUrl
        });
    }

    private Task BroadcastEndpointsUpdatedAsync()
    {
        if (!IsRunning || _wsClients.IsEmpty) return Task.CompletedTask;
        return BroadcastWsAsync("host.tunnel_updated", new
        {
            tunnelUrl = _tunnel.PublicUrl,
            tunnelStatus = _tunnel.Status,
            lanUrl = GetLanUrl(),
            tailscaleUrl = GetTailscaleUrl(),
            lanUrls = GetAllLanUrls()
        });
    }

    public async Task StartAsync()
    {
        if (IsRunning) return;
        LastError = null;

        try
        {
            await Task.Run(async () =>
            {
                RefreshNetworkUrls();
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseKestrel(opts =>
                {
                    opts.ListenAnyIP(_config.Current.Port);
                });

                var app = builder.Build();
                app.UseWebSockets(new WebSocketOptions
                {
                    KeepAliveInterval = TimeSpan.FromSeconds(15)
                });

                app.Use(async (ctx, next) =>
                {
                    ctx.Response.Headers["X-WEP-Host"] = AppVersionInfo.CurrentVersion;
                    if (ctx.Request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
                    {
                        await next();
                        return;
                    }

                    var (authorized, hardLockRejected, reason) = CheckAccess(ctx);
                    if (!authorized)
                    {
                        ctx.Response.StatusCode = hardLockRejected
                            ? StatusCodes.Status403Forbidden
                            : StatusCodes.Status401Unauthorized;
                        await ctx.Response.WriteAsJsonAsync(new { error = reason ?? "Unauthorized. Invalid or missing WEP token." });
                        return;
                    }

                    await next();
                });

                MapRoutes(app);

                await app.StartAsync();
                _app = app;
                IsRunning = true;
            });

            ServerStateChanged?.Invoke();
            _rendezvous.SchedulePublish();
            _log.Info("Server", $"WEP Host Gateway listening on http://0.0.0.0:{_config.Current.Port} (LAN: {GetLanUrl()})");
        }
        catch (Exception ex)
        {
            IsRunning = false;
            LastError = ex.Message;
            ServerStateChanged?.Invoke();
            _log.Error("Server", $"Failed to start Gateway on port {_config.Current.Port}: {ex.Message}");
        }
    }

    public async Task StopAsync()
    {
        if (!IsRunning || _app == null) return;

        foreach (var (_, conn) in _wsClients)
        {
            try
            {
                if (conn.Socket.State == WebSocketState.Open)
                {
                    await conn.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Server stopping", CancellationToken.None);
                }
            }
            catch { }
            conn.Dispose();
        }
        _wsClients.Clear();
        ClientsChanged?.Invoke();

        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
        IsRunning = false;
        ServerStateChanged?.Invoke();
        _log.Info("Server", "WEP Host Gateway stopped.");
    }

    public string GetLanUrl()
    {
        if (string.IsNullOrWhiteSpace(_cachedLanUrl))
        {
            RefreshNetworkUrls();
        }
        return _cachedLanUrl ?? $"http://127.0.0.1:{_config.Current.Port}";
    }

    public string? GetTailscaleUrl() => _cachedTailscaleUrl;

    public List<string> GetAllLanUrls() => _cachedLanUrls.ToList();

    public string RefreshLanUrl() => RefreshNetworkUrls();

    public string RefreshNetworkUrls()
    {
        var port = _config.Current.Port;
        var lanCandidates = new List<(int Score, string Url)>();
        string? tailscaleUrl = null;

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                var desc = ni.Description ?? string.Empty;
                var name = ni.Name ?? string.Empty;
                var isTailscaleIface = desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                                       name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);

                if (!isTailscaleIface && ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                if (!isTailscaleIface &&
                    (desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                     desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                     desc.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
                     desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                     desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                     desc.Contains("Docker", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var props = ni.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(g.Address));

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address))
                    {
                        continue;
                    }

                    var bytes = ua.Address.GetAddressBytes();
                    var isTailscaleIp = bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127;
                    var url = $"http://{ua.Address}:{port}";

                    if (isTailscaleIface || isTailscaleIp)
                    {
                        tailscaleUrl ??= url;
                        continue;
                    }

                    var score = 0;
                    if (hasGateway) score += 100;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) score += 20;
                    else if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 15;
                    if (bytes[0] == 192 && bytes[1] == 168) score += 10;
                    else if (bytes[0] == 10) score += 8;
                    else if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) score += 6;

                    lanCandidates.Add((score, url));
                }
            }
        }
        catch { }

        var orderedLan = lanCandidates
            .OrderByDescending(x => x.Score)
            .Select(x => x.Url)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        _cachedTailscaleUrl = tailscaleUrl;
        _cachedLanUrls = orderedLan;
        _cachedLanUrl = orderedLan.FirstOrDefault() ?? $"http://127.0.0.1:{port}";
        return _cachedLanUrl;
    }

    public PairingPayload BuildPairingPayload()
    {
        return new PairingPayload
        {
            HostId = _config.Current.HostId,
            Name = _config.Current.DeviceName,
            TunnelUrl = _tunnel.PublicUrl,
            LanUrl = GetLanUrl(),
            TailscaleUrl = GetTailscaleUrl(),
            LanUrls = GetAllLanUrls(),
            Token = _config.Current.AuthToken,
            RendezvousTopic = _config.Current.RendezvousTopic,
            RendezvousSecret = _config.Current.RendezvousSecret,
            HardLocked = _config.Current.HardLockSingleDevice && !string.IsNullOrWhiteSpace(_config.Current.BoundDeviceId),
            BoundDeviceName = string.IsNullOrWhiteSpace(_config.Current.BoundDeviceName) ? null : _config.Current.BoundDeviceName,
            Version = AppVersionInfo.CurrentVersion
        };
    }

    private void MapRoutes(WebApplication app)
    {
        app.MapGet("/api/health", (HttpContext ctx) =>
        {
            var (authed, lockedOther, _) = CheckAccess(ctx, autoBindLegacy: false);
            return Results.Ok(new
            {
                ok = true,
                authenticated = authed,
                lockedToOtherDevice = lockedOther,
                hostId = authed ? _config.Current.HostId : null,
                name = _config.Current.DeviceName,
                version = AppVersionInfo.CurrentVersion,
                agyInstalled = _agy.IsAgyInstalled,
                codexInstalled = _agy.IsCodexInstalled,
                tunnelUrl = authed ? _tunnel.PublicUrl : null,
                lanUrl = authed ? GetLanUrl() : null,
                tailscaleUrl = authed ? GetTailscaleUrl() : null,
                lanUrls = authed ? GetAllLanUrls() : null,
                hardLocked = authed && _config.Current.HardLockSingleDevice && !string.IsNullOrWhiteSpace(_config.Current.BoundDeviceId),
                boundDeviceName = authed ? _config.Current.BoundDeviceName : null
            });
        });

        app.MapPost("/api/pair/claim", (HttpContext ctx, PairClaimRequest req) =>
        {
            var deviceId = !string.IsNullOrWhiteSpace(req.DeviceId)
                ? req.DeviceId.Trim()
                : GetClientDeviceId(ctx);
            var deviceName = !string.IsNullOrWhiteSpace(req.DeviceName)
                ? req.DeviceName.Trim()
                : GetClientDeviceName(ctx);

            if (string.IsNullOrWhiteSpace(deviceId))
            {
                return Results.BadRequest(new { error = "DeviceId is required to pair." });
            }

            var cfg = _config.Current;
            if (cfg.HardLockSingleDevice &&
                !string.IsNullOrWhiteSpace(cfg.BoundDeviceId) &&
                !string.Equals(cfg.BoundDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                _log.Warn("Security", $"Blocked pairing claim from {deviceName} ({deviceId[..Math.Min(8, deviceId.Length)]}) — host is hard-locked 1:1 to {cfg.BoundDeviceName}.");
                return Results.Json(new
                {
                    ok = false,
                    error = $"WEP Host đã khóa cứng 1-1 với '{cfg.BoundDeviceName}'. Bấm 'Mở Khóa / Đổi Máy' trên PC nếu muốn đổi điện thoại."
                }, statusCode: 403);
            }

            var secret = _config.BindDevice(deviceId, deviceName);
            _log.Info("Security", $"Hard-locked 1:1 pairing active for {cfg.BoundDeviceName} ({deviceId[..Math.Min(8, deviceId.Length)]}).");
            _rendezvous.SchedulePublish();

            return Results.Ok(new PairClaimResponse
            {
                Ok = true,
                HostId = cfg.HostId,
                HostName = cfg.DeviceName,
                DeviceId = cfg.BoundDeviceId,
                DeviceSecret = secret,
                RendezvousTopic = cfg.RendezvousTopic,
                RendezvousSecret = cfg.RendezvousSecret,
                TunnelUrl = _tunnel.PublicUrl,
                LanUrl = GetLanUrl(),
                TailscaleUrl = GetTailscaleUrl(),
                LanUrls = GetAllLanUrls(),
                HardLocked = cfg.HardLockSingleDevice,
                Message = $"Đã khóa cứng 1-1 với {cfg.BoundDeviceName}."
            });
        });

        app.MapGet("/api/info", async (CancellationToken ct) =>
        {
            var models = await _agy.GetModelsAsync(false, ct);
            var cursorLive = _cursorExt.GetLiveCursorState();
            var defaultWs = !string.IsNullOrWhiteSpace(cursorLive.ActiveWorkspace)
                ? cursorLive.ActiveWorkspace
                : _config.Current.DefaultWorkspace;

            return Results.Ok(new
            {
                hostId = _config.Current.HostId,
                deviceName = _config.Current.DeviceName,
                version = AppVersionInfo.CurrentVersion,
                agyInstalled = _agy.IsAgyInstalled,
                codexInstalled = _agy.IsCodexInstalled,
                defaultWorkspace = defaultWs,
                pinnedWorkspaces = _config.Current.PinnedWorkspaces,
                tunnelUrl = _tunnel.PublicUrl,
                tunnelStatus = _tunnel.Status,
                lanUrl = GetLanUrl(),
                tailscaleUrl = GetTailscaleUrl(),
                lanUrls = GetAllLanUrls(),
                rendezvousTopic = _config.Current.RendezvousTopic,
                hardLocked = _config.Current.HardLockSingleDevice && !string.IsNullOrWhiteSpace(_config.Current.BoundDeviceId),
                boundDeviceId = _config.Current.BoundDeviceId,
                boundDeviceName = _config.Current.BoundDeviceName,
                defaultSkipPermissions = _config.Current.DefaultSkipPermissions,
                latestUpdate = _update.LatestManifest,
                cursorLive,
                models
            });
        });

        app.MapGet("/api/update/status", async (bool? check, CancellationToken ct) =>
        {
            if (check == true)
            {
                var refreshed = await _update.CheckForUpdatesAsync(includeCommitBuildCheck: true, ct);
                return Results.Ok(refreshed);
            }
            return Results.Ok(_update.GetStatusSnapshot());
        });

        app.MapPost("/api/update/apply-host", () =>
        {
            if (_update.IsDownloading)
            {
                return Results.Ok(new { ok = true, message = "Đang tải và cập nhật WEP Host..." });
            }
            _ = _update.DownloadAndApplyUpdateAsync(_requestAppExitAsync);
            return Results.Ok(new { ok = true, message = "Đã bắt đầu tải và tự động cập nhật WEP Host trên PC." });
        });

        app.MapPost("/api/update/prepare-ios", async (CancellationToken ct) =>
        {
            var (ok, message, ipaPath) = await _update.PrepareIosUpdateOnPcAsync(ct);
            return ok
                ? Results.Ok(new { ok = true, message, ipaPath })
                : Results.BadRequest(new { ok = false, error = message });
        });

        app.MapGet("/api/cursor/live", () => Results.Ok(_cursorExt.GetLiveCursorState()));

        app.MapPost("/api/cursor/open", async (CursorOpenRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Path)) return Results.BadRequest(new { error = "Path is required." });
            var (ok, msg) = await _cursorExt.OpenInCursorAsync(req.Path, req.Line);
            return ok ? Results.Ok(new { ok, message = msg }) : Results.BadRequest(new { error = msg });
        });

        app.MapGet("/api/extensions", async (CancellationToken ct) =>
        {
            var list = await _cursorExt.ListAllExtensionsAsync(ct);
            return Results.Ok(list);
        });

        app.MapPost("/api/extensions/install", async (ExtensionActionRequest req, CancellationToken ct) =>
        {
            var (ok, output) = await _cursorExt.ManageExtensionAsync("install", req.Id, req.Source, ct);
            return ok ? Results.Ok(new { ok, output }) : Results.BadRequest(new { error = output });
        });

        app.MapPost("/api/extensions/uninstall", async (ExtensionActionRequest req, CancellationToken ct) =>
        {
            var (ok, output) = await _cursorExt.ManageExtensionAsync("uninstall", req.Id, req.Source, ct);
            return ok ? Results.Ok(new { ok, output }) : Results.BadRequest(new { error = output });
        });

        app.MapPost("/api/extensions/update", async (CancellationToken ct) =>
        {
            var (ok, output) = await _cursorExt.ManageExtensionAsync("update", "", "cursor", ct);
            return ok ? Results.Ok(new { ok, output }) : Results.BadRequest(new { error = output });
        });

        app.MapPost("/api/extensions/plugin-toggle", async (ExtensionActionRequest req, CancellationToken ct) =>
        {
            var action = req.Enable == true ? "enable" : "disable";
            var (ok, output) = await _cursorExt.ManageExtensionAsync(action, req.Id, req.Source, ct);
            return ok ? Results.Ok(new { ok, output }) : Results.BadRequest(new { error = output });
        });

        app.MapGet("/api/codex/threads", () => Results.Ok(_cursorExt.ListCodexThreads()));

        app.MapPost("/api/codex/import", (CodexImportRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.ThreadId)) return Results.BadRequest(new { error = "ThreadId required." });
            var existing = _sessions.ListAll().FirstOrDefault(s =>
                string.Equals(s.CodexThreadId, req.ThreadId, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return Results.Ok(existing);

            var ws = string.IsNullOrWhiteSpace(req.WorkspacePath)
                ? (_cursorExt.GetLiveCursorState().ActiveWorkspace ?? _config.Current.DefaultWorkspace)
                : req.WorkspacePath;
            var session = _sessions.CreateOrGet(null, ws, req.Model ?? "gpt-6.1-sol", "auto");
            session.Engine = "codex";
            session.CodexThreadId = req.ThreadId;
            session.Effort = req.Effort ?? "medium";
            session.Title = string.IsNullOrWhiteSpace(req.Title) ? "Codex Session" : req.Title;
            _sessions.Save(session);
            return Results.Ok(session);
        });

        app.MapGet("/api/antigravity/accounts", async (CancellationToken ct) =>
        {
            try { return Results.Ok(await _manager.ListAccountsAsync(ct)); }
            catch (Exception) { return Results.Json(new { error = "Không kết nối được Antigravity Manager. Kiểm tra API và cấu hình trên PC." }, statusCode: 502); }
        });

        app.MapPost("/api/antigravity/accounts/switch", async (ManagerSwitchRequest req, CancellationToken ct) =>
        {
            if (_sessions.ListAll().Any(s => s.IsRunning))
                return Results.Conflict(new { error = "Chờ tác vụ đang chạy kết thúc trước khi chuyển tài khoản." });
            try
            {
                await _manager.SwitchAsync(req.AccountId, ct);
                return Results.Ok(await _manager.ListAccountsAsync(ct));
            }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/attachments/image", async (ImageUploadRequest req, CancellationToken ct) =>
        {
            try
            {
                var path = await PromptImageStore.SaveAsync(req.Base64, req.WorkspacePath, _workspace.IsPathAllowed, ct);
                return Results.Ok(new { path });
            }
            catch (Exception) { return Results.BadRequest(new { error = "Không lưu được ảnh vào workspace." }); }
        });

        app.MapGet("/api/models", async (bool? refresh, CancellationToken ct) =>
        {
            var models = await _agy.GetModelsAsync(refresh ?? false, ct);
            return Results.Ok(models);
        });

        app.MapGet("/api/sessions", () => Results.Ok(_sessions.ListAll()));

        app.MapGet("/api/sessions/{id}", (string id) =>
        {
            var s = _sessions.Get(id);
            return s == null ? Results.NotFound(new { error = "Session not found" }) : Results.Ok(s);
        });

        app.MapPost("/api/sessions", (WsIncomingMessage req) =>
        {
            var ws = string.IsNullOrWhiteSpace(req.WorkspacePath)
                ? (_cursorExt.GetLiveCursorState().ActiveWorkspace ?? _config.Current.DefaultWorkspace)
                : req.WorkspacePath;
            var s = _sessions.CreateOrGet(
                req.SessionId,
                ws,
                req.Model ?? "gemini-4-hydrogen",
                req.Mode ?? "auto");
            if (!string.IsNullOrWhiteSpace(req.Engine)) s.Engine = req.Engine;
            if (!string.IsNullOrWhiteSpace(req.Effort)) s.Effort = req.Effort;
            _sessions.Save(s);
            return Results.Ok(s);
        });

        app.MapDelete("/api/sessions/{id}", (string id) =>
        {
            _agy.CancelSession(id);
            return _sessions.Delete(id) ? Results.Ok(new { deleted = true }) : Results.NotFound();
        });

        app.MapGet("/api/fs/drives", () => Results.Ok(_workspace.GetDrives()));

        app.MapGet("/api/fs/list", (string? path, bool? hidden) =>
        {
            try
            {
                return Results.Ok(_workspace.ListDirectory(path, hidden ?? false));
            }
            catch (UnauthorizedAccessException ex) { return Results.Json(new { error = ex.Message }, statusCode: 403); }
            catch (DirectoryNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapGet("/api/fs/search", (string root, string? q) =>
        {
            try
            {
                return Results.Ok(_workspace.SearchFiles(root, q ?? string.Empty));
            }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapGet("/api/fs/read", (string path) =>
        {
            try
            {
                return Results.Ok(_workspace.ReadFile(path));
            }
            catch (UnauthorizedAccessException ex) { return Results.Json(new { error = ex.Message }, statusCode: 403); }
            catch (FileNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/fs/write", (FileWriteRequest req) =>
        {
            try
            {
                return Results.Ok(_workspace.WriteFile(req.Path, req.Content));
            }
            catch (UnauthorizedAccessException ex) { return Results.Json(new { error = ex.Message }, statusCode: 403); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/fs/create", (FsPathRequest req) =>
        {
            try
            {
                _workspace.CreateItem(req.Path, req.IsDirectory);
                return Results.Ok(new { ok = true, path = req.Path });
            }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/fs/rename", (FsRenameRequest req) =>
        {
            try
            {
                var newPath = _workspace.RenameItem(req.Path, req.NewName);
                return Results.Ok(new { ok = true, path = newPath });
            }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapDelete("/api/fs/item", (string path) =>
        {
            try
            {
                _workspace.DeleteItem(path);
                return Results.Ok(new { ok = true });
            }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/workspace/pin", (FsPathRequest req) =>
        {
            _config.AddPinnedWorkspace(req.Path);
            return Results.Ok(new { pinnedWorkspaces = _config.Current.PinnedWorkspaces });
        });

        app.MapGet("/api/git/status", async (string cwd, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await _workspace.GetGitStatusAsync(cwd, ct));
            }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapGet("/api/git/diff", async (string cwd, string? file, CancellationToken ct) =>
        {
            try
            {
                var diff = await _workspace.GetGitDiffAsync(cwd, file, ct);
                return Results.Ok(new { diff });
            }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/terminal/exec", async (TerminalExecRequest req, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await _workspace.ExecuteShellAsync(req, ct));
            }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/agent/start", async (WsIncomingMessage req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Prompt))
            {
                return Results.BadRequest(new { error = "Prompt is required." });
            }

            var res = await _agy.StartTurnAsync(
                req.SessionId,
                req.Engine,
                req.WorkspacePath ?? _config.Current.DefaultWorkspace,
                req.Prompt,
                req.Model,
                req.Effort,
                req.Mode,
                req.SkipPermissions,
                req.AttachedFiles);
            return Results.Ok(new
            {
                accepted = true,
                sessionId = res.SessionId,
                turnId = res.TurnId,
                queued = res.Queued
            });
        });

        app.MapPost("/api/agent/cancel", (string sessionId, bool? clearQueue) =>
        {
            var cancelled = _agy.CancelSession(sessionId, clearQueue ?? false);
            return Results.Ok(new { cancelled });
        });

        app.MapPost("/api/agent/cancel-turn", (string sessionId, string turnId) =>
        {
            var cancelled = _agy.CancelTurn(sessionId, turnId);
            return Results.Ok(new { cancelled });
        });

        app.Map("/ws", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var clientId = Guid.NewGuid().ToString("N")[..8];
            var deviceId = GetClientDeviceId(ctx);
            var deviceName = GetClientDeviceName(ctx);

            // Evict any ghost/duplicate socket from the same phone (or all others when 1:1 hard-locked)
            foreach (var (existingId, existingConn) in _wsClients)
            {
                var sameDevice = !string.IsNullOrWhiteSpace(deviceId) &&
                                 string.Equals(existingConn.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase);
                if (sameDevice || _config.Current.HardLockSingleDevice)
                {
                    if (_wsClients.TryRemove(existingId, out _))
                    {
                        try
                        {
                            if (existingConn.Socket.State == WebSocketState.Open)
                            {
                                await existingConn.Socket.CloseAsync(
                                    WebSocketCloseStatus.NormalClosure,
                                    "Replaced by newer connection",
                                    CancellationToken.None);
                            }
                        }
                        catch { }
                        existingConn.Dispose();
                    }
                }
            }

            var conn = new WsClientConnection
            {
                ClientId = clientId,
                DeviceId = deviceId,
                DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "iPhone" : deviceName,
                Socket = ws
            };

            _wsClients[clientId] = conn;
            ClientsChanged?.Invoke();
            _log.Info("WS", $"iOS client {clientId} ({conn.DeviceName}) connected ({ctx.Connection.RemoteIpAddress}).");

            try
            {
                await SendWsMessageAsync(conn, "host.connected", new
                {
                    clientId,
                    hostId = _config.Current.HostId,
                    deviceName = _config.Current.DeviceName,
                    version = AppVersionInfo.CurrentVersion,
                    agyInstalled = _agy.IsAgyInstalled,
                    codexInstalled = _agy.IsCodexInstalled,
                    tunnelUrl = _tunnel.PublicUrl,
                    lanUrl = GetLanUrl(),
                    tailscaleUrl = GetTailscaleUrl(),
                    lanUrls = GetAllLanUrls(),
                    hardLocked = _config.Current.HardLockSingleDevice && !string.IsNullOrWhiteSpace(_config.Current.BoundDeviceId),
                    boundDeviceName = _config.Current.BoundDeviceName,
                    latestUpdate = _update.UpdateAvailable ? _update.LatestManifest : null
                });

                await ReceiveLoopAsync(conn);
            }
            finally
            {
                if (_wsClients.TryRemove(clientId, out var removed))
                {
                    removed.Dispose();
                }
                else
                {
                    conn.Dispose();
                }
                ClientsChanged?.Invoke();
                _log.Info("WS", $"iOS client {clientId} disconnected.");
            }
        });
    }

    private async Task ReceiveLoopAsync(WsClientConnection conn)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();

        while (conn.Socket.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await conn.Socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await conn.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed by client", CancellationToken.None);
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            conn.LastSeenUtc = DateTimeOffset.UtcNow;
            var text = Encoding.UTF8.GetString(ms.ToArray());
            await HandleClientMessageAsync(conn, text);
        }
    }

    private async Task HandleClientMessageAsync(WsClientConnection conn, string json)
    {
        try
        {
            var msg = JsonSerializer.Deserialize<WsIncomingMessage>(json, JsonOptions);
            if (msg == null) return;

            switch (msg.Type)
            {
                case "ping":
                    await SendWsMessageAsync(conn, "pong", new
                    {
                        seq = msg.Seq ?? 0,
                        ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        tunnelUrl = _tunnel.PublicUrl,
                        lanUrl = GetLanUrl(),
                        tailscaleUrl = GetTailscaleUrl()
                    });
                    break;

                case "agent.start":
                    if (!string.IsNullOrWhiteSpace(msg.Prompt))
                    {
                        await _agy.StartTurnAsync(
                            msg.SessionId,
                            msg.Engine,
                            msg.WorkspacePath ?? _config.Current.DefaultWorkspace,
                            msg.Prompt,
                            msg.Model,
                            msg.Effort,
                            msg.Mode,
                            msg.SkipPermissions,
                            msg.AttachedFiles);
                    }
                    break;

                case "agent.cancel":
                    if (!string.IsNullOrWhiteSpace(msg.SessionId))
                    {
                        _agy.CancelSession(msg.SessionId, msg.ClearQueue ?? false);
                    }
                    break;

                case "agent.cancel_turn":
                    if (!string.IsNullOrWhiteSpace(msg.SessionId) && !string.IsNullOrWhiteSpace(msg.TurnId))
                    {
                        _agy.CancelTurn(msg.SessionId, msg.TurnId);
                    }
                    break;

                case "terminal.exec":
                    if (!string.IsNullOrWhiteSpace(msg.Command))
                    {
                        var res = await _workspace.ExecuteShellAsync(new TerminalExecRequest
                        {
                            Cwd = msg.Cwd ?? _config.Current.DefaultWorkspace,
                            Command = msg.Command
                        });
                        await SendWsMessageAsync(conn, "terminal.result", res);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            await SendWsMessageAsync(conn, "host.error", new { message = ex.Message });
        }
    }

    private async Task BroadcastWsAsync(string type, object payload)
    {
        if (_wsClients.IsEmpty) return;

        var envelope = JsonSerializer.Serialize(new { type, payload }, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(envelope);

        foreach (var (id, conn) in _wsClients)
        {
            if (conn.Socket.State != WebSocketState.Open || !await conn.SendTextAsync(bytes))
            {
                if (_wsClients.TryRemove(id, out var dead))
                {
                    dead.Dispose();
                    ClientsChanged?.Invoke();
                }
            }
        }
    }

    private static async Task SendWsMessageAsync(WsClientConnection conn, string type, object payload)
    {
        if (conn.Socket.State != WebSocketState.Open) return;
        var envelope = JsonSerializer.Serialize(new { type, payload }, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(envelope);
        await conn.SendTextAsync(bytes);
    }

    private (bool Authorized, bool HardLockRejected, string? Reason) CheckAccess(HttpContext ctx, bool autoBindLegacy = true)
    {
        var cfg = _config.Current;
        var expectedToken = cfg.AuthToken;
        if (string.IsNullOrEmpty(expectedToken)) return (false, false, "Host token not initialized.");

        string? providedToken = null;
        if (ctx.Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var raw = authHeader.ToString();
            if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                providedToken = raw["Bearer ".Length..].Trim();
            }
        }
        else if (ctx.Request.Query.TryGetValue("token", out var tokenQuery))
        {
            providedToken = tokenQuery.ToString();
        }

        var providedDeviceSecret = GetClientDeviceSecret(ctx);
        var tokenMatch = FixedEquals(expectedToken, providedToken);
        var secretMatch = !string.IsNullOrEmpty(cfg.BoundDeviceSecret) && FixedEquals(cfg.BoundDeviceSecret, providedDeviceSecret);

        if (!tokenMatch && !secretMatch)
        {
            return (false, false, "Unauthorized. Invalid or missing WEP token.");
        }

        if (!cfg.HardLockSingleDevice)
        {
            return (true, false, null);
        }

        // Skip pair/claim here so /api/pair/claim returns structured PairClaimResponse
        if (ctx.Request.Path.Equals("/api/pair/claim", StringComparison.OrdinalIgnoreCase))
        {
            return (true, false, null);
        }

        var deviceId = GetClientDeviceId(ctx);
        var deviceName = GetClientDeviceName(ctx);

        if (string.IsNullOrWhiteSpace(cfg.BoundDeviceId))
        {
            if (autoBindLegacy && !string.IsNullOrWhiteSpace(deviceId))
            {
                _config.BindDevice(deviceId, string.IsNullOrWhiteSpace(deviceName) ? "iPhone" : deviceName);
                _log.Info("Security", $"Auto-locked 1:1 to first authenticated device: {_config.Current.BoundDeviceName}");
            }
            return (true, false, null);
        }

        if (!string.IsNullOrWhiteSpace(deviceId) &&
            string.Equals(cfg.BoundDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            return (true, false, null);
        }

        if (secretMatch && string.IsNullOrWhiteSpace(deviceId))
        {
            return (true, false, null);
        }

        return (false, true, $"WEP Host đã khóa cứng 1-1 với '{cfg.BoundDeviceName}'. Hãy mở khóa trên PC để kết nối thiết bị khác.");
    }

    private static string GetClientDeviceId(HttpContext ctx)
    {
        if (ctx.Request.Headers.TryGetValue("X-WEP-Device-Id", out var header))
        {
            var v = header.ToString().Trim();
            if (!string.IsNullOrEmpty(v)) return v;
        }
        if (ctx.Request.Query.TryGetValue("deviceId", out var q))
        {
            var v = q.ToString().Trim();
            if (!string.IsNullOrEmpty(v)) return v;
        }
        return string.Empty;
    }

    private static string GetClientDeviceName(HttpContext ctx)
    {
        if (ctx.Request.Headers.TryGetValue("X-WEP-Device-Name", out var header))
        {
            var v = header.ToString().Trim();
            if (!string.IsNullOrEmpty(v)) return v;
        }
        if (ctx.Request.Query.TryGetValue("deviceName", out var q))
        {
            var v = q.ToString().Trim();
            if (!string.IsNullOrEmpty(v)) return v;
        }
        return string.Empty;
    }

    private static string GetClientDeviceSecret(HttpContext ctx)
    {
        if (ctx.Request.Headers.TryGetValue("X-WEP-Device-Secret", out var header))
        {
            var v = header.ToString().Trim();
            if (!string.IsNullOrEmpty(v)) return v;
        }
        if (ctx.Request.Query.TryGetValue("deviceSecret", out var q))
        {
            var v = q.ToString().Trim();
            if (!string.IsNullOrEmpty(v)) return v;
        }
        return string.Empty;
    }

    private static bool FixedEquals(string? expected, string? provided)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(provided)) return false;
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(provided);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public async ValueTask DisposeAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        await StopAsync();
        _manager.Dispose();
    }
}
