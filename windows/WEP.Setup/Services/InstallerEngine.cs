using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace WEP.Setup.Services;

public sealed class SetupInstallOptions
{
    public string InstallDir { get; set; } = InstallerEngine.GetDefaultInstallDir();
    public string DeviceName { get; set; } = Environment.MachineName;
    public int Port { get; set; } = 8420;
    public string DefaultWorkspace { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string TunnelMode { get; set; } = "quick";
    public string CloudflareTunnelToken { get; set; } = string.Empty;
    public string CustomPublicDomain { get; set; } = string.Empty;
    public bool AutoStartWithWindows { get; set; } = true;
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool ConfigureFirewallRule { get; set; } = true;
    public bool HardLockSingleDevice { get; set; } = true;
    public bool KeepAwake { get; set; } = true;
    public bool StartTunnelOnLaunch { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool DefaultSkipPermissions { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public bool SilentUpdate { get; set; }
    public bool LaunchAfterInstall { get; set; } = true;
    public int? WaitForPid { get; set; }
}

public static class InstallerEngine
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WEPHost";
    private const string RunValueName = "WEPHost";
    private const string PayloadResourceName = "WEP.Host.exe.gz";

    public static string GetInstallerVersion()
    {
        var info = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? "2.2.0";
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }

    public static string GetDefaultInstallDir()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegistryKey);
            var existing = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(existing))
            {
                return existing;
            }
        }
        catch { }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "WEPHost");
    }

    public static JsonObject? TryLoadExistingHostConfig()
    {
        try
        {
            var cfgPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WEP",
                "config.json");
            if (!File.Exists(cfgPath)) return null;
            return JsonNode.Parse(File.ReadAllText(cfgPath)) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    public static (byte[] ExeBytes, string Version) ExtractAndVerifyPayload()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var gzStream = asm.GetManifestResourceStream(PayloadResourceName)
            ?? throw new InvalidOperationException($"Missing embedded payload '{PayloadResourceName}'.");

        using var gz = new GZipStream(gzStream, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        var bytes = ms.ToArray();

        if (bytes.Length < 100_000 || bytes[0] != (byte)'M' || bytes[1] != (byte)'Z')
        {
            throw new InvalidDataException("Embedded WEP.Host.exe payload failed PE verification.");
        }

        return (bytes, GetInstallerVersion());
    }

    public static async Task InstallAsync(
        SetupInstallOptions opts,
        IProgress<(int Percent, string Message)>? progress = null)
    {
        progress?.Report((10, "Đang giải nén và kiểm tra gói WEP.Host.exe..."));
        var (exeBytes, version) = await Task.Run(ExtractAndVerifyPayload);

        progress?.Report((25, "Đang dừng tiến trình WEP Host cũ (nếu đang chạy)..."));
        await StopRunningHostAsync(opts.WaitForPid);

        progress?.Report((45, $"Đang cài đặt vào {opts.InstallDir}..."));
        Directory.CreateDirectory(opts.InstallDir);

        var hostExePath = Path.Combine(opts.InstallDir, "WEP.Host.exe");
        await WriteFileWithRetryAsync(hostExePath, exeBytes);

        var uninstallExePath = Path.Combine(opts.InstallDir, "Uninstall.exe");
        var selfPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(selfPath) &&
            File.Exists(selfPath) &&
            !string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(uninstallExePath), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                File.Copy(selfPath, uninstallExePath, overwrite: true);
            }
            catch { }
        }

        progress?.Report((65, "Đang lưu cấu hình WEP Host (bảo toàn 1:1 Lock & Token)..."));
        SaveOrMergeHostConfig(opts);

        progress?.Report((80, "Đang thiết lập khởi động cùng Windows & Registry..."));
        ApplyAutoStartRegistry(opts, hostExePath);
        RegisterUninstallEntry(opts.InstallDir, hostExePath, uninstallExePath, version);

        if (!opts.SilentUpdate)
        {
            if (opts.CreateDesktopShortcut)
            {
                var desktopLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "WEP Studio Host.lnk");
                CreateShortcut(desktopLnk, hostExePath, opts.InstallDir, string.Empty, "WEP Studio Host — Remote Gateway");
            }

            if (opts.CreateStartMenuShortcut)
            {
                var startDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    "Programs",
                    "WEP Studio Host");
                Directory.CreateDirectory(startDir);
                CreateShortcut(
                    Path.Combine(startDir, "WEP Studio Host.lnk"),
                    hostExePath,
                    opts.InstallDir,
                    string.Empty,
                    "WEP Studio Host — Remote Gateway");

                if (File.Exists(uninstallExePath))
                {
                    CreateShortcut(
                        Path.Combine(startDir, "Uninstall WEP Studio Host.lnk"),
                        uninstallExePath,
                        opts.InstallDir,
                        "--uninstall",
                        "Gỡ cài đặt WEP Studio Host");
                }
            }

            if (opts.ConfigureFirewallRule)
            {
                TryAddFirewallRule(hostExePath);
            }
        }

        progress?.Report((95, "Hoàn tất cài đặt!"));

        if (opts.LaunchAfterInstall && File.Exists(hostExePath))
        {
            var psi = new ProcessStartInfo
            {
                FileName = hostExePath,
                WorkingDirectory = opts.InstallDir,
                UseShellExecute = true
            };
            if (opts.SilentUpdate)
            {
                // Preserve clean background/relaunch behavior unless user opened it
                psi.Arguments = string.Empty;
            }
            Process.Start(psi);
        }

        progress?.Report((100, "WEP Studio Host đã sẵn sàng!"));
    }

    public static async Task UninstallAsync(bool removeUserData)
    {
        var installDir = GetDefaultInstallDir();
        await StopRunningHostAsync(null);

        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
            runKey?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }

        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallRegistryKey, throwOnMissingSubKey: false);
        }
        catch { }

        try
        {
            var desktopLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "WEP Studio Host.lnk");
            if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

            var startDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                "Programs",
                "WEP Studio Host");
            if (Directory.Exists(startDir)) Directory.Delete(startDir, recursive: true);
        }
        catch { }

        try
        {
            var hostExe = Path.Combine(installDir, "WEP.Host.exe");
            if (File.Exists(hostExe)) File.Delete(hostExe);
        }
        catch { }

        if (removeUserData)
        {
            try
            {
                var roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WEP");
                if (Directory.Exists(roaming)) Directory.Delete(roaming, recursive: true);
                var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WEP");
                if (Directory.Exists(local)) Directory.Delete(local, recursive: true);
            }
            catch { }
        }

        // Schedule self-cleanup of Uninstall.exe & install folder if running from inside installDir
        try
        {
            var self = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(self) &&
                Directory.Exists(installDir) &&
                self.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{installDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            else if (Directory.Exists(installDir))
            {
                Directory.Delete(installDir, recursive: true);
            }
        }
        catch { }
    }

    private static async Task StopRunningHostAsync(int? waitPid)
    {
        if (waitPid.HasValue)
        {
            try
            {
                using var parentProc = Process.GetProcessById(waitPid.Value);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await parentProc.WaitForExitAsync(cts.Token);
            }
            catch { }
        }

        foreach (var proc in Process.GetProcessesByName("WEP.Host"))
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(4000);
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        await Task.Delay(350);
    }

    private static async Task WriteFileWithRetryAsync(string path, byte[] bytes)
    {
        Exception? lastErr = null;
        for (var i = 0; i < 8; i++)
        {
            try
            {
                var temp = path + ".tmp";
                await File.WriteAllBytesAsync(temp, bytes);
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                await Task.Delay(400);
            }
        }
        throw lastErr ?? new IOException($"Could not write {path}");
    }

    private static void SaveOrMergeHostConfig(SetupInstallOptions opts)
    {
        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WEP");
        Directory.CreateDirectory(appDataDir);
        var cfgPath = Path.Combine(appDataDir, "config.json");

        JsonObject root;
        if (File.Exists(cfgPath))
        {
            try
            {
                root = (JsonNode.Parse(File.ReadAllText(cfgPath)) as JsonObject) ?? new JsonObject();
            }
            catch
            {
                root = new JsonObject();
            }
        }
        else
        {
            root = new JsonObject();
        }

        if (opts.SilentUpdate)
        {
            // During silent auto-update, keep existing config intact; only update file if missing
            if (!File.Exists(cfgPath))
            {
                File.WriteAllText(cfgPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            return;
        }

        root["deviceName"] = string.IsNullOrWhiteSpace(opts.DeviceName) ? Environment.MachineName : opts.DeviceName.Trim();
        root["port"] = opts.Port is >= 1024 and <= 65535 ? opts.Port : 8420;
        root["defaultWorkspace"] = string.IsNullOrWhiteSpace(opts.DefaultWorkspace)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : opts.DefaultWorkspace.Trim();
        root["tunnelMode"] = opts.TunnelMode;
        root["cloudflareTunnelToken"] = opts.CloudflareTunnelToken.Trim();
        root["customPublicDomain"] = opts.CustomPublicDomain.Trim();
        root["autoStartWithWindows"] = opts.AutoStartWithWindows;
        root["hardLockSingleDevice"] = opts.HardLockSingleDevice;
        root["keepAwake"] = opts.KeepAwake;
        root["startTunnelOnLaunch"] = opts.StartTunnelOnLaunch;
        root["minimizeToTrayOnClose"] = opts.MinimizeToTrayOnClose;
        root["defaultSkipPermissions"] = opts.DefaultSkipPermissions;
        root["autoCheckUpdates"] = opts.AutoCheckUpdates;

        File.WriteAllText(cfgPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void ApplyAutoStartRegistry(SetupInstallOptions opts, string hostExePath)
    {
        try
        {
            var autoStart = opts.AutoStartWithWindows;
            if (opts.SilentUpdate)
            {
                var existing = TryLoadExistingHostConfig();
                if (existing != null && existing["autoStartWithWindows"] is JsonValue val && val.TryGetValue<bool>(out var b))
                {
                    autoStart = b;
                }
            }

            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegistryKey, writable: true);

            if (autoStart)
            {
                key?.SetValue(RunValueName, $"\"{hostExePath}\" --minimized");
            }
            else
            {
                key?.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    private static void RegisterUninstallEntry(
        string installDir,
        string hostExePath,
        string uninstallExePath,
        string version)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(UninstallRegistryKey, writable: true);
            if (key == null) return;

            key.SetValue("DisplayName", "WEP Studio Host");
            key.SetValue("DisplayVersion", version);
            key.SetValue("Publisher", "WEP Remote");
            key.SetValue("InstallLocation", installDir);
            key.SetValue("DisplayIcon", hostExePath);
            key.SetValue("UninstallString", $"\"{uninstallExePath}\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        catch { }
    }

    private static void TryAddFirewallRule(string hostExePath)
    {
        try
        {
            using var del = Process.Start(new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = "advfirewall firewall delete rule name=\"WEP Studio Host\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
            del?.WaitForExit(2000);

            using var add = Process.Start(new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall add rule name=\"WEP Studio Host\" dir=in action=allow program=\"{hostExePath}\" enable=yes profile=any",
                CreateNoWindow = true,
                UseShellExecute = false
            });
            add?.WaitForExit(3000);
        }
        catch { }
    }

    private static void CreateShortcut(
        string shortcutPath,
        string targetPath,
        string workingDirectory,
        string arguments,
        string description)
    {
        try
        {
            var link = (IShellLinkW)new ShellLink();
            link.SetPath(targetPath);
            link.SetWorkingDirectory(workingDirectory);
            if (!string.IsNullOrEmpty(arguments)) link.SetArguments(arguments);
            link.SetDescription(description);
            link.SetIconLocation(targetPath, 0);

            var file = (IPersistFile)link;
            file.Save(shortcutPath, false);
        }
        catch { }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
