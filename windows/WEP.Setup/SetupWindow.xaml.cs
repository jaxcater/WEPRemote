using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using WEP.Setup.Services;
using Forms = System.Windows.Forms;

namespace WEP.Setup;

public partial class SetupWindow : Window
{
    public SetupWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ClampToWorkArea();

        InstallerVersionText.Text = $"v{InstallerEngine.GetInstallerVersion()}";
        InstallDirBox.Text = InstallerEngine.GetDefaultInstallDir();
        DeviceNameBox.Text = Environment.MachineName;
        WorkspaceBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        TunnelModeCombo.SelectedIndex = 0;

        LoadExistingConfigDefaults();
    }

    private void LoadExistingConfigDefaults()
    {
        var existing = InstallerEngine.TryLoadExistingHostConfig();
        if (existing == null) return;

        if (GetString(existing, "deviceName") is { } name && !string.IsNullOrWhiteSpace(name))
            DeviceNameBox.Text = name;
        if (existing["port"] is JsonValue pv && pv.TryGetValue<int>(out var port))
            PortBox.Text = port.ToString();
        if (GetString(existing, "defaultWorkspace") is { } ws && !string.IsNullOrWhiteSpace(ws))
            WorkspaceBox.Text = ws;
        if (GetString(existing, "cloudflareTunnelToken") is { } cft)
            CfTokenBox.Text = cft;
        if (GetString(existing, "customPublicDomain") is { } dom)
            CustomDomainBox.Text = dom;

        if (GetString(existing, "tunnelMode") is { } mode)
        {
            foreach (ComboBoxItem item in TunnelModeCombo.Items)
            {
                if (string.Equals(item.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
                {
                    TunnelModeCombo.SelectedItem = item;
                    break;
                }
            }
        }

        if (GetBool(existing, "autoStartWithWindows") is { } autoStart) AutoStartCheck.IsChecked = autoStart;
        if (GetBool(existing, "hardLockSingleDevice") is { } hardLock) HardLockCheck.IsChecked = hardLock;
        if (GetBool(existing, "keepAwake") is { } keepAwake) KeepAwakeCheck.IsChecked = keepAwake;
        if (GetBool(existing, "startTunnelOnLaunch") is { } startTun) StartTunnelCheck.IsChecked = startTun;
        if (GetBool(existing, "minimizeToTrayOnClose") is { } tray) TrayCloseCheck.IsChecked = tray;
        if (GetBool(existing, "defaultSkipPermissions") is { } skip) SkipPermCheck.IsChecked = skip;
        if (GetBool(existing, "autoCheckUpdates") is { } upd) AutoUpdateCheck.IsChecked = upd;

        StatusText.Text = "Phát hiện cấu hình WEP cũ — quá trình cài đặt sẽ giữ nguyên Token & khóa 1:1.";
    }

    private static string? GetString(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? GetBool(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private void TunnelModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NamedTunnelPanel == null) return;
        var mode = (TunnelModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        NamedTunnelPanel.Visibility = string.Equals(mode, "named", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void BrowseInstallDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Chọn thư mục cài đặt WEP Studio Host",
            SelectedPath = InstallDirBox.Text
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            InstallDirBox.Text = dlg.SelectedPath;
        }
    }

    private void BrowseWorkspace_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Chọn thư mục Workspace mặc định",
            SelectedPath = WorkspaceBox.Text
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            WorkspaceBox.Text = dlg.SelectedPath;
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        InstallBtn.IsEnabled = false;
        InstallProgressBar.Visibility = Visibility.Visible;
        InstallProgressBar.Value = 5;

        var mode = (TunnelModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "quick";
        var opts = new SetupInstallOptions
        {
            InstallDir = string.IsNullOrWhiteSpace(InstallDirBox.Text)
                ? InstallerEngine.GetDefaultInstallDir()
                : InstallDirBox.Text.Trim(),
            DeviceName = DeviceNameBox.Text.Trim(),
            Port = int.TryParse(PortBox.Text.Trim(), out var p) && p is >= 1024 and <= 65535 ? p : 8420,
            DefaultWorkspace = WorkspaceBox.Text.Trim(),
            TunnelMode = mode,
            CloudflareTunnelToken = CfTokenBox.Text.Trim(),
            CustomPublicDomain = CustomDomainBox.Text.Trim(),
            AutoStartWithWindows = AutoStartCheck.IsChecked == true,
            CreateDesktopShortcut = DesktopShortcutCheck.IsChecked == true,
            CreateStartMenuShortcut = StartMenuCheck.IsChecked == true,
            ConfigureFirewallRule = FirewallCheck.IsChecked == true,
            HardLockSingleDevice = HardLockCheck.IsChecked == true,
            KeepAwake = KeepAwakeCheck.IsChecked == true,
            StartTunnelOnLaunch = StartTunnelCheck.IsChecked == true,
            MinimizeToTrayOnClose = TrayCloseCheck.IsChecked == true,
            DefaultSkipPermissions = SkipPermCheck.IsChecked == true,
            AutoCheckUpdates = AutoUpdateCheck.IsChecked == true,
            SilentUpdate = false,
            LaunchAfterInstall = true
        };

        var progress = new Progress<(int Percent, string Message)>(p =>
        {
            InstallProgressBar.Value = p.Percent;
            StatusText.Text = p.Message;
        });

        try
        {
            await InstallerEngine.InstallAsync(opts, progress);
            System.Windows.MessageBox.Show(
                $"Đã cài đặt thành công WEP Studio Host vào:\n{opts.InstallDir}\n\n" +
                "WEP Host đang khởi chạy để bạn quét mã QR khóa cứng 1:1 với iPhone!",
                "Cài đặt hoàn tất",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Close();
        }
        catch (Exception ex)
        {
            InstallBtn.IsEnabled = true;
            StatusText.Text = $"Lỗi cài đặt: {ex.Message}";
            System.Windows.MessageBox.Show(
                $"Không thể cài đặt WEP Studio Host:\n{ex.Message}",
                "Lỗi cài đặt",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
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

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
