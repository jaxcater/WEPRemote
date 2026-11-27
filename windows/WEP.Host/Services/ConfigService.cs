using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Win32;
using WEP.Host.Models;

namespace WEP.Host.Services;

public sealed class ConfigService : IDisposable
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegistryName = "WEPHost";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly object _saveLock = new();
    private IntPtr _powerRequestHandle = IntPtr.Zero;
    private DispatcherTimer? _keepAwakeTimer;

    public string AppDataFolder { get; }
    public string ConfigFilePath { get; }
    public string SessionsFolder { get; }
    public string BinFolder { get; }
    public string UpdatesFolder { get; }

    public HostConfig Current { get; private set; } = new();

    public event Action<HostConfig>? ConfigChanged;

    public ConfigService()
    {
        AppDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WEP");
        SessionsFolder = Path.Combine(AppDataFolder, "sessions");
        BinFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WEP", "bin");
        UpdatesFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WEP", "updates");
        ConfigFilePath = Path.Combine(AppDataFolder, "config.json");

        Directory.CreateDirectory(AppDataFolder);
        Directory.CreateDirectory(SessionsFolder);
        Directory.CreateDirectory(BinFolder);
        Directory.CreateDirectory(UpdatesFolder);

        Load();
    }

    public void Load()
    {
        if (File.Exists(ConfigFilePath))
        {
            try
            {
                var json = File.ReadAllText(ConfigFilePath);
                var loaded = JsonSerializer.Deserialize<HostConfig>(json, JsonOptions);
                if (loaded != null)
                {
                    Current = loaded;
                }
            }
            catch
            {
                Current = new HostConfig();
            }
        }

        var changed = false;
        if (string.IsNullOrWhiteSpace(Current.HostId))
        {
            Current.HostId = GenerateHex(12);
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(Current.RendezvousTopic))
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes("wep-host-topic-v1:" + Current.HostId));
            Current.RendezvousTopic = "wep-rvz-" + Convert.ToHexString(hash)[..24].ToLowerInvariant();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(Current.RendezvousSecret))
        {
            Current.RendezvousSecret = GenerateHex(32);
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(Current.AuthToken))
        {
            Current.AuthToken = GenerateToken();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(Current.AgyExecutablePath) || !File.Exists(Current.AgyExecutablePath))
        {
            Current.AgyExecutablePath = DetectAgyPath();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(Current.CodexExecutablePath) || !File.Exists(Current.CodexExecutablePath))
        {
            Current.CodexExecutablePath = DetectCodexPath();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(Current.CursorCliPath) || !File.Exists(Current.CursorCliPath))
        {
            Current.CursorCliPath = DetectCursorCliPath();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(Current.DefaultWorkspace) || !Directory.Exists(Current.DefaultWorkspace))
        {
            Current.DefaultWorkspace = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            changed = true;
        }

        if (Current.PinnedWorkspaces.Count == 0)
        {
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            foreach (var dir in candidates)
            {
                if (Directory.Exists(dir) && !Current.PinnedWorkspaces.Contains(dir, StringComparer.OrdinalIgnoreCase))
                {
                    Current.PinnedWorkspaces.Add(dir);
                }
            }
            changed = true;
        }

        if (changed || !File.Exists(ConfigFilePath))
        {
            Save();
        }

        ApplyKeepAwake(Current.KeepAwake);
        ApplyAutoStart(Current.AutoStartWithWindows);
    }

    public void Save()
    {
        lock (_saveLock)
        {
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(ConfigFilePath, json);
        }
        ConfigChanged?.Invoke(Current);
    }

    public string BindDevice(string deviceId, string deviceName)
    {
        lock (_saveLock)
        {
            Current.BoundDeviceId = deviceId.Trim();
            Current.BoundDeviceName = string.IsNullOrWhiteSpace(deviceName) ? "iPhone" : deviceName.Trim();
            if (string.IsNullOrWhiteSpace(Current.BoundDeviceSecret))
            {
                Current.BoundDeviceSecret = GenerateDeviceSecret();
            }
            Current.BoundAt = DateTimeOffset.UtcNow;
            if (string.IsNullOrWhiteSpace(Current.RendezvousSecret))
            {
                Current.RendezvousSecret = GenerateHex(32);
            }
        }
        Save();
        return Current.BoundDeviceSecret;
    }

    public void UnbindDevice(bool rotateToken = false)
    {
        lock (_saveLock)
        {
            Current.BoundDeviceId = string.Empty;
            Current.BoundDeviceName = string.Empty;
            Current.BoundDeviceSecret = string.Empty;
            Current.BoundAt = null;
            if (rotateToken)
            {
                Current.AuthToken = GenerateToken();
            }
        }
        Save();
    }

    public string RotateToken()
    {
        Current.AuthToken = GenerateToken();
        Save();
        return Current.AuthToken;
    }

    public void AddPinnedWorkspace(string path)
    {
        if (!Directory.Exists(path)) return;
        if (!Current.PinnedWorkspaces.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            Current.PinnedWorkspaces.Insert(0, path);
            if (Current.PinnedWorkspaces.Count > 15)
            {
                Current.PinnedWorkspaces.RemoveAt(Current.PinnedWorkspaces.Count - 1);
            }
            Save();
        }
    }

    public void ApplyKeepAwake(bool enabled)
    {
        try
        {
            SetThreadExecutionState(enabled
                ? EXECUTION_STATE.ES_CONTINUOUS | EXECUTION_STATE.ES_SYSTEM_REQUIRED | EXECUTION_STATE.ES_AWAYMODE_REQUIRED
                : EXECUTION_STATE.ES_CONTINUOUS);

            if (enabled)
            {
                if (_powerRequestHandle == IntPtr.Zero)
                {
                    var ctx = new POWER_REQUEST_CONTEXT
                    {
                        Version = 0, // POWER_REQUEST_CONTEXT_VERSION
                        Flags = 0x00000001, // POWER_REQUEST_CONTEXT_SIMPLE_STRING
                        SimpleReasonString = "WEP Studio Host 24/7 Remote Gateway"
                    };
                    _powerRequestHandle = PowerCreateRequest(ref ctx);
                }

                if (_powerRequestHandle != IntPtr.Zero)
                {
                    PowerSetRequest(_powerRequestHandle, PowerRequestType.PowerRequestSystemRequired);
                    PowerSetRequest(_powerRequestHandle, PowerRequestType.PowerRequestExecutionRequired);
                }

                var appDisp = System.Windows.Application.Current?.Dispatcher;
                if (appDisp != null)
                {
                    appDisp.InvokeAsync(() =>
                    {
                        if (_keepAwakeTimer == null)
                        {
                            _keepAwakeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
                            _keepAwakeTimer.Tick += (_, _) =>
                            {
                                try
                                {
                                    if (Current.KeepAwake)
                                    {
                                        SetThreadExecutionState(
                                            EXECUTION_STATE.ES_CONTINUOUS |
                                            EXECUTION_STATE.ES_SYSTEM_REQUIRED |
                                            EXECUTION_STATE.ES_AWAYMODE_REQUIRED);
                                    }
                                }
                                catch { }
                            };
                        }
                        _keepAwakeTimer.Start();
                    });
                }
            }
            else
            {
                _keepAwakeTimer?.Stop();
                if (_powerRequestHandle != IntPtr.Zero)
                {
                    PowerClearRequest(_powerRequestHandle, PowerRequestType.PowerRequestSystemRequired);
                    PowerClearRequest(_powerRequestHandle, PowerRequestType.PowerRequestExecutionRequired);
                }
            }
        }
        catch { }
    }

    public void ApplyAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
            if (key != null)
            {
                if (enabled)
                {
                    var exePath = Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(exePath))
                    {
                        key.SetValue(AppRegistryName, $"\"{exePath}\" --minimized");
                    }
                }
                else
                {
                    key.DeleteValue(AppRegistryName, throwOnMissingValue: false);
                }
            }

            if (!enabled)
            {
                var startupLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                    "WEP Host.lnk");
                if (File.Exists(startupLnk))
                {
                    File.Delete(startupLnk);
                }
            }
        }
        catch { }
    }

    public static string DetectAgyPath()
    {
        var userGeminiAgy = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "bin", "agy.exe");
        if (File.Exists(userGeminiAgy)) return userGeminiAgy;
        return FindOnPath("agy.exe") ?? userGeminiAgy;
    }

    public static string DetectCodexPath()
    {
        var extRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cursor", "extensions");
        if (Directory.Exists(extRoot))
        {
            var candidates = Directory.EnumerateDirectories(extRoot, "openai.chatgpt-*")
                .Where(d => !Path.GetFileName(d).StartsWith(".", StringComparison.Ordinal))
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase);

            foreach (var dir in candidates)
            {
                var exe = Path.Combine(dir, "bin", "windows-x86_64", "codex.exe");
                if (File.Exists(exe) && new FileInfo(exe).Length > 1024 * 1024)
                {
                    return exe;
                }
            }
        }

        return FindOnPath("codex.exe") ?? string.Empty;
    }

    public static string DetectCursorCliPath()
    {
        var localCmd = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "cursor", "resources", "app", "bin", "cursor.cmd");
        if (File.Exists(localCmd)) return localCmd;

        var localExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "cursor", "Cursor.exe");
        if (File.Exists(localExe)) return localExe;

        return FindOnPath("cursor.cmd") ?? FindOnPath("cursor.exe") ?? localCmd;
    }

    private static string? FindOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return "wep_" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string GenerateDeviceSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return "wepdev_" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string GenerateHex(int byteLength)
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(byteLength)).ToLowerInvariant();
    }

    public void Dispose()
    {
        try
        {
            _keepAwakeTimer?.Stop();
            if (_powerRequestHandle != IntPtr.Zero)
            {
                PowerClearRequest(_powerRequestHandle, PowerRequestType.PowerRequestSystemRequired);
                PowerClearRequest(_powerRequestHandle, PowerRequestType.PowerRequestExecutionRequired);
                CloseHandle(_powerRequestHandle);
                _powerRequestHandle = IntPtr.Zero;
            }
            SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS);
        }
        catch { }
    }

    [Flags]
    private enum EXECUTION_STATE : uint
    {
        ES_CONTINUOUS = 0x80000000,
        ES_SYSTEM_REQUIRED = 0x00000001,
        ES_AWAYMODE_REQUIRED = 0x00000040
    }

    private enum PowerRequestType
    {
        PowerRequestDisplayRequired = 0,
        PowerRequestSystemRequired = 1,
        PowerRequestAwayModeRequired = 2,
        PowerRequestExecutionRequired = 3
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct POWER_REQUEST_CONTEXT
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string SimpleReasonString;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern EXECUTION_STATE SetThreadExecutionState(EXECUTION_STATE esFlags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr PowerCreateRequest(ref POWER_REQUEST_CONTEXT Context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr PowerRequest, PowerRequestType RequestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr PowerRequest, PowerRequestType RequestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
