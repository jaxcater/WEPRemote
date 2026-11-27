using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WEP.Host.Services;

public sealed partial class TunnelService : IDisposable
{
    private const string CloudflaredDownloadUrl =
        "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";

    private readonly ConfigService _config;
    private readonly LogService _log;
    private readonly object _lifecycleLock = new();
    private readonly HttpClient _healthHttp;

    private Process? _tunnelProcess;
    private CancellationTokenSource? _supervisorCts;
    private CancellationTokenSource? _runCts;
    private Task? _supervisorTask;
    private volatile bool _desiredRunning;
    private volatile bool _forceRestartRequested;
    private int _consecutiveHealthFailures;
    private DateTimeOffset _lastNetEventAt = DateTimeOffset.MinValue;

    public string? PublicUrl { get; private set; }
    public string Status { get; private set; } = "Stopped";
    public bool IsBusy { get; private set; }
    public int? DownloadPercent { get; private set; }
    public bool IsRunning => _tunnelProcess is { HasExited: false };

    public event Action? StateChanged;

    public TunnelService(ConfigService config, LogService log)
    {
        _config = config;
        _log = log;

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(6),
            PooledConnectionLifetime = TimeSpan.FromSeconds(30)
        };
        _healthHttp = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };

        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (!_desiredRunning) return;
        var now = DateTimeOffset.UtcNow;
        if ((now - _lastNetEventAt).TotalSeconds < 3) return;
        _lastNetEventAt = now;
        _log.Info("Tunnel", "Network change detected; verifying tunnel edge health...");
        _ = CheckHealthAndHealAsync();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && _desiredRunning)
        {
            _log.Info("Tunnel", "Windows resumed from sleep/standby; verifying tunnel edge health...");
            _ = Task.Run(async () =>
            {
                await Task.Delay(2500);
                await CheckHealthAndHealAsync();
            });
        }
    }

    public string? FindCloudflaredPath()
    {
        var localBin = Path.Combine(_config.BinFolder, "cloudflared.exe");
        if (File.Exists(localBin) && new FileInfo(localBin).Length > 1024 * 1024) return localBin;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "cloudflared.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public async Task<string> EnsureCloudflaredAsync(CancellationToken ct = default)
    {
        var existing = FindCloudflaredPath();
        if (!string.IsNullOrEmpty(existing)) return existing;

        var destPath = Path.Combine(_config.BinFolder, "cloudflared.exe");
        IsBusy = true;
        DownloadPercent = 0;
        Status = "Downloading cloudflared.exe (0%)...";
        StateChanged?.Invoke();
        _log.Info("Tunnel", "Downloading cloudflared-windows-amd64.exe (~35 MB, one-time setup)...");

        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        using var resp = await http.GetAsync(CloudflaredDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fs = new FileStream(destPath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None);

        var buffer = new byte[81920];
        long downloaded = 0;
        var lastNotify = DateTimeOffset.MinValue;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            await fs.WriteAsync(buffer.AsMemory(0, read), ct);
            downloaded += read;
            if (totalBytes.HasValue && totalBytes.Value > 0)
            {
                var pct = (int)(downloaded * 100 / totalBytes.Value);
                var now = DateTimeOffset.UtcNow;
                if (pct != DownloadPercent && (now - lastNotify).TotalMilliseconds >= 250)
                {
                    lastNotify = now;
                    DownloadPercent = pct;
                    Status = $"Downloading cloudflared.exe ({pct}%)...";
                    StateChanged?.Invoke();
                }
            }
        }
        await fs.FlushAsync(ct);
        fs.Close();

        File.Move(destPath + ".tmp", destPath, overwrite: true);
        DownloadPercent = null;
        _log.Info("Tunnel", $"Downloaded cloudflared.exe to {destPath}");
        return destPath;
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        var mode = _config.Current.TunnelMode;
        if (mode == "off")
        {
            _desiredRunning = false;
            Status = "Disabled (LAN / Tailscale only)";
            PublicUrl = null;
            IsBusy = false;
            DownloadPercent = null;
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }

        lock (_lifecycleLock)
        {
            if (_desiredRunning && _supervisorTask is { IsCompleted: false })
            {
                return Task.CompletedTask;
            }

            _desiredRunning = true;
            _forceRestartRequested = false;
            _supervisorCts?.Cancel();
            _supervisorCts?.Dispose();
            _supervisorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = _supervisorCts.Token;
            _supervisorTask = Task.Run(() => RunSupervisorLoopAsync(token), token);
        }

        return Task.CompletedTask;
    }

    private async Task RunSupervisorLoopAsync(CancellationToken ct)
    {
        var backoffSeconds = 2;

        while (_desiredRunning && !ct.IsCancellationRequested)
        {
            var mode = _config.Current.TunnelMode;
            if (mode == "off")
            {
                _desiredRunning = false;
                break;
            }

            IsBusy = true;
            _consecutiveHealthFailures = 0;
            _forceRestartRequested = false;
            StateChanged?.Invoke();

            try
            {
                var exePath = await EnsureCloudflaredAsync(ct);
                var psi = BuildProcessStartInfo(exePath, mode);

                _runCts?.Cancel();
                _runCts?.Dispose();
                _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var runToken = _runCts.Token;

                var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                _tunnelProcess = proc;

                if (mode == "named" && !string.IsNullOrWhiteSpace(_config.Current.CloudflareTunnelToken))
                {
                    PublicUrl = string.IsNullOrWhiteSpace(_config.Current.CustomPublicDomain)
                        ? null
                        : EnsureHttps(_config.Current.CustomPublicDomain);
                    Status = "Connecting Named Tunnel...";
                }
                else
                {
                    PublicUrl = null;
                    Status = "Connecting to Cloudflare Edge...";
                }

                StateChanged?.Invoke();

                proc.Start();
                _log.Info("Tunnel", $"Started cloudflared ({mode}) targeting 127.0.0.1:{_config.Current.Port}");

                var stderrTask = MonitorOutputAsync(proc.StandardError, runToken);
                var stdoutTask = MonitorOutputAsync(proc.StandardOutput, runToken);
                var startupWatchdog = WatchdogConnectionAsync(proc, runToken);
                var healthWatchdog = KeepAliveHealthWatchdogAsync(proc, runToken);

                await proc.WaitForExitAsync(ct);

                _runCts.Cancel();
                try { await Task.WhenAll(stderrTask, stdoutTask, startupWatchdog, healthWatchdog); } catch { }

                var exitCode = proc.ExitCode;
                proc.Dispose();
                if (ReferenceEquals(_tunnelProcess, proc))
                {
                    _tunnelProcess = null;
                }

                if (!_desiredRunning || ct.IsCancellationRequested) break;

                PublicUrl = null;
                IsBusy = false;
                DownloadPercent = null;
                Status = _forceRestartRequested
                    ? "Self-healing Cloudflare Tunnel..."
                    : $"Tunnel disconnected (code {exitCode}); reconnecting in {backoffSeconds}s...";
                StateChanged?.Invoke();

                _log.Warn("Tunnel", $"cloudflared exited (code {exitCode}). Auto-restarting in {backoffSeconds}s...");
                await Task.Delay(TimeSpan.FromSeconds(_forceRestartRequested ? 1 : backoffSeconds), ct);
                backoffSeconds = _forceRestartRequested ? 2 : Math.Min(backoffSeconds * 2, 15);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                PublicUrl = null;
                IsBusy = false;
                DownloadPercent = null;
                Status = $"Tunnel retry in {backoffSeconds}s: {ex.Message}";
                StateChanged?.Invoke();
                _log.Error("Tunnel", $"Supervisor error: {ex.Message}. Retrying in {backoffSeconds}s...");

                try { await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct); } catch { break; }
                backoffSeconds = Math.Min(backoffSeconds * 2, 15);
            }
        }

        CleanupProcessOnly();
        PublicUrl = null;
        IsBusy = false;
        DownloadPercent = null;
        Status = _config.Current.TunnelMode == "off" ? "Disabled (LAN / Tailscale only)" : "Stopped";
        StateChanged?.Invoke();
    }

    private ProcessStartInfo BuildProcessStartInfo(string exePath, string mode)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (mode == "named" && !string.IsNullOrWhiteSpace(_config.Current.CloudflareTunnelToken))
        {
            psi.ArgumentList.Add("tunnel");
            psi.ArgumentList.Add("--no-autoupdate");
            psi.ArgumentList.Add("--protocol");
            psi.ArgumentList.Add("http2");
            psi.ArgumentList.Add("--edge-ip-version");
            psi.ArgumentList.Add("4");
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--token");
            psi.ArgumentList.Add(_config.Current.CloudflareTunnelToken.Trim());
        }
        else
        {
            psi.ArgumentList.Add("tunnel");
            psi.ArgumentList.Add("--no-autoupdate");
            psi.ArgumentList.Add("--protocol");
            psi.ArgumentList.Add("http2");
            psi.ArgumentList.Add("--edge-ip-version");
            psi.ArgumentList.Add("4");
            psi.ArgumentList.Add("--url");
            psi.ArgumentList.Add($"http://127.0.0.1:{_config.Current.Port}");
        }

        return psi;
    }

    private async Task KeepAliveHealthWatchdogAsync(Process proc, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
            while (!ct.IsCancellationRequested && _desiredRunning && !proc.HasExited)
            {
                await CheckHealthAndHealAsync(ct);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }
        catch { }
    }

    private async Task CheckHealthAndHealAsync(CancellationToken ct = default)
    {
        var url = PublicUrl;
        var proc = _tunnelProcess;
        if (!_desiredRunning || proc == null || proc.HasExited || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{url.TrimEnd('/')}/api/health");
            using var resp = await _healthHttp.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                _consecutiveHealthFailures = 0;
                return;
            }

            _consecutiveHealthFailures++;
            _log.Warn("Tunnel", $"Edge health probe returned {(int)resp.StatusCode} ({_consecutiveHealthFailures}/3).");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _consecutiveHealthFailures++;
            _log.Warn("Tunnel", $"Edge health probe failed ({_consecutiveHealthFailures}/3): {ex.Message}");
        }

        if (_consecutiveHealthFailures >= 3)
        {
            _log.Warn("Tunnel", "Tunnel health check failed 3x; self-healing cloudflared...");
            _forceRestartRequested = true;
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    public void Stop()
    {
        _desiredRunning = false;
        try
        {
            _supervisorCts?.Cancel();
            _runCts?.Cancel();
        }
        catch { }

        CleanupProcessOnly();
        PublicUrl = null;
        IsBusy = false;
        DownloadPercent = null;
        Status = "Stopped";
        StateChanged?.Invoke();
        _log.Info("Tunnel", "Cloudflare Tunnel stopped.");
    }

    private void CleanupProcessOnly()
    {
        try
        {
            if (_tunnelProcess is { HasExited: false })
            {
                _tunnelProcess.Kill(entireProcessTree: true);
            }
        }
        catch { }
        finally
        {
            _tunnelProcess?.Dispose();
            _tunnelProcess = null;
        }
    }

    private async Task WatchdogConnectionAsync(Process proc, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(25), ct);
            if (!proc.HasExited && string.IsNullOrEmpty(PublicUrl) && _config.Current.TunnelMode == "quick")
            {
                IsBusy = false;
                Status = "Waiting for Cloudflare edge (auto-retrying)...";
                StateChanged?.Invoke();
                _log.Warn("Tunnel", "Quick Tunnel took >25s without assigning a URL; forcing fresh edge retry...");
                _forceRestartRequested = true;
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch { }
    }

    private async Task MonitorOutputAsync(StreamReader reader, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line == null) break;

                var match = TryCloudflareRegex().Match(line);
                if (match.Success)
                {
                    PublicUrl = match.Value;
                    IsBusy = false;
                    DownloadPercent = null;
                    _consecutiveHealthFailures = 0;
                    Status = "Connected (Cloudflare Quick Tunnel 24/7)";
                    StateChanged?.Invoke();
                    _log.Info("Tunnel", $"Public Tunnel URL ready: {PublicUrl}");
                }
                else if (line.Contains("Registered tunnel connection", StringComparison.OrdinalIgnoreCase))
                {
                    IsBusy = false;
                    DownloadPercent = null;
                    _consecutiveHealthFailures = 0;
                    Status = _config.Current.TunnelMode == "named"
                        ? "Connected (Cloudflare Named Tunnel 24/7)"
                        : (string.IsNullOrEmpty(PublicUrl) ? "Connected (Cloudflare Edge)" : Status);
                    StateChanged?.Invoke();
                    _log.Info("Tunnel", "Tunnel edge connection registered.");
                }
                else if (line.Contains("ERR", StringComparison.OrdinalIgnoreCase) ||
                         line.Contains("failed", StringComparison.OrdinalIgnoreCase))
                {
                    _log.Warn("cloudflared", line.Trim());
                }
            }
        }
        catch { }
    }

    private static string EnsureHttps(string domain)
    {
        var d = domain.Trim().TrimEnd('/');
        return d.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               d.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? d
            : $"https://{d}";
    }

    [GeneratedRegex(@"https://[a-zA-Z0-9\-]+\.trycloudflare\.com", RegexOptions.Compiled)]
    private static partial Regex TryCloudflareRegex();

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Stop();
        _healthHttp.Dispose();
    }
}
