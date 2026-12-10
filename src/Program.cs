using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using System.Windows.Forms;

namespace AdbBuddy;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplicationContext());
    }
}

internal sealed class AppSettings
{
    public string TargetIp { get; set; } = "192.168.1.141";
    public string DeviceSerial { get; set; } = "";
    public string AdbPath { get; set; } = "";
    public string ScrcpyPath { get; set; } = "";
    public string MirrorArguments { get; set; } =
        "--gamepad=uhid" + Environment.NewLine +
        "--no-audio" + Environment.NewLine +
        "--no-mouse-hover" + Environment.NewLine +
        "--keep-active" + Environment.NewLine +
        "--background-color=000";
    public bool AutoConnect { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool ClipboardSyncEnabled { get; set; }
}

internal sealed record DiscoveredAdbService(string Instance, string Ip, int Port)
{
    public string Endpoint => $"{Ip}:{Port}";
    public string MdnsSerial => $"{Instance}._adb-tls-connect._tcp";
}

internal sealed record AdbDevice(string Serial, string State, string Details)
{
    public bool IsOnline => string.Equals(State, "device", StringComparison.OrdinalIgnoreCase);
    public bool LooksLikeUsb => !Serial.Contains(':')
                                && !Serial.Contains("_adb-tls-", StringComparison.OrdinalIgnoreCase)
                                && (Details.Contains("usb:", StringComparison.OrdinalIgnoreCase)
                                    || !Serial.Contains('.'));
}

internal sealed record ScrcpyTools(string ExecutablePath, string? NoConsoleScriptPath);

internal sealed class TrayApplicationContext : ApplicationContext
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(15);
    private const string ClipboardPackage = "com.aaaupo.adbhelper";
    private const string ClipboardActivity = "com.aaaupo.adbhelper/.ClipboardActivity";
    private const int MaxClipboardCharacters = 16000;

    private readonly string _appDirectory;
    private readonly string _settingsFile;
    private readonly string _logFile;
    private readonly NotifyIcon _trayIcon;
    private readonly TrayMenuOwnerWindow _trayMenuOwner;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly SemaphoreSlim _clipboardSendGate = new(1, 1);

    private AppSettings _settings;
    private string? _currentSerial;
    private string? _currentEndpoint;
    private string? _lastClipboardPushed;
    private string? _clipboardHelperSerial;
    private string? _clipboardScrcpySerial;
    private Process? _clipboardScrcpyProcess;
    private ClipboardWatcher? _clipboardWatcher;
    private QuickActionsForm? _quickActions;
    private string _statusText = "Starting…";
    private bool _nativeMenuOpen;
    private bool _isDisposed;

    public TrayApplicationContext()
    {
        _appDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AdbBuddy");
        Directory.CreateDirectory(_appDirectory);
        _settingsFile = Path.Combine(_appDirectory, "settings.json");
        _logFile = Path.Combine(_appDirectory, "adb-buddy.log");
        _settings = LoadSettings();

        _trayMenuOwner = new TrayMenuOwnerWindow();

        _trayIcon = new NotifyIcon
        {
            Icon = ShellIconLoader.Load(310) ?? (Icon)SystemIcons.Application.Clone(),
            Text = "ADB Buddy: starting",
            Visible = true
        };
        // Handle both clicks ourselves so the context menu can use an explicit
        // right-of-pointer position instead of the shell's edge-flipped tray placement.
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ShowQuickActions();
            else if (e.Button == MouseButtons.Right)
                ShowNativeContextMenu();
        };

        _timer = new System.Windows.Forms.Timer { Interval = 5000 };
        _timer.Tick += async (_, _) =>
        {
            if (_settings.AutoConnect || _settings.ClipboardSyncEnabled)
                await ScanAndConnectAsync(manual: false);
            if (_settings.ClipboardSyncEnabled)
                EnsureClipboardScrcpyRunning();
        };
        _timer.Start();

        Log("ADB Buddy started.");
        _ = ScanAndConnectAsync(manual: false);
        if (_settings.ClipboardSyncEnabled)
            _ = SetClipboardSyncAsync(true, saveSetting: false);
    }

    private AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsFile))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsFile));
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.MirrorArguments))
                        loaded.MirrorArguments = new AppSettings().MirrorArguments;
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"Could not load settings: {ex.Message}");
        }

        return new AppSettings();
    }

    private void SaveSettings()
    {
        try
        {
            File.WriteAllText(_settingsFile,
                JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Log($"Could not save settings: {ex.Message}");
            MessageBox.Show($"Could not save settings.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ScanAndConnectAsync(bool manual)
    {
        await _scanGate.WaitAsync();

        try
        {
            var adb = ResolveExecutable(_settings.AdbPath, "adb.exe");
            if (adb is null)
            {
                ClearCurrentDevice();
                SetStatus("ADB not found — set adb.exe path");
                if (manual)
                    MessageBox.Show("ADB was not found. Install Android SDK Platform-Tools or select adb.exe in Settings.",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var devicesResult = await RunProcessAsync(adb, new[] { "devices", "-l" }, ProcessTimeout);
            var devices = ParseDevices(devicesResult.StdOut);
            var mdnsService = await FindTargetServiceAsync(adb);

            var existing = ChooseConnectedDevice(devices, mdnsService);
            if (existing is not null)
            {
                SelectCurrentDevice(existing.Serial);
                _currentEndpoint = IsNetworkSerial(existing.Serial) ? existing.Serial : null;
                SetStatus(existing.LooksLikeUsb
                    ? $"Connected by USB: {existing.Serial}"
                    : $"Connected: {existing.Serial}");
                if (_settings.ClipboardSyncEnabled)
                {
                    var existingAdb = ResolveExecutable(_settings.AdbPath, "adb.exe");
                    if (existingAdb is not null)
                        await EnsureClipboardHelperInstalledAsync(existingAdb, existing.Serial);
                    EnsureClipboardScrcpyRunning();
                }
                return;
            }

            if (!string.IsNullOrWhiteSpace(_settings.DeviceSerial))
            {
                ClearCurrentDevice();
                SetStatus($"Waiting for device: {_settings.DeviceSerial}");
                if (manual)
                    MessageBox.Show($"The configured device serial is not connected:{Environment.NewLine}{_settings.DeviceSerial}",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (mdnsService is null)
            {
                ClearCurrentDevice();
                SetStatus("Waiting for ADB device / wireless debugging");
                if (manual)
                    MessageBox.Show(
                        "No connected ADB device and no _adb-tls-connect._tcp service were found." +
                        Environment.NewLine + Environment.NewLine +
                        "Connect the phone by USB, or enable Wireless debugging and check adb mdns services.",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            SetStatus($"Connecting to {mdnsService.Endpoint}…");
            var connectResult = await RunProcessAsync(adb,
                new[] { "connect", mdnsService.Endpoint }, ProcessTimeout);
            var verifyResult = await RunProcessAsync(adb, new[] { "devices", "-l" }, ProcessTimeout);
            var verified = ParseDevices(verifyResult.StdOut)
                .FirstOrDefault(d => d.IsOnline && IsMatchingServiceSerial(d.Serial, mdnsService));

            if (verified is not null)
            {
                SelectCurrentDevice(verified.Serial);
                _currentEndpoint = mdnsService.Endpoint;
                SetStatus($"Connected: {mdnsService.Endpoint}");
                Log($"Connected to {mdnsService.Endpoint}. {FirstUsefulLine(connectResult.StdOut, connectResult.StdErr)}");
                if (_settings.ClipboardSyncEnabled)
                {
                    await EnsureClipboardHelperInstalledAsync(adb, verified.Serial);
                    EnsureClipboardScrcpyRunning();
                }
            }
            else
            {
                ClearCurrentDevice();
                var reason = FirstUsefulLine(connectResult.StdErr, connectResult.StdOut, verifyResult.StdErr);
                SetStatus($"Connect failed: {mdnsService.Endpoint}");
                Log($"Connect to {mdnsService.Endpoint} did not appear in adb devices: {reason}");
                if (manual)
                    MessageBox.Show($"ADB did not connect to {mdnsService.Endpoint}.{Environment.NewLine}{Environment.NewLine}{reason}",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            ClearCurrentDevice();
            SetStatus("Error — open log in Settings");
            Log($"Scan error: {ex}");
            if (manual)
                MessageBox.Show(ex.Message, "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private void ClearCurrentDevice()
    {
        _currentSerial = null;
        _currentEndpoint = null;
        _lastClipboardPushed = null;
        _clipboardHelperSerial = null;
        StopClipboardScrcpy();
    }

    private void SelectCurrentDevice(string serial)
    {
        if (!string.Equals(_currentSerial, serial, StringComparison.OrdinalIgnoreCase))
        {
            _lastClipboardPushed = null;
            _clipboardHelperSerial = null;
            StopClipboardScrcpy();
        }
        _currentSerial = serial;
    }

    private async Task<DiscoveredAdbService?> FindTargetServiceAsync(string adb)
    {
        try
        {
            var result = await RunProcessAsync(adb, new[] { "mdns", "services" }, ProcessTimeout);
            if (result.ExitCode != 0)
            {
                Log($"adb mdns services failed ({result.ExitCode}): {FirstUsefulLine(result.StdErr, result.StdOut)}");
                return null;
            }
            return FindTargetService(result.StdOut, _settings.TargetIp);
        }
        catch (Exception ex)
        {
            Log($"Could not query ADB mDNS services: {ex.Message}");
            return null;
        }
    }

    private AdbDevice? ChooseConnectedDevice(IReadOnlyList<AdbDevice> devices, DiscoveredAdbService? service)
    {
        var online = devices.Where(d => d.IsOnline).ToList();
        if (online.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(_settings.DeviceSerial))
            return online.FirstOrDefault(d =>
                string.Equals(d.Serial, _settings.DeviceSerial.Trim(), StringComparison.OrdinalIgnoreCase));

        if (service is not null)
        {
            var serviceMatch = online.FirstOrDefault(d => IsMatchingServiceSerial(d.Serial, service));
            if (serviceMatch is not null)
                return serviceMatch;
        }

        if (!string.IsNullOrWhiteSpace(_settings.TargetIp))
        {
            var ipMatch = online.FirstOrDefault(d => SerialHasIp(d.Serial, _settings.TargetIp.Trim()));
            if (ipMatch is not null)
                return ipMatch;
        }

        var usb = online.FirstOrDefault(d => d.LooksLikeUsb);
        if (usb is not null)
            return usb;

        if (online.Count == 1)
            return online[0];

        Log("Multiple ADB devices are online; using the first. Set Device serial in Settings to pin a specific phone.");
        return online[0];
    }

    private static List<AdbDevice> ParseDevices(string output)
    {
        var result = new List<AdbDevice>();
        foreach (var line in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("List of devices attached", StringComparison.OrdinalIgnoreCase))
                continue;
            var columns = Regex.Split(trimmed, @"\s+");
            if (columns.Length >= 2)
                result.Add(new AdbDevice(columns[0], columns[1], string.Join(' ', columns.Skip(2))));
        }
        return result;
    }

    private static bool IsNetworkSerial(string serial) =>
        serial.Contains(':') || serial.Contains("_adb-tls-", StringComparison.OrdinalIgnoreCase);

    private static bool IsMatchingServiceSerial(string serial, DiscoveredAdbService service) =>
        string.Equals(serial, service.Endpoint, StringComparison.OrdinalIgnoreCase)
        || string.Equals(serial, service.MdnsSerial, StringComparison.OrdinalIgnoreCase)
        || serial.StartsWith(service.Instance + "._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase);

    private static bool SerialHasIp(string serial, string ip)
    {
        var match = Regex.Match(serial, @"^(?<ip>(?:\d{1,3}\.){3}\d{1,3}):\d{1,5}$");
        return match.Success && string.Equals(match.Groups["ip"].Value, ip, StringComparison.OrdinalIgnoreCase);
    }

    private async Task LaunchMirrorAsync()
    {
        try
        {
            await ScanAndConnectAsync(manual: true);
            if (string.IsNullOrWhiteSpace(_currentSerial))
                return;

            var tools = ResolveScrcpyTools();
            if (tools is null)
            {
                MessageBox.Show("scrcpy was not found. Set the path to scrcpy.exe or scrcpy-noconsole.vbs in Settings.",
                    "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var args = new List<string> { "--serial", _currentSerial };
            var customArgs = ParseCommandLine(_settings.MirrorArguments);
            for (var i = 0; i < customArgs.Count; i++)
            {
                var arg = customArgs[i];
                if (string.Equals(arg, "--serial", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "-s", StringComparison.OrdinalIgnoreCase))
                {
                    i++; // ADB Buddy controls the target serial.
                    continue;
                }

                if (arg.StartsWith("--serial=", StringComparison.OrdinalIgnoreCase))
                    continue;

                args.Add(arg);
            }

            var startInfo = CreateScrcpyStartInfo(tools, useNoConsoleScript: true);
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);

            Process.Start(startInfo);
            Log($"Started scrcpy mirror for {_currentSerial} with arguments: {string.Join(' ', args)}");
        }
        catch (Exception ex)
        {
            Log($"Could not launch scrcpy mirror: {ex}");
            MessageBox.Show($"Could not launch scrcpy.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task RunBrightnessAsync()
    {
        try
        {
            await ScanAndConnectAsync(manual: true);
            if (string.IsNullOrWhiteSpace(_currentSerial))
                return;

            var adb = ResolveExecutable(_settings.AdbPath, "adb.exe")
                      ?? throw new InvalidOperationException("adb.exe was not found.");

            var keyEvents = Enumerable.Repeat("220", 20).ToArray();
            await RunAdbForDeviceAsync(adb, _currentSerial,
                new[] { "shell", "input", "keyevent" }.Concat(keyEvents).ToArray());
            await RunAdbForDeviceAsync(adb, _currentSerial, new[] { "shell", "cmd", "statusbar", "expand-settings" });
            await Task.Delay(TimeSpan.FromSeconds(2));
            await RunAdbForDeviceAsync(adb, _currentSerial, new[] { "shell", "input", "tap", "50", "50" });
            Log($"Brightness quick action completed for {_currentSerial}.");
        }
        catch (Exception ex)
        {
            Log($"Brightness quick action failed: {ex}");
            MessageBox.Show($"The Brightness action failed.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task SetClipboardSyncAsync(bool enabled, bool saveSetting)
    {
        if (_isDisposed)
            return;

        if (!enabled)
        {
            _clipboardWatcher?.Dispose();
            _clipboardWatcher = null;
            StopClipboardScrcpy();
            _settings.ClipboardSyncEnabled = false;
            if (saveSetting)
                SaveSettings();
            SetStatus("Clipboard sync off");
            Log("Clipboard sync disabled.");
            return;
        }

        try
        {
            await ScanAndConnectAsync(manual: false);
            if (string.IsNullOrWhiteSpace(_currentSerial))
                throw new InvalidOperationException("Connect the phone by USB or enable Wireless debugging before enabling clipboard sync.");

            var adb = ResolveExecutable(_settings.AdbPath, "adb.exe")
                      ?? throw new InvalidOperationException("adb.exe was not found.");
            await EnsureClipboardHelperInstalledAsync(adb, _currentSerial);

            _settings.ClipboardSyncEnabled = true;
            if (saveSetting)
                SaveSettings();

            _clipboardWatcher ??= new ClipboardWatcher(HandleWindowsClipboardChangedAsync);
            EnsureClipboardScrcpyRunning();
            if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                await HandleWindowsClipboardChangedAsync(Clipboard.GetText(TextDataFormat.UnicodeText));
            SetStatus("Clipboard sync on");
            Log($"Clipboard sync enabled for {_currentSerial}. PC clipboard text is sent to Android; scrcpy handles phone-to-PC updates.");
        }
        catch (Exception ex)
        {
            _settings.ClipboardSyncEnabled = false;
            if (saveSetting)
                SaveSettings();
            _clipboardWatcher?.Dispose();
            _clipboardWatcher = null;
            StopClipboardScrcpy();
            Log($"Could not enable clipboard sync: {ex}");
            MessageBox.Show($"Could not enable clipboard sync.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task EnsureClipboardHelperInstalledAsync(string adb, string serial)
    {
        if (string.Equals(_clipboardHelperSerial, serial, StringComparison.OrdinalIgnoreCase))
            return;

        var check = await RunAdbForDeviceAsync(adb, serial, new[] { "shell", "pm", "path", ClipboardPackage });
        if (check.StdOut.Contains("package:", StringComparison.OrdinalIgnoreCase))
        {
            _clipboardHelperSerial = serial;
            return;
        }

        using var resource = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("AdbBuddy.Resources.AdbBuddyClipboard.apk");
        if (resource is null)
        {
            throw new InvalidOperationException(
                "This build does not include the Android clipboard helper. Download the latest AdbBuddy-win-x64 build from the repository Actions tab.");
        }

        var apkPath = Path.Combine(_appDirectory, "AdbBuddyClipboard.apk");
        using (var output = File.Create(apkPath))
            await resource.CopyToAsync(output);

        SetStatus("Installing clipboard helper…");
        var install = await RunProcessAsync(adb,
            new[] { "-s", serial, "install", "-r", "-t", apkPath },
            TimeSpan.FromSeconds(60));

        if (install.ExitCode != 0 || install.StdOut.Contains("Failure", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Android clipboard helper installation failed: {FirstUsefulLine(install.StdErr, install.StdOut)}");

        _clipboardHelperSerial = serial;
        Log($"Installed Android clipboard helper on {serial}.");
    }

    private void EnsureClipboardScrcpyRunning()
    {
        if (!_settings.ClipboardSyncEnabled || string.IsNullOrWhiteSpace(_currentSerial))
            return;
        if (_clipboardScrcpyProcess is { HasExited: false }
            && string.Equals(_clipboardScrcpySerial, _currentSerial, StringComparison.OrdinalIgnoreCase))
            return;

        StopClipboardScrcpy();
        try
        {
            _clipboardScrcpyProcess?.Dispose();
            _clipboardScrcpyProcess = null;

            var tools = ResolveScrcpyTools();
            if (tools is null)
            {
                Log("scrcpy was not found; PC-to-phone clipboard works, but phone-to-PC sync is unavailable.");
                return;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = tools.ExecutablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(tools.ExecutablePath) ?? AppContext.BaseDirectory
            };
            foreach (var arg in new[] { "--serial", _currentSerial, "--no-video", "--no-audio", "--no-window" })
                startInfo.ArgumentList.Add(arg);

            _clipboardScrcpyProcess = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Windows did not start scrcpy.");
            _clipboardScrcpySerial = _currentSerial;
            Log($"Started hidden clipboard scrcpy for {_currentSerial} (PID {_clipboardScrcpyProcess.Id}).");
        }
        catch (Exception ex)
        {
            Log($"Could not start hidden clipboard scrcpy: {ex}");
        }
    }

    private void StopClipboardScrcpy()
    {
        try
        {
            if (_clipboardScrcpyProcess is { HasExited: false })
                _clipboardScrcpyProcess.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Log($"Could not stop clipboard scrcpy: {ex.Message}");
        }
        finally
        {
            _clipboardScrcpyProcess?.Dispose();
            _clipboardScrcpyProcess = null;
            _clipboardScrcpySerial = null;
        }
    }

    private async Task HandleWindowsClipboardChangedAsync(string text)
    {
        if (!_settings.ClipboardSyncEnabled || string.IsNullOrEmpty(text))
            return;
        if (text.Length > MaxClipboardCharacters)
        {
            Log($"Skipped clipboard text ({text.Length} characters); limit is {MaxClipboardCharacters} characters.");
            return;
        }

        await _clipboardSendGate.WaitAsync();
        try
        {
            if (string.Equals(text, _lastClipboardPushed, StringComparison.Ordinal))
                return;

            if (string.IsNullOrWhiteSpace(_currentSerial))
                await ScanAndConnectAsync(manual: false);

            var serial = _currentSerial;
            if (string.IsNullOrWhiteSpace(serial))
                return;

            var adb = ResolveExecutable(_settings.AdbPath, "adb.exe");
            if (adb is null)
                return;

            var text64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
            var result = await RunAdbForDeviceAsync(adb, serial, new[]
            {
                "shell", "am", "start", "-W", "-n", ClipboardActivity, "--es", "text64", text64
            }, TimeSpan.FromSeconds(20));

            if (result.ExitCode == 0 && !result.StdOut.Contains("Error:", StringComparison.OrdinalIgnoreCase))
            {
                _lastClipboardPushed = text;
                Log($"Sent {text.Length} clipboard characters to {serial}.");
            }
            else
            {
                Log($"Android clipboard write failed for {serial}: {FirstUsefulLine(result.StdErr, result.StdOut)}");
            }
        }
        catch (Exception ex)
        {
            Log($"Clipboard sync error: {ex.Message}");
        }
        finally
        {
            _clipboardSendGate.Release();
        }
    }

    private static ProcessStartInfo CreateScrcpyStartInfo(ScrcpyTools tools, bool useNoConsoleScript)
    {
        if (useNoConsoleScript && !string.IsNullOrWhiteSpace(tools.NoConsoleScriptPath))
        {
            var wscript = Path.Combine(Environment.SystemDirectory, "wscript.exe");
            var info = new ProcessStartInfo
            {
                FileName = wscript,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(tools.NoConsoleScriptPath) ?? AppContext.BaseDirectory
            };
            info.ArgumentList.Add(tools.NoConsoleScriptPath);
            return info;
        }

        return new ProcessStartInfo
        {
            FileName = tools.ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(tools.ExecutablePath) ?? AppContext.BaseDirectory
        };
    }

    private ScrcpyTools? ResolveScrcpyTools()
    {
        string? configured = string.IsNullOrWhiteSpace(_settings.ScrcpyPath) ? null : _settings.ScrcpyPath.Trim();
        string? executable = null;
        string? script = null;

        if (configured is not null && File.Exists(configured))
        {
            if (string.Equals(Path.GetExtension(configured), ".vbs", StringComparison.OrdinalIgnoreCase))
            {
                script = configured;
                var siblingExe = Path.Combine(Path.GetDirectoryName(configured) ?? "", "scrcpy.exe");
                if (File.Exists(siblingExe))
                    executable = siblingExe;
            }
            else
            {
                executable = configured;
                var siblingScript = Path.Combine(Path.GetDirectoryName(configured) ?? "", "scrcpy-noconsole.vbs");
                if (File.Exists(siblingScript))
                    script = siblingScript;
            }
        }

        executable ??= FindOnPath("scrcpy.exe");
        if (executable is null || !File.Exists(executable))
            return null;

        if (script is null)
        {
            var siblingScript = Path.Combine(Path.GetDirectoryName(executable) ?? "", "scrcpy-noconsole.vbs");
            if (File.Exists(siblingScript))
                script = siblingScript;
        }

        return new ScrcpyTools(Path.GetFullPath(executable), script is null ? null : Path.GetFullPath(script));
    }

    private void ShowQuickActions()
    {
        if (_quickActions is { IsDisposed: false })
        {
            _quickActions.Activate();
            return;
        }

        _quickActions = new QuickActionsForm(RunBrightnessAsync, LaunchMirrorAsync);
        var cursor = Cursor.Position;
        var screen = Screen.FromPoint(cursor).WorkingArea;

        // Keep the previous vertical behavior: above the pointer, or below it
        // when there is not enough room. Only the horizontal position is centered.
        var x = cursor.X - (_quickActions.Width / 2);
        var y = cursor.Y - _quickActions.Height - 10;
        if (y < screen.Top)
            y = cursor.Y + 10;

        x = Math.Clamp(x, screen.Left, Math.Max(screen.Left, screen.Right - _quickActions.Width));
        y = Math.Clamp(y, screen.Top, Math.Max(screen.Top, screen.Bottom - _quickActions.Height));

        _quickActions.FormClosed += (_, _) => _quickActions = null;
        _quickActions.Location = new Point(x, y);
        _quickActions.Show();
        _quickActions.Activate();
    }

    private async void ShowNativeContextMenu()
    {
        if (_isDisposed || _nativeMenuOpen)
            return;

        _nativeMenuOpen = true;
        try
        {
            using var menu = new NativePopupMenu();
            menu.AddDisabledItem(_statusText);
            menu.AddSeparator();
            menu.AddItem(NativePopupMenu.ConnectNow, "Connect now");
            menu.AddItem(NativePopupMenu.AutoConnect, "Auto-connect", isChecked: _settings.AutoConnect);
            menu.AddSeparator();
            menu.AddItem(NativePopupMenu.Brightness, "Brightness");
            menu.AddItem(NativePopupMenu.StartMirror, "Start scrcpy mirror");
            menu.AddItem(NativePopupMenu.ClipboardSync, "Clipboard sync (PC ↔ phone)",
                isChecked: _settings.ClipboardSyncEnabled);
            menu.AddSeparator();
            menu.AddItem(NativePopupMenu.Settings, "Settings…");
            menu.AddItem(NativePopupMenu.Exit, "Exit");

            var cursor = Cursor.Position;
            var selectedCommand = menu.TrackAt(
                _trayMenuOwner.Handle,
                cursor.X + 6,
                cursor.Y - 6);

            switch (selectedCommand)
            {
                case NativePopupMenu.ConnectNow:
                    await ScanAndConnectAsync(manual: true);
                    break;
                case NativePopupMenu.AutoConnect:
                    _settings.AutoConnect = !_settings.AutoConnect;
                    SaveSettings();
                    if (_settings.AutoConnect)
                        await ScanAndConnectAsync(manual: false);
                    else
                        SetStatus("Auto-connect paused");
                    break;
                case NativePopupMenu.Brightness:
                    await RunBrightnessAsync();
                    break;
                case NativePopupMenu.StartMirror:
                    await LaunchMirrorAsync();
                    break;
                case NativePopupMenu.ClipboardSync:
                    await SetClipboardSyncAsync(!_settings.ClipboardSyncEnabled, saveSetting: true);
                    break;
                case NativePopupMenu.Settings:
                    ShowSettings();
                    break;
                case NativePopupMenu.Exit:
                    ExitThread();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log($"Could not display the native tray menu: {ex}");
            MessageBox.Show($"Could not display the tray menu.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _nativeMenuOpen = false;
        }
    }

    private void ShowSettings()
    {
        using var form = new SettingsForm(_settings, OpenLog);
        if (form.ShowDialog() != DialogResult.OK)
            return;

        var wasClipboardEnabled = _settings.ClipboardSyncEnabled;
        var wasStartupEnabled = _settings.StartWithWindows;
        var oldScrcpyPath = _settings.ScrcpyPath;

        _settings.TargetIp = form.TargetIp;
        _settings.DeviceSerial = form.DeviceSerial;
        _settings.AdbPath = form.AdbPath;
        _settings.ScrcpyPath = form.ScrcpyPath;
        _settings.MirrorArguments = form.MirrorArguments;
        _settings.StartWithWindows = form.StartWithWindows;
        SaveSettings();

        if (!string.Equals(oldScrcpyPath, _settings.ScrcpyPath, StringComparison.OrdinalIgnoreCase))
            StopClipboardScrcpy();

        if (wasStartupEnabled != _settings.StartWithWindows)
            SetRunAtStartup(_settings.StartWithWindows);

        if (wasClipboardEnabled != _settings.ClipboardSyncEnabled)
            _ = SetClipboardSyncAsync(_settings.ClipboardSyncEnabled, saveSetting: false);
        else
            _ = ScanAndConnectAsync(manual: false);
    }

    private void OpenLog()
    {
        try
        {
            if (!File.Exists(_logFile))
                File.WriteAllText(_logFile, "ADB Buddy log" + Environment.NewLine);
            Process.Start(new ProcessStartInfo("notepad.exe", _logFile) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SetStatus(string text)
    {
        if (_isDisposed)
            return;
        _statusText = text.Length > 80 ? text[..77] + "…" : text;
        var tooltip = "ADB Buddy: " + text;
        _trayIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
    }

    private void SetRunAtStartup(bool enabled)
    {
        const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true);
            if (key is null)
                throw new InvalidOperationException("Could not open the current-user startup registry key.");

            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe))
                    throw new InvalidOperationException("Cannot determine the current executable path.");
                key.SetValue("AdbBuddy", $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue("AdbBuddy", throwOnMissingValue: false);
            }
            Log($"Start with Windows set to {enabled}.");
        }
        catch (Exception ex)
        {
            Log($"Could not update startup setting: {ex.Message}");
            MessageBox.Show($"Could not change the Windows startup setting.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static string? ResolveExecutable(string configuredPath, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
            return Path.GetFullPath(configuredPath);

        var localSdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", fileName);
        if (File.Exists(localSdk))
            return localSdk;

        var userProfileSdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "Local", "Android", "Sdk", "platform-tools", fileName);
        if (File.Exists(userProfileSdk))
            return userProfileSdk;

        var onPath = FindOnPath(fileName);
        if (onPath is not null)
            return onPath;

        var besideApp = Path.Combine(AppContext.BaseDirectory, fileName);
        return File.Exists(besideApp) ? besideApp : null;
    }

    private static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var folder in path.Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(folder.Trim('"'), fileName);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }
        return null;
    }

    private static DiscoveredAdbService? FindTargetService(string output, string targetIp)
    {
        foreach (var line in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase))
                continue;

            var match = Regex.Match(line, @"(?<ip>(?:\d{1,3}\.){3}\d{1,3}):(?<port>\d{1,5})\s*$");
            if (!match.Success
                || !IPAddress.TryParse(match.Groups["ip"].Value, out var ip)
                || ip.AddressFamily != AddressFamily.InterNetwork)
                continue;

            var ipText = ip.ToString();
            if (!string.IsNullOrWhiteSpace(targetIp)
                && !string.Equals(ipText, targetIp.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            if (!int.TryParse(match.Groups["port"].Value, out var port) || port is < 1 or > 65535)
                continue;

            var prefix = line[..match.Index].Trim();
            var tokens = Regex.Split(prefix, @"\s+").Where(s => s.Length > 0).ToArray();
            var instance = tokens.FirstOrDefault(t => t.StartsWith("adb-", StringComparison.OrdinalIgnoreCase)
                                                       || t.StartsWith("studio-", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(instance))
                instance = prefix;
            return new DiscoveredAdbService(instance, ipText, port);
        }

        return null;
    }

    private static List<string> ParseCommandLine(string commandLine)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var escaped = false;

        foreach (var ch in commandLine ?? "")
        {
            if (escaped)
            {
                current.Append(ch);
                escaped = false;
                continue;
            }
            if (ch == '\\' && inQuotes)
            {
                escaped = true;
                continue;
            }
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    args.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(ch);
        }

        if (escaped)
            current.Append('\\');
        if (current.Length > 0)
            args.Add(current.ToString());
        return args;
    }

    private static async Task<ProcessResult> RunAdbForDeviceAsync(
        string adb, string serial, IEnumerable<string> arguments, TimeSpan? timeout = null)
    {
        return await RunProcessAsync(adb,
            new[] { "-s", serial }.Concat(arguments).ToArray(),
            timeout ?? ProcessTimeout);
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string executable, IEnumerable<string> arguments, TimeSpan timeout)
    {
        var args = arguments.ToArray();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory
        };
        foreach (var argument in args)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Could not start {executable}.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(executable)} {string.Join(' ', args)} timed out.");
        }

        return new ProcessResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string FirstUsefulLine(params string[] values)
    {
        foreach (var value in values)
        {
            var line = value.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .FirstOrDefault(s => s.Length > 0);
            if (line is not null)
                return line;
        }
        return "No additional details were returned.";
    }

    private void Log(string message)
    {
        try
        {
            File.AppendAllText(_logFile,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // Logging must never stop the tray app.
        }
    }

    protected override void ExitThreadCore()
    {
        _isDisposed = true;
        _timer.Stop();
        _timer.Dispose();
        _clipboardWatcher?.Dispose();
        _clipboardWatcher = null;
        StopClipboardScrcpy();
        _quickActions?.Close();
        _trayMenuOwner.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        Log("ADB Buddy exited.");
        base.ExitThreadCore();
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);
}

internal sealed class TrayMenuOwnerWindow : NativeWindow, IDisposable
{
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsVisible = 0x10000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const uint LwaAlpha = 0x00000002;
    private bool _disposed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(
        IntPtr hwnd, uint colorKey, byte alpha, uint flags);

    public TrayMenuOwnerWindow()
    {
        // A 1x1 fully transparent tool window gives TrackPopupMenuEx a real,
        // foreground-capable owner without creating any taskbar/Alt-Tab UI.
        var parameters = new CreateParams
        {
            Caption = "ADB Buddy native tray menu owner",
            X = 0,
            Y = 0,
            Width = 1,
            Height = 1,
            Style = WsPopup | WsVisible,
            ExStyle = WsExToolWindow | WsExLayered | WsExTransparent
        };
        CreateHandle(parameters);

        if (!SetLayeredWindowAttributes(Handle, 0, 0, LwaAlpha))
        {
            var error = Marshal.GetLastWin32Error();
            DestroyHandle();
            throw new InvalidOperationException(
                $"Could not initialize the invisible tray-menu owner window (Win32 error {error}).");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (Handle != IntPtr.Zero)
            DestroyHandle();
    }
}

internal sealed class NativePopupMenu : IDisposable
{
    private const uint MfString = 0x00000000;
    private const uint MfGrayed = 0x00000001;
    private const uint MfChecked = 0x00000008;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmBottomAlign = 0x0020;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCommand = 0x0100;
    private const uint TpmWorkArea = 0x10000;
    private const uint WmNull = 0x0000;

    public const uint ConnectNow = 1001;
    public const uint AutoConnect = 1002;
    public const uint Brightness = 1003;
    public const uint StartMirror = 1004;
    public const uint ClipboardSync = 1005;
    public const uint Settings = 1006;
    public const uint Exit = 1007;

    private readonly IntPtr _handle;
    private bool _disposed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool AppendMenu(
        IntPtr menu, uint flags, UIntPtr itemId, string? itemText);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "TrackPopupMenuEx", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(
        IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static extern bool PostMessage(
        IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);

    public NativePopupMenu()
    {
        _handle = CreatePopupMenu();
        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException(
                $"Windows could not create the tray menu (Win32 error {Marshal.GetLastWin32Error()}).");
    }

    public void AddItem(uint commandId, string text, bool isChecked = false)
    {
        var flags = MfString | (isChecked ? MfChecked : 0);
        Append(flags, commandId, text);
    }

    public void AddDisabledItem(string text) => Append(MfString | MfGrayed, 0, text);

    public void AddSeparator() => Append(MfSeparator, 0, null);

    public uint TrackAt(IntPtr owner, int x, int y)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (owner == IntPtr.Zero)
            throw new InvalidOperationException("The tray menu owner window is unavailable.");

        // Required Win32 notification-icon menu lifecycle:
        // foreground owner -> TrackPopupMenuEx -> post WM_NULL after it returns.
        if (!SetForegroundWindow(owner) && GetForegroundWindow() != owner)
            throw new InvalidOperationException("Windows did not activate the tray menu owner.");

        const uint flags = TpmRightButton | TpmBottomAlign |
                           TpmNoNotify | TpmReturnCommand | TpmWorkArea;
        var selected = TrackPopupMenuEx(_handle, flags, x, y, owner, IntPtr.Zero);

        if (!PostMessage(owner, WmNull, UIntPtr.Zero, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"Could not complete the tray menu activation cycle (Win32 error {error}).");
        }

        return selected;
    }

    private void Append(uint flags, uint commandId, string? text)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(NativePopupMenu));

        if (!AppendMenu(_handle, flags, new UIntPtr(commandId), text))
            throw new InvalidOperationException(
                $"Windows could not add a tray menu item (Win32 error {Marshal.GetLastWin32Error()}).");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_handle != IntPtr.Zero && !DestroyMenu(_handle))
            Debug.WriteLine($"DestroyMenu failed: {Marshal.GetLastWin32Error()}");
    }
}

internal sealed class ClipboardWatcher : NativeWindow, IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private readonly Func<string, Task> _callback;
    private readonly System.Windows.Forms.Timer _debounce;
    private bool _disposed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    public ClipboardWatcher(Func<string, Task> callback)
    {
        _callback = callback;
        _debounce = new System.Windows.Forms.Timer { Interval = 250 };
        _debounce.Tick += async (_, _) =>
        {
            _debounce.Stop();
            try
            {
                if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                {
                    var text = Clipboard.GetText(TextDataFormat.UnicodeText);
                    if (!string.IsNullOrEmpty(text))
                        await _callback(text);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Clipboard read failed: {ex.Message}");
            }
        };

        // This is a hidden top-level window, not a message-only HWND, so Windows
        // can deliver WM_CLIPBOARDUPDATE to the registered listener.
        CreateHandle(new CreateParams { Caption = "ADB Buddy clipboard listener" });
        if (!AddClipboardFormatListener(Handle))
        {
            var error = Marshal.GetLastWin32Error();
            DestroyHandle();
            _debounce.Dispose();
            throw new InvalidOperationException($"Could not register the Windows clipboard listener (error {error}).");
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmClipboardUpdate && !_disposed)
        {
            _debounce.Stop();
            _debounce.Start();
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _debounce.Stop();
        _debounce.Dispose();
        RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }
}

internal sealed class QuickActionsForm : Form
{
    public QuickActionsForm(Func<Task> brightnessAction, Func<Task> mirrorAction)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        ShowIcon = false;
        ControlBox = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = SystemColors.Control;
        Padding = new Padding(6);
        ClientSize = new Size(200, 108);

        // Equal-width columns center both actions symmetrically in the panel.
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = System.Windows.Forms.Padding.Empty,
            Margin = System.Windows.Forms.Padding.Empty
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        panel.Controls.Add(CreateActionButton("Brightness", 322, SystemIcons.Information, brightnessAction), 0, 0);
        panel.Controls.Add(CreateActionButton("Wi-Fi mirroring", 310, SystemIcons.Application, mirrorAction), 1, 0);
        Controls.Add(panel);

        Deactivate += (_, _) =>
        {
            if (IsDisposed || !IsHandleCreated)
                return;

            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed && !ContainsFocus)
                        Close();
                }));
            }
            catch (InvalidOperationException)
            {
                // The form was already closing as it lost activation.
            }
        };
    }

    private static Button CreateActionButton(string caption, int resourceId, Icon fallbackIcon, Func<Task> action)
    {
        using var icon = ShellIconLoader.Load(resourceId);
        using var sourceBitmap = (icon ?? fallbackIcon).ToBitmap();
        var button = new Button
        {
            Text = caption,
            Dock = DockStyle.Fill,
            Margin = new Padding(3, 4, 3, 4),
            FlatStyle = FlatStyle.Flat,
            TextImageRelation = TextImageRelation.ImageAboveText,
            ImageAlign = ContentAlignment.MiddleCenter,
            TextAlign = ContentAlignment.BottomCenter,
            Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 8.25f),
            Image = new Bitmap(sourceBitmap, new Size(32, 32))
        };
        button.FlatAppearance.BorderSize = 0;
        button.Click += async (_, _) =>
        {
            button.Enabled = false;
            try
            {
                await action();
            }
            finally
            {
                button.FindForm()?.Close();
            }
        };
        return button;
    }
}

internal sealed class SettingsForm : Form
{
    private readonly TextBox _ipText = new();
    private readonly TextBox _serialText = new();
    private readonly TextBox _adbText = new();
    private readonly TextBox _scrcpyText = new();
    private readonly TextBox _argumentsText = new();
    private readonly CheckBox _startupCheck = new();

    public string TargetIp => _ipText.Text.Trim();
    public string DeviceSerial => _serialText.Text.Trim();
    public string AdbPath => _adbText.Text.Trim();
    public string ScrcpyPath => _scrcpyText.Text.Trim();
    public string MirrorArguments => _argumentsText.Text;
    public bool StartWithWindows => _startupCheck.Checked;

    public SettingsForm(AppSettings settings, Action openLog)
    {
        Text = "ADB Buddy settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = true;
        ClientSize = new Size(720, 430);

        _ipText.Text = settings.TargetIp;
        _serialText.Text = settings.DeviceSerial;
        _adbText.Text = settings.AdbPath;
        _scrcpyText.Text = settings.ScrcpyPath;
        _argumentsText.Text = settings.MirrorArguments;
        _startupCheck.Text = "Start with Windows";
        _startupCheck.Checked = settings.StartWithWindows;
        _argumentsText.Multiline = true;
        _argumentsText.ScrollBars = ScrollBars.Vertical;
        _argumentsText.AcceptsReturn = true;
        _argumentsText.AcceptsTab = true;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 3,
            RowCount = 7
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        AddRow(layout, 0, "Phone IPv4 (optional)", _ipText);
        AddRow(layout, 1, "Device serial (optional)", _serialText);
        AddRow(layout, 2, "adb.exe (optional)", _adbText, "adb.exe");
        AddRow(layout, 3, "scrcpy.exe / no-console VBS", _scrcpyText, "scrcpy.exe");

        layout.Controls.Add(new Label
        {
            Text = "Mirror arguments (one per line or space-separated)",
            TextAlign = ContentAlignment.TopLeft,
            Dock = DockStyle.Fill,
            Padding = new Padding(0, 5, 0, 0)
        }, 0, 4);
        layout.Controls.Add(_argumentsText, 1, 4);
        layout.SetColumnSpan(_argumentsText, 2);

        var options = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };
        options.Controls.Add(_startupCheck);
        var logButton = new Button { Text = "View log", Width = 90, Height = 28 };
        logButton.Click += (_, _) => openLog();
        options.Controls.Add(logButton);
        layout.Controls.Add(options, 0, 5);
        layout.SetColumnSpan(options, 3);

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Fill
        };
        var ok = new Button { Text = "Save", DialogResult = System.Windows.Forms.DialogResult.OK, Width = 90 };
        var cancel = new Button { Text = "Cancel", DialogResult = System.Windows.Forms.DialogResult.Cancel, Width = 90 };
        ok.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(TargetIp)
                && (!IPAddress.TryParse(TargetIp, out var address) || address.AddressFamily != AddressFamily.InterNetwork))
            {
                MessageBox.Show("Enter a valid IPv4 address, or leave the field empty.",
                    "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = System.Windows.Forms.DialogResult.None;
            }
        };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        layout.Controls.Add(buttons, 0, 6);
        layout.SetColumnSpan(buttons, 3);

        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    private static void AddRow(TableLayoutPanel layout, int row, string labelText, TextBox textBox, string? expectedFile = null)
    {
        layout.Controls.Add(new Label
        {
            Text = labelText,
            TextAlign = ContentAlignment.MiddleLeft,
            Dock = DockStyle.Fill
        }, 0, row);
        layout.Controls.Add(textBox, 1, row);

        if (expectedFile is null)
        {
            layout.SetColumnSpan(textBox, 2);
            return;
        }

        var browse = new Button { Text = "Browse…", Dock = DockStyle.Fill };
        browse.Click += (_, _) => Browse(textBox, expectedFile);
        layout.Controls.Add(browse, 2, row);
    }

    private static void Browse(TextBox target, string expectedFile)
    {
        using var dialog = new OpenFileDialog
        {
            Filter = expectedFile == "scrcpy.exe"
                ? "scrcpy.exe or scrcpy-noconsole.vbs|scrcpy.exe;scrcpy-noconsole.vbs|Executable / script files|*.exe;*.vbs|All files (*.*)|*.*"
                : $"{expectedFile}|{expectedFile}|Executable files (*.exe)|*.exe|All files (*.*)|*.*",
            FileName = expectedFile,
            CheckFileExists = true,
            Title = $"Select {expectedFile}"
        };
        if (dialog.ShowDialog() == DialogResult.OK)
            target.Text = dialog.FileName;
    }
}

internal static class ShellIconLoader
{
    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint ExtractIconEx(string file, int iconIndex, [Out] IntPtr[] largeIcons, [Out] IntPtr[] smallIcons, uint iconCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    public static Icon? Load(int resourceId)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var candidates = new[]
        {
            Path.Combine(windows, "SystemResources", "shell32.dll.mun"),
            Path.Combine(Environment.SystemDirectory, "shell32.dll")
        };

        foreach (var candidate in candidates)
        {
            if (!File.Exists(candidate))
                continue;

            IntPtr[] large = { IntPtr.Zero };
            IntPtr[] small = { IntPtr.Zero };
            try
            {
                var count = ExtractIconEx(candidate, -Math.Abs(resourceId), large, small, 1);
                var handle = large[0] != IntPtr.Zero ? large[0] : small[0];
                if (count > 0 && handle != IntPtr.Zero)
                    return (Icon)Icon.FromHandle(handle).Clone();
            }
            catch
            {
                // Try the other shell resource container.
            }
            finally
            {
                if (large[0] != IntPtr.Zero)
                    DestroyIcon(large[0]);
                if (small[0] != IntPtr.Zero)
                    DestroyIcon(small[0]);
            }
        }

        return null;
    }
}
