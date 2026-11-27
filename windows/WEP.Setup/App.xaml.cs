using System.Windows;
using WEP.Setup.Services;

namespace WEP.Setup;

public partial class App : System.Windows.Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var args = e.Args;

        if (HasArg(args, "--verify-payload"))
        {
            try
            {
                var (bytes, ver) = InstallerEngine.ExtractAndVerifyPayload();
                Console.WriteLine($"OK: WEP.Host.exe payload verified ({bytes.Length} bytes, installer v{ver})");
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"PAYLOAD ERROR: {ex.Message}");
                Shutdown(1);
            }
            return;
        }

        if (HasArg(args, "--uninstall"))
        {
            var confirm = System.Windows.MessageBox.Show(
                "Bạn có muốn gỡ cài đặt WEP Studio Host khỏi máy tính này?\n\n" +
                "(Nhấn Yes để gỡ ứng dụng; cấu hình ghép nối iPhone sẽ được hỏi ở bước tiếp theo)",
                "Gỡ cài đặt WEP Studio Host",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                Shutdown(0);
                return;
            }

            var removeData = System.Windows.MessageBox.Show(
                "Bạn có muốn xóa luôn dữ liệu cấu hình & khóa cứng 1:1 (%APPDATA%\\WEP) không?\n\n" +
                "• Yes = Xóa sạch hoàn toàn\n• No = Giữ lại cấu hình để lần sau cài lại vẫn giữ kết nối",
                "Dữ liệu WEP Host",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes;

            await InstallerEngine.UninstallAsync(removeData);
            System.Windows.MessageBox.Show(
                "Đã gỡ cài đặt WEP Studio Host.",
                "WEP Setup",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        if (HasArg(args, "--silent"))
        {
            try
            {
                var installDir = GetArgValue(args, "--install-dir") ?? InstallerEngine.GetDefaultInstallDir();
                var waitPidStr = GetArgValue(args, "--wait-pid");
                int? waitPid = int.TryParse(waitPidStr, out var pid) ? pid : null;
                var relaunch = HasArg(args, "--relaunch");

                var opts = new SetupInstallOptions
                {
                    InstallDir = installDir,
                    SilentUpdate = true,
                    LaunchAfterInstall = relaunch,
                    WaitForPid = waitPid
                };

                await InstallerEngine.InstallAsync(opts);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(
                    $"Cập nhật tự động thất bại: {ex.Message}",
                    "WEP Auto-Update",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }

        var win = new SetupWindow();
        win.Show();
    }

    private static bool HasArg(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string? GetArgValue(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }
}
