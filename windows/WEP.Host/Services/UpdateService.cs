using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using WEP.Host.Models;

namespace WEP.Host.Services;

public sealed class UpdateService : IDisposable
{
    public const string RepoOwner = "jaxcater";
    public const string RepoName = "WEPRemote";
    public const string VersionManifestUrl =
        "https://github.com/jaxcater/WEPRemote/releases/download/latest/version.json";
    public const string DefaultSetupUrl =
        "https://github.com/jaxcater/WEPRemote/releases/download/latest/WEPHOST_SETUP.exe";
    public const string DefaultIpaUrl =
        "https://github.com/jaxcater/WEPRemote/releases/download/latest/WEP.ipa";
    public const string MainCommitApiUrl =
        "https://api.github.com/repos/jaxcater/WEPRemote/commits/main";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ConfigService _config;
    private readonly LogService _log;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _updateLock = new(1, 1);

    private System.Threading.Timer? _pollTimer;
    private string? _lastNotifiedVersion;

    public RemoteVersionManifest? LatestManifest { get; private set; }
    public bool UpdateAvailable { get; private set; }
    public bool IsChecking { get; private set; }
    public bool IsDownloading { get; private set; }
    public int DownloadPercent { get; private set; }
    public bool IsBuildingOnGitHub { get; private set; }
    public string StatusMessage { get; private set; } = $"Phiên bản hiện tại: v{AppVersionInfo.CurrentVersion}";

    public event Action<RemoteVersionManifest>? UpdateAvailableDetected;
    public event Action? StateChanged;

    public UpdateService(ConfigService config, LogService log)
    {
        _config = config;
        _log = log;

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = true
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"WEP-Host/{AppVersionInfo.CurrentVersion}");
    }

    public void StartPeriodicChecks()
    {
        _pollTimer?.Dispose();
        _pollTimer = new System.Threading.Timer(
            _ =>
            {
                if (_config.Current.AutoCheckUpdates)
                {
                    _ = CheckForUpdatesAsync(includeCommitBuildCheck: false);
                }
            },
            null,
            TimeSpan.FromSeconds(6),
            TimeSpan.FromMinutes(3));
    }

    public UpdateStatusResponse GetStatusSnapshot() => new()
    {
        CurrentVersion = AppVersionInfo.CurrentVersion,
        CurrentCommitSha = AppVersionInfo.CommitSha,
        UpdateAvailable = UpdateAvailable,
        IsDownloading = IsDownloading,
        DownloadPercent = DownloadPercent,
        IsBuildingOnGitHub = IsBuildingOnGitHub,
        StatusMessage = StatusMessage,
        Latest = LatestManifest
    };

    public async Task<UpdateStatusResponse> CheckForUpdatesAsync(bool includeCommitBuildCheck = false, CancellationToken ct = default)
    {
        if (IsChecking || IsDownloading) return GetStatusSnapshot();
        IsChecking = true;
        StateChanged?.Invoke();

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            var epoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{VersionManifestUrl}?t={epoch}");
            req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };

            using var resp = await _http.SendAsync(req, linkedCts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(linkedCts.Token);
                var manifest = JsonSerializer.Deserialize<RemoteVersionManifest>(json, JsonOptions);
                if (manifest != null && !string.IsNullOrWhiteSpace(manifest.Version))
                {
                    LatestManifest = manifest;
                    UpdateAvailable = IsRemoteNewer(manifest, AppVersionInfo.CurrentVersion, AppVersionInfo.BuildNumber);
                }
            }
            else
            {
                _log.Warn("Update", $"GitHub release manifest check returned HTTP {(int)resp.StatusCode}.");
            }

            IsBuildingOnGitHub = false;
            if (includeCommitBuildCheck)
            {
                await CheckIfGitHubBuildInProgressAsync(linkedCts.Token);
            }

            if (UpdateAvailable && LatestManifest != null)
            {
                StatusMessage = $"Có bản cập nhật mới v{LatestManifest.Version} trên GitHub!";
                if (!string.Equals(_lastNotifiedVersion, LatestManifest.Version, StringComparison.OrdinalIgnoreCase))
                {
                    _lastNotifiedVersion = LatestManifest.Version;
                    _log.Info("Update", $"New GitHub release detected: v{LatestManifest.Version} ({LatestManifest.CommitSha})");
                    UpdateAvailableDetected?.Invoke(LatestManifest);
                }
            }
            else if (IsBuildingOnGitHub)
            {
                StatusMessage = "GitHub Actions đang build bản push mới nhất (vui lòng đợi 1-2 phút)...";
            }
            else
            {
                StatusMessage = $"Bạn đang dùng bản mới nhất (v{AppVersionInfo.CurrentVersion})";
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            StatusMessage = $"Không thể kiểm tra GitHub: {ex.Message}";
            _log.Warn("Update", $"Check update failed: {ex.Message}");
        }
        finally
        {
            IsChecking = false;
            StateChanged?.Invoke();
        }

        return GetStatusSnapshot();
    }

    private async Task CheckIfGitHubBuildInProgressAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, MainCommitApiUrl);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("sha", out var shaProp))
            {
                var remoteSha = shaProp.GetString() ?? string.Empty;
                var shortRemote = remoteSha.Length > 7 ? remoteSha[..7] : remoteSha;
                var releasedSha = LatestManifest?.CommitSha ?? string.Empty;
                if (!string.IsNullOrEmpty(shortRemote) &&
                    !string.Equals(shortRemote, releasedSha, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(shortRemote, AppVersionInfo.CommitSha, StringComparison.OrdinalIgnoreCase))
                {
                    IsBuildingOnGitHub = true;
                }
            }
        }
        catch { }
    }

    public async Task<(bool Ok, string Message)> DownloadAndApplyUpdateAsync(
        Func<Task>? requestHostExitAsync,
        CancellationToken ct = default)
    {
        if (!await _updateLock.WaitAsync(0, ct))
        {
            return (false, "Đang tiến hành tải hoặc cập nhật.");
        }

        try
        {
            if (LatestManifest == null)
            {
                await CheckForUpdatesAsync(includeCommitBuildCheck: false, ct);
            }

            var setupUrl = !string.IsNullOrWhiteSpace(LatestManifest?.WindowsSetupUrl)
                ? LatestManifest!.WindowsSetupUrl
                : DefaultSetupUrl;

            IsDownloading = true;
            DownloadPercent = 0;
            StatusMessage = "Đang tải WEPHOST_SETUP.exe từ GitHub...";
            StateChanged?.Invoke();
            _log.Info("Update", $"Downloading Windows installer from {setupUrl}...");

            var tempInstaller = Path.Combine(Path.GetTempPath(), "WEPHOST_SETUP_update.exe");
            var tempPart = tempInstaller + ".part";

            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token))
            using (var resp = await _http.GetAsync(setupUrl, HttpCompletionOption.ResponseHeadersRead, linked.Token))
            {
                resp.EnsureSuccessStatusCode();
                var totalBytes = resp.Content.Headers.ContentLength;

                await using var stream = await resp.Content.ReadAsStreamAsync(linked.Token);
                await using (var fs = new FileStream(tempPart, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long downloaded = 0;
                    var lastNotify = DateTimeOffset.MinValue;
                    int read;
                    while ((read = await stream.ReadAsync(buffer, linked.Token)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), linked.Token);
                        downloaded += read;
                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            var pct = (int)(downloaded * 100 / totalBytes.Value);
                            var now = DateTimeOffset.UtcNow;
                            if (pct != DownloadPercent && (now - lastNotify).TotalMilliseconds >= 200)
                            {
                                lastNotify = now;
                                DownloadPercent = pct;
                                StatusMessage = $"Đang tải bản cập nhật ({pct}%)...";
                                StateChanged?.Invoke();
                            }
                        }
                    }
                    await fs.FlushAsync(linked.Token);
                }
            }

            var info = new FileInfo(tempPart);
            if (!info.Exists || info.Length < 500_000)
            {
                throw new InvalidDataException("File WEPHOST_SETUP.exe tải về không hợp lệ (kích thước quá nhỏ).");
            }

            // Verify PE header ("MZ")
            using (var checkFs = File.OpenRead(tempPart))
            {
                var sig = new byte[2];
                if (checkFs.Read(sig, 0, 2) < 2 || sig[0] != (byte)'M' || sig[1] != (byte)'Z')
                {
                    throw new InvalidDataException("File tải về không phải file cài đặt Windows hợp lệ.");
                }
            }

            if (!string.IsNullOrWhiteSpace(LatestManifest?.WindowsSha256))
            {
                using var sha = SHA256.Create();
                await using var hashStream = File.OpenRead(tempPart);
                var hashBytes = await sha.ComputeHashAsync(hashStream, ct);
                var actualSha = Convert.ToHexString(hashBytes).ToLowerInvariant();
                if (!string.Equals(actualSha, LatestManifest.WindowsSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("SHA-256 của bản cập nhật không khớp với GitHub Release.");
                }
            }

            File.Move(tempPart, tempInstaller, overwrite: true);

            var currentExe = Environment.ProcessPath ?? string.Empty;
            var currentDir = !string.IsNullOrWhiteSpace(currentExe) ? Path.GetDirectoryName(currentExe) : null;
            var defaultInstallDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "WEPHost");
            var installDir = !string.IsNullOrWhiteSpace(currentDir) &&
                             File.Exists(Path.Combine(currentDir, "Uninstall.exe"))
                ? currentDir
                : defaultInstallDir;

            StatusMessage = "Đang chạy trình cập nhật tự động...";
            DownloadPercent = 100;
            StateChanged?.Invoke();
            _log.Info("Update", $"Launching silent updater into {installDir}...");

            var pid = Environment.ProcessId;
            var psi = new ProcessStartInfo
            {
                FileName = tempInstaller,
                UseShellExecute = true
            };
            psi.ArgumentList.Add("--silent");
            psi.ArgumentList.Add("--relaunch");
            psi.ArgumentList.Add("--install-dir");
            psi.ArgumentList.Add(installDir);
            psi.ArgumentList.Add("--wait-pid");
            psi.ArgumentList.Add(pid.ToString());

            Process.Start(psi);

            if (requestHostExitAsync != null)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(400);
                    await requestHostExitAsync();
                });
            }

            return (true, "Đang cài đặt bản mới nhất và khởi động lại WEP Host...");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Lỗi cập nhật: {ex.Message}";
            _log.Error("Update", $"Failed to apply update: {ex.Message}");
            return (false, ex.Message);
        }
        finally
        {
            IsDownloading = false;
            StateChanged?.Invoke();
            _updateLock.Release();
        }
    }

    public async Task<(bool Ok, string Message, string? IpaPath)> PrepareIosUpdateOnPcAsync(CancellationToken ct = default)
    {
        try
        {
            var ipaUrl = !string.IsNullOrWhiteSpace(LatestManifest?.IosIpaUrl)
                ? LatestManifest!.IosIpaUrl
                : DefaultIpaUrl;

            var destIpa = Path.Combine(_config.UpdatesFolder, "WEP.ipa");
            var tempIpa = destIpa + ".part";

            _log.Info("Update", $"Downloading latest WEP.ipa from {ipaUrl}...");
            using var resp = await _http.GetAsync(ipaUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(tempIpa, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await src.CopyToAsync(dst, ct);
                await dst.FlushAsync(ct);
            }

            File.Move(tempIpa, destIpa, overwrite: true);
            _log.Info("Update", $"Saved latest WEP.ipa to {destIpa}");

            var sideloadly = FindSideloadlyPath();
            if (!string.IsNullOrWhiteSpace(sideloadly))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = sideloadly,
                    Arguments = $"\"{destIpa}\"",
                    UseShellExecute = true
                });
                return (true, $"Đã tải WEP.ipa và mở Sideloadly trên PC ({destIpa}).", destIpa);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{destIpa}\"",
                UseShellExecute = true
            });
            return (true, $"Đã tải WEP.ipa về PC tại {destIpa}.", destIpa);
        }
        catch (Exception ex)
        {
            _log.Warn("Update", $"Prepare iOS IPA failed: {ex.Message}");
            return (false, ex.Message, null);
        }
    }

    private static string? FindSideloadlyPath()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sideloadly", "Sideloadly.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sideloadly", "Sideloadly.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Sideloadly", "Sideloadly.exe")
        };
        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public static bool IsRemoteNewer(RemoteVersionManifest remote, string currentVersionStr, int currentBuild)
    {
        if (Version.TryParse(NormalizeVersion(remote.Version), out var remoteVer) &&
            Version.TryParse(NormalizeVersion(currentVersionStr), out var localVer))
        {
            var cmp = remoteVer.CompareTo(localVer);
            if (cmp != 0) return cmp > 0;
        }

        if (remote.BuildNumber > 0 && currentBuild > 0 && remote.BuildNumber > currentBuild)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(remote.CommitSha) &&
            !string.Equals(AppVersionInfo.CommitSha, "local", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(remote.CommitSha, AppVersionInfo.CommitSha, StringComparison.OrdinalIgnoreCase) &&
            remote.BuildNumber >= currentBuild)
        {
            return remote.BuildNumber > currentBuild;
        }

        return false;
    }

    private static string NormalizeVersion(string raw)
    {
        var clean = raw.Trim().TrimStart('v', 'V');
        var plus = clean.IndexOf('+');
        if (plus >= 0) clean = clean[..plus];
        var dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        return clean;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _pollTimer?.Dispose();
        _http.Dispose();
        _updateLock.Dispose();
        _cts.Dispose();
    }
}
