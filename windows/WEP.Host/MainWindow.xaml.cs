using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WEP.Host.Models;
using WEP.Host.Services;
using Forms = System.Windows.Forms;

namespace WEP.Host;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConfigService _config;
    private readonly LogService _log;
    private readonly SessionStore _sessions;
    private readonly AgyRunnerService _agy;
    private readonly TunnelService _tunnel;
    private readonly CursorExtensionService _cursorExt;
    private readonly UpdateService _update;
    private readonly WebApiServer _server;
    private readonly Func<Task> _requestAppExitAsync;

    private string? _lastQrPayload;
    private bool _forceShowQrWhenLocked;
    private List<ExtensionItem> _loadedExtensions = new();

    public MainWindow(
        ConfigService config,
        LogService log,
        SessionStore sessions,
        AgyRunnerService agy,
        TunnelService tunnel,
        CursorExtensionService cursorExt,
        UpdateService update,
        WebApiServer server,
        Func<Task> requestAppExitAsync)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ClampToWorkArea();

        _config = config;
        _log = log;
        _sessions = sessions;
        _agy = agy;
        _tunnel = tunnel;
        _cursorExt = cursorExt;
        _update = update;
        _server = server;
        _requestAppExitAsync = requestAppExitAsync;

        HeaderVersionBadge.Text = $"v{AppVersionInfo.CurrentVersion}";
        LoadConfigToUi();
        LoadExistingLogs();

        _log.OnLog += entry => Dispatcher.InvokeAsync(() =>
        {
            LogTextBox.AppendText(entry.Formatted + Environment.NewLine);
            LogTextBox.ScrollToEnd();
        });

        _tunnel.StateChanged += () => Dispatcher.InvokeAsync(RefreshStatusUi);
        _server.ClientsChanged += () => Dispatcher.InvokeAsync(RefreshStatusUi);
        _server.ServerStateChanged += () => Dispatcher.InvokeAsync(RefreshStatusUi);
        _agy.ActiveRunsChanged += () => Dispatcher.InvokeAsync(RefreshStatusUi);
        _config.ConfigChanged += _ => Dispatcher.InvokeAsync(RefreshStatusUi);
        _update.StateChanged += () => Dispatcher.InvokeAsync(RefreshUpdateUi);

        RefreshStatusUi();
        RefreshUpdateUi();
        _ = RefreshCursorAndExtensionsAsync();
    }

    private void LoadConfigToUi()
    {
        var c = _config.Current;
        DeviceNameBox.Text = c.DeviceName;
        PortBox.Text = c.Port.ToString();
        AgyPathBox.Text = c.AgyExecutablePath;
        CodexPathBox.Text = c.CodexExecutablePath;
        CursorPathBox.Text = c.CursorCliPath;
        DefaultWorkspaceBox.Text = c.DefaultWorkspace;
        TokenBox.Text = c.AuthToken;
        CfTokenBox.Text = c.CloudflareTunnelToken;
        CustomDomainBox.Text = c.CustomPublicDomain;

        KeepAwakeCheck.IsChecked = c.KeepAwake;
        AutoStartCheck.IsChecked = c.AutoStartWithWindows;
        HardLockCheck.IsChecked = c.HardLockSingleDevice;
        StartTunnelCheck.IsChecked = c.StartTunnelOnLaunch;
        TrayOnCloseCheck.IsChecked = c.MinimizeToTrayOnClose;
        SkipPermCheck.IsChecked = c.DefaultSkipPermissions;
        AutoCheckUpdatesCheck.IsChecked = c.AutoCheckUpdates;

        foreach (ComboBoxItem item in TunnelModeCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), c.TunnelMode, StringComparison.OrdinalIgnoreCase))
            {
                TunnelModeCombo.SelectedItem = item;
                break;
            }
        }
        if (TunnelModeCombo.SelectedIndex < 0) TunnelModeCombo.SelectedIndex = 0;

        AllowedRootsList.Items.Clear();
        foreach (var r in c.AllowedRoots)
        {
            AllowedRootsList.Items.Add(r);
        }
    }

    private void LoadExistingLogs()
    {
        foreach (var entry in _log.Snapshot())
        {
            LogTextBox.AppendText(entry.Formatted + Environment.NewLine);
        }
        LogTextBox.ScrollToEnd();
    }

    private async Task RefreshCursorAndExtensionsAsync()
    {
        try
        {
            var live = await Task.Run(() => _cursorExt.GetLiveCursorState());
            var threads = await Task.Run(() => _cursorExt.ListCodexThreads(25));
            var exts = await _cursorExt.ListAllExtensionsAsync();

            await Dispatcher.InvokeAsync(() =>
            {
                HeaderCursorStatus.Text = live.IsCursorRunning
                    ? $"Cursor Live ({live.ProcessCount})"
                    : "Cursor Idle";
                CursorDot.Fill = live.IsCursorRunning
                    ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248))
                    : new SolidColorBrush(System.Windows.Media.Color.FromRgb(107, 114, 128));

                CursorLiveWorkspaceText.Text = string.IsNullOrWhiteSpace(live.ActiveWorkspace)
                    ? "No recent Cursor workspace detected"
                    : live.ActiveWorkspace;
                CursorWindowTitlesText.Text = live.ActiveWindowTitles.Count > 0
                    ? "Windows: " + string.Join(" | ", live.ActiveWindowTitles)
                    : "Cursor is not showing an active window title.";

                CursorWorkspacesList.Items.Clear();
                foreach (var ws in live.OpenWorkspaces)
                {
                    CursorWorkspacesList.Items.Add(ws);
                }

                CodexThreadsList.Items.Clear();
                foreach (var t in threads)
                {
                    CodexThreadsList.Items.Add($"[Codex] {t.Title}  ({t.Id[..Math.Min(8, t.Id.Length)]})");
                }

                _loadedExtensions = exts;
                ExtensionsListBox.Items.Clear();
                foreach (var ext in exts)
                {
                    var badge = ext.Source == "antigravity"
                        ? (ext.Enabled ? "[AGY Plugin • ON]" : "[AGY Plugin • OFF]")
                        : "[Cursor Ext]";
                    ExtensionsListBox.Items.Add($"{badge} {ext.Name}  ({ext.Id} v{ext.Version}) — {ext.Publisher}");
                }
            });
        }
        catch (Exception ex)
        {
            _log.Warn("UI", $"Refresh Cursor/Extensions error: {ex.Message}");
        }
    }

    private void RefreshStatusUi()
    {
        var lanUrl = _server.GetLanUrl();
        LanUrlBox.Text = lanUrl;

        var tailscale = _server.GetTailscaleUrl();
        if (!string.IsNullOrWhiteSpace(tailscale))
        {
            TailscalePanel.Visibility = Visibility.Visible;
            TailscaleUrlBox.Text = tailscale;
        }
        else
        {
            TailscalePanel.Visibility = Visibility.Collapsed;
        }

        TunnelUrlBox.Text = string.IsNullOrWhiteSpace(_tunnel.PublicUrl)
            ? (_tunnel.IsRunning || _tunnel.IsBusy ? _tunnel.Status : "Tunnel stopped (click Start Tunnel)")
            : _tunnel.PublicUrl;

        TunnelStatusText.Text = $"Tunnel: {_tunnel.Status}";
        ToggleTunnelBtn.Content = (_tunnel.IsRunning || _tunnel.IsBusy) ? "Stop Tunnel" : "Start Tunnel";

        if (_tunnel.DownloadPercent is int pct)
        {
            TunnelProgressBar.Visibility = Visibility.Visible;
            TunnelProgressBar.IsIndeterminate = false;
            TunnelProgressBar.Value = pct;
        }
        else if (_tunnel.IsBusy)
        {
            TunnelProgressBar.Visibility = Visibility.Visible;
            TunnelProgressBar.IsIndeterminate = true;
        }
        else
        {
            TunnelProgressBar.Visibility = Visibility.Collapsed;
            TunnelProgressBar.IsIndeterminate = false;
        }

        if (_server.IsRunning)
        {
            HeaderServerStatus.Text = $"Gateway Online (:{_config.Current.Port})";
            ServerDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94));
        }
        else if (!string.IsNullOrEmpty(_server.LastError))
        {
            HeaderServerStatus.Text = $"Port {_config.Current.Port} Error";
            ServerDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));
        }
        else
        {
            HeaderServerStatus.Text = "Starting Gateway...";
            ServerDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
        }

        HeaderClientsBadge.Text = $"{_server.ConnectedClientsCount} iOS Connected";
        ActiveRunsText.Text = $"Active Agent Runs: {_agy.ActiveRunCount}";

        EnginesSummaryText.Text =
            $"Antigravity: {(_agy.IsAgyInstalled ? "Ready" : "Missing")}  •  " +
            $"Codex: {(_agy.IsCodexInstalled ? "Ready" : "Missing")}";

        TokenBox.Text = _config.Current.AuthToken;

        // 1:1 Hard-Lock UI
        var cfg = _config.Current;
        var isLockedToDevice = cfg.HardLockSingleDevice && !string.IsNullOrWhiteSpace(cfg.BoundDeviceId);
        if (isLockedToDevice)
        {
            LockStatusPill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 41, 32));
            LockStatusPill.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94));
            LockStatusPillText.Text = "1:1 LOCKED";
            LockStatusPillText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(74, 222, 128));

            LockedDeviceCard.Visibility = Visibility.Visible;
            LockedDeviceTitle.Text = $"KHÓA CỨNG 1:1: {cfg.BoundDeviceName}";
            var shortId = cfg.BoundDeviceId.Length > 10 ? cfg.BoundDeviceId[..10] + "..." : cfg.BoundDeviceId;
            LockedDeviceMeta.Text = $"ID: {shortId} • Host: {cfg.HostId}";
            ToggleQrBtn.Content = _forceShowQrWhenLocked ? "Ẩn QR" : "Hiện QR / Token";
            QrAndTokenPanel.Visibility = _forceShowQrWhenLocked ? Visibility.Visible : Visibility.Collapsed;
            QrInstructionText.Text = "QR dự phòng cho đúng iPhone đang khóa cứng (máy khác sẽ bị chặn):";
        }
        else
        {
            LockStatusPill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 37, 56));
            LockStatusPill.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
            LockStatusPillText.Text = cfg.HardLockSingleDevice ? "CHỜ GHÉP 1:1" : "MULTI-DEVICE";
            LockStatusPillText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));

            LockedDeviceCard.Visibility = Visibility.Collapsed;
            QrAndTokenPanel.Visibility = Visibility.Visible;
            QrInstructionText.Text = cfg.HardLockSingleDevice
                ? "Quét QR trên iPhone để khóa cứng 1-1 với PC này."
                : "Quét QR để ghép nối Tunnel + LAN + Token.";
        }

        try
        {
            var payloadJson = JsonSerializer.Serialize(_server.BuildPairingPayload(), JsonOptions);
            if (!string.Equals(payloadJson, _lastQrPayload, StringComparison.Ordinal))
            {
                _lastQrPayload = payloadJson;
                QrCodeImage.Source = QrCodeService.GenerateQrBitmap(payloadJson);
            }
        }
        catch { }
    }

    private void RefreshUpdateUi()
    {
        var manifest = _update.LatestManifest;
        UpdateStatusDetailText.Text = _update.StatusMessage;
        HeaderCheckUpdateBtn.IsEnabled = !_update.IsChecking && !_update.IsDownloading;
        HeaderCheckUpdateBtn.Content = _update.IsChecking ? "Checking..." : "Check Update";

        if (_update.UpdateAvailable || _update.IsDownloading)
        {
            UpdateBanner.Visibility = Visibility.Visible;
            if (manifest != null)
            {
                UpdateBannerTitle.Text = $"Có bản cập nhật WEP mới trên GitHub: v{manifest.Version}";
                UpdateBannerSubtitle.Text = string.IsNullOrWhiteSpace(manifest.CommitMessage)
                    ? "Nhấn Cập Nhật Ngay để tải WEPHOST_SETUP.exe và tự nâng cấp giữ nguyên cấu hình."
                    : $"{manifest.CommitMessage} (commit {manifest.CommitSha})";
            }

            ApplyUpdateBtn.IsEnabled = !_update.IsDownloading;
            TabApplyUpdateBtn.IsEnabled = !_update.IsDownloading;
            ApplyUpdateBtn.Content = _update.IsDownloading
                ? $"Đang tải {_update.DownloadPercent}%..."
                : "Cập Nhật Ngay (1-Click)";

            if (_update.IsDownloading)
            {
                UpdateDownloadProgress.Visibility = Visibility.Visible;
                UpdateDownloadProgress.Value = _update.DownloadPercent;
            }
            else
            {
                UpdateDownloadProgress.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
            ApplyUpdateBtn.IsEnabled = true;
            TabApplyUpdateBtn.IsEnabled = manifest != null;
        }
    }

    private async void CheckUpdatesNow_Click(object sender, RoutedEventArgs e)
    {
        var snap = await _update.CheckForUpdatesAsync(includeCommitBuildCheck: true);
        if (!snap.UpdateAvailable && !snap.IsDownloading)
        {
            System.Windows.MessageBox.Show(
                snap.StatusMessage ?? $"Bạn đang dùng bản mới nhất v{AppVersionInfo.CurrentVersion}.",
                "WEP Studio Host — GitHub Update",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private async void ApplyUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = await _update.DownloadAndApplyUpdateAsync(_requestAppExitAsync);
        if (!ok)
        {
            System.Windows.MessageBox.Show(msg, "Cập nhật thất bại", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PrepareIosIpa_Click(object sender, RoutedEventArgs e)
    {
        PrepareIosUpdateBtn.IsEnabled = false;
        try
        {
            var (ok, msg, _) = await _update.PrepareIosUpdateOnPcAsync();
            System.Windows.MessageBox.Show(
                msg,
                ok ? "WEP iPhone Update" : "Lỗi tải WEP.ipa",
                MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            PrepareIosUpdateBtn.IsEnabled = true;
        }
    }

    private void ClampToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        if (wa.Width > 0 && wa.Height > 0)
        {
            Width = Math.Min(Width, Math.Floor(wa.Width * 0.88));
            Height = Math.Min(Height, Math.Floor(wa.Height * 0.84));
            Left = wa.Left + (wa.Width - Width) / 2;
            Top = wa.Top + (wa.Height - Height) / 2;
        }
    }

    private void ToggleQr_Click(object sender, RoutedEventArgs e)
    {
        _forceShowQrWhenLocked = !_forceShowQrWhenLocked;
        RefreshStatusUi();
    }

    private void UnbindDevice_Click(object sender, RoutedEventArgs e)
    {
        var boundName = _config.Current.BoundDeviceName;
        var confirm = System.Windows.MessageBox.Show(
            $"Mở khóa 1:1 khỏi '{boundName}'?\n\n" +
            "Sau khi mở khóa, iPhone cũ sẽ không còn tự động nhận diện được nếu bạn ghép máy mới. " +
            "Bạn có thể quét lại QR từ chiếc iPhone mới để khóa cứng 1-1.",
            "Mở Khóa Thiết Bị 1:1",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        _config.UnbindDevice(rotateToken: false);
        _log.Warn("Security", $"Unbound 1:1 hard-lock from '{boundName}'. Ready for new device QR pairing.");
        RefreshStatusUi();
    }

    private async void ToggleTunnel_Click(object sender, RoutedEventArgs e)
    {
        if (_tunnel.IsRunning || _tunnel.IsBusy)
        {
            _tunnel.Stop();
        }
        else
        {
            await _tunnel.StartAsync();
        }
        RefreshStatusUi();
    }

    private async void RestartServer_Click(object sender, RoutedEventArgs e)
    {
        RestartServerBtn.IsEnabled = false;
        try
        {
            await _server.StopAsync();
            await _server.StartAsync();
        }
        finally
        {
            RestartServerBtn.IsEnabled = true;
            RefreshStatusUi();
        }
    }

    private async void RefreshCursorLive_Click(object sender, RoutedEventArgs e)
    {
        await RefreshCursorAndExtensionsAsync();
    }

    private void SyncCursorWorkspace_Click(object sender, RoutedEventArgs e)
    {
        var live = _cursorExt.GetLiveCursorState();
        if (!string.IsNullOrWhiteSpace(live.ActiveWorkspace))
        {
            _config.Current.DefaultWorkspace = live.ActiveWorkspace;
            _config.AddPinnedWorkspace(live.ActiveWorkspace);
            DefaultWorkspaceBox.Text = live.ActiveWorkspace;
            _config.Save();
            _log.Info("Cursor", $"Synced DefaultWorkspace to active Cursor folder: {live.ActiveWorkspace}");
        }
    }

    private async void OpenSelectedInCursor_Click(object sender, RoutedEventArgs e)
    {
        if (CursorWorkspacesList.SelectedItem is string path)
        {
            await _cursorExt.OpenInCursorAsync(path);
        }
    }

    private async void RefreshExtensions_Click(object sender, RoutedEventArgs e)
    {
        ExtStatusText.Text = "Refreshing...";
        await RefreshCursorAndExtensionsAsync();
        ExtStatusText.Text = $"{_loadedExtensions.Count} items loaded";
    }

    private async void InstallExtension_Click(object sender, RoutedEventArgs e)
    {
        var id = ExtensionInstallBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(id)) return;

        InstallExtBtn.IsEnabled = false;
        ExtStatusText.Text = $"Installing {id}...";
        try
        {
            var (ok, output) = await _cursorExt.ManageExtensionAsync("install", id, "cursor");
            ExtStatusText.Text = ok ? $"Installed {id}" : output;
            ExtensionInstallBox.Clear();
            await RefreshCursorAndExtensionsAsync();
        }
        finally
        {
            InstallExtBtn.IsEnabled = true;
        }
    }

    private async void UpdateExtensions_Click(object sender, RoutedEventArgs e)
    {
        ExtStatusText.Text = "Updating Cursor extensions...";
        await _cursorExt.ManageExtensionAsync("update", "", "cursor");
        await RefreshCursorAndExtensionsAsync();
        ExtStatusText.Text = "Extensions updated";
    }

    private async void UninstallSelectedExtension_Click(object sender, RoutedEventArgs e)
    {
        var idx = ExtensionsListBox.SelectedIndex;
        if (idx < 0 || idx >= _loadedExtensions.Count) return;

        var ext = _loadedExtensions[idx];
        var confirm = System.Windows.MessageBox.Show(
            $"Uninstall {ext.Name} ({ext.Id})?",
            "Uninstall Extension", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        ExtStatusText.Text = $"Removing {ext.Id}...";
        await _cursorExt.ManageExtensionAsync("uninstall", ext.Id, ext.Source);
        await RefreshCursorAndExtensionsAsync();
        ExtStatusText.Text = $"Removed {ext.Id}";
    }

    private async void ToggleSelectedPlugin_Click(object sender, RoutedEventArgs e)
    {
        var idx = ExtensionsListBox.SelectedIndex;
        if (idx < 0 || idx >= _loadedExtensions.Count) return;

        var ext = _loadedExtensions[idx];
        if (ext.Source != "antigravity")
        {
            ExtStatusText.Text = "Toggle enable/disable applies to Antigravity plugins; use Uninstall for Cursor extensions.";
            return;
        }

        var action = ext.Enabled ? "disable" : "enable";
        ExtStatusText.Text = $"{action} {ext.Id}...";
        await _cursorExt.ManageExtensionAsync(action, ext.Id, "antigravity");
        await RefreshCursorAndExtensionsAsync();
        ExtStatusText.Text = $"Plugin {ext.Id} updated";
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var c = _config.Current;
        var prevPort = c.Port;
        var prevTunnelMode = c.TunnelMode;

        c.DeviceName = string.IsNullOrWhiteSpace(DeviceNameBox.Text) ? Environment.MachineName : DeviceNameBox.Text.Trim();
        if (int.TryParse(PortBox.Text.Trim(), out var port) && port is >= 1024 and <= 65535)
        {
            c.Port = port;
        }
        c.AgyExecutablePath = AgyPathBox.Text.Trim();
        c.CodexExecutablePath = CodexPathBox.Text.Trim();
        c.CursorCliPath = CursorPathBox.Text.Trim();
        c.DefaultWorkspace = DefaultWorkspaceBox.Text.Trim();
        c.CloudflareTunnelToken = CfTokenBox.Text.Trim();
        c.CustomPublicDomain = CustomDomainBox.Text.Trim();

        if (TunnelModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string mode)
        {
            c.TunnelMode = mode;
        }

        c.KeepAwake = KeepAwakeCheck.IsChecked == true;
        c.AutoStartWithWindows = AutoStartCheck.IsChecked == true;
        c.HardLockSingleDevice = HardLockCheck.IsChecked == true;
        c.StartTunnelOnLaunch = StartTunnelCheck.IsChecked == true;
        c.MinimizeToTrayOnClose = TrayOnCloseCheck.IsChecked == true;
        c.DefaultSkipPermissions = SkipPermCheck.IsChecked == true;
        c.AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true;

        _config.Save();
        _config.ApplyKeepAwake(c.KeepAwake);
        _config.ApplyAutoStart(c.AutoStartWithWindows);

        if (prevPort != c.Port)
        {
            await _server.StopAsync();
            await _server.StartAsync();
        }
        if (prevTunnelMode != c.TunnelMode || prevPort != c.Port)
        {
            _tunnel.Stop();
            if (c.TunnelMode != "off" && c.StartTunnelOnLaunch)
            {
                await _tunnel.StartAsync();
            }
        }

        _log.Info("Config", "Settings saved and applied.");
        RefreshStatusUi();
        System.Windows.MessageBox.Show("Đã lưu và áp dụng toàn bộ cấu hình!",
            "WEP Studio Host", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BrowseWorkspace_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Select default workspace folder",
            SelectedPath = DefaultWorkspaceBox.Text
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            DefaultWorkspaceBox.Text = dlg.SelectedPath;
        }
    }

    private void AddAllowedRoot_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Select folder to allow remote access"
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            if (!_config.Current.AllowedRoots.Contains(dlg.SelectedPath, StringComparer.OrdinalIgnoreCase))
            {
                _config.Current.AllowedRoots.Add(dlg.SelectedPath);
                _config.Save();
                AllowedRootsList.Items.Add(dlg.SelectedPath);
            }
        }
    }

    private void RemoveAllowedRoot_Click(object sender, RoutedEventArgs e)
    {
        if (AllowedRootsList.SelectedItem is string path)
        {
            _config.Current.AllowedRoots.Remove(path);
            _config.Save();
            AllowedRootsList.Items.Remove(path);
        }
    }

    private void CopyTunnelUrl_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_tunnel.PublicUrl))
        {
            System.Windows.Clipboard.SetText(_tunnel.PublicUrl);
        }
    }

    private void CopyLanUrl_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(_server.GetLanUrl());
    }

    private void CopyTailscaleUrl_Click(object sender, RoutedEventArgs e)
    {
        var ts = _server.GetTailscaleUrl();
        if (!string.IsNullOrWhiteSpace(ts))
        {
            System.Windows.Clipboard.SetText(ts);
        }
    }

    private void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(_config.Current.AuthToken);
    }

    private void RotateToken_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            "Rotating the token will invalidate the QR token. If 1:1 Hard-Lock is active, your locked iPhone remains authenticated via DeviceSecret, otherwise it must re-pair. Continue?",
            "Rotate Access Token", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        _config.RotateToken();
        _log.Warn("Security", "Access token rotated.");
        RefreshStatusUi();
    }

    private void CopyPairingJson_Click(object sender, RoutedEventArgs e)
    {
        var json = JsonSerializer.Serialize(_server.BuildPairingPayload(), JsonOptions);
        System.Windows.Clipboard.SetText(json);
        _log.Info("Pairing", "Copied pairing JSON to clipboard.");
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        LogTextBox.Clear();
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }
}
