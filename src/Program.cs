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
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using System.Windows.Forms;

namespace AdbBuddy;

internal static class Program
{
    private const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    [STAThread]
    private static void Main(string[] args)
    {
        var command = args.FirstOrDefault()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(command))
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayApplicationContext());
            return;
        }

        AttachConsole(AttachParentProcess);
        if (command is "--help" or "-h" or "/?")
        {
            WriteConsole(CommandLineHelp);
            return;
        }

        if (command == "--set")
        {
            Environment.ExitCode = ApplyCommandLineSetting(args.Skip(1).ToArray());
            return;
        }

        if (command is "--status" or "--connect" or "--disconnect" or "--mirror"
            or "--brightness" or "--unlock")
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayApplicationContext(commandLineArguments: args));
            return;
        }

        WriteConsole($"Unknown command: {args[0]}{Environment.NewLine}{CommandLineHelp}");
        Environment.ExitCode = 2;
    }

    private static readonly string CommandLineHelp =
        "ADB Buddy command line:" + Environment.NewLine
        + "  AdbBuddy.exe                         Start the tray application" + Environment.NewLine
        + "  AdbBuddy.exe --status                Show ADB transports (does not connect)" + Environment.NewLine
        + "  AdbBuddy.exe --connect               Discover and connect to the configured phone" + Environment.NewLine
        + "  AdbBuddy.exe --disconnect            Disconnect matching Wi-Fi transports (never USB)" + Environment.NewLine
        + "  AdbBuddy.exe --mirror                Start scrcpy with saved arguments" + Environment.NewLine
        + "  AdbBuddy.exe --brightness            Run the Brightness action" + Environment.NewLine
        + "  AdbBuddy.exe --unlock                Send the saved PIN (no Enter)" + Environment.NewLine
        + "  AdbBuddy.exe --set NAME VALUE        Change a saved setting" + Environment.NewLine
        + "  --set names: ip, serial, adb, scrcpy, pin-delay, mirror-arguments, auto-connect, clipboard-sync, logging";

    private static int ApplyCommandLineSetting(string[] args)
    {
        if (args.Length != 2)
        {
            WriteConsole("Usage: AdbBuddy.exe --set NAME VALUE" + Environment.NewLine + CommandLineHelp);
            return 2;
        }

        var dataDirectory = Path.Combine(AppContext.BaseDirectory, "AdbBuddyData");
        Directory.CreateDirectory(dataDirectory);
        var settingsPath = Path.Combine(dataDirectory, "settings.json");
        var adjacentSettings = Path.Combine(AppContext.BaseDirectory, "settings.json");
        if (!File.Exists(settingsPath) && File.Exists(adjacentSettings))
            File.Copy(adjacentSettings, settingsPath, overwrite: false);
        var adjacentLog = Path.Combine(AppContext.BaseDirectory, "adb-buddy.log");
        var dataLog = Path.Combine(dataDirectory, "adb-buddy.log");
        if (!File.Exists(dataLog) && File.Exists(adjacentLog))
            File.Copy(adjacentLog, dataLog, overwrite: false);

        AppSettings settings;
        try
        {
            settings = File.Exists(settingsPath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsPath)) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex)
        {
            WriteConsole("Could not read settings: " + ex.Message);
            return 1;
        }

        var name = args[0].Trim().ToLowerInvariant();
        var value = args[1];
        switch (name)
        {
            case "ip": settings.TargetIp = value; break;
            case "serial": settings.DeviceSerial = value; break;
            case "adb": settings.AdbPath = value; break;
            case "scrcpy": settings.ScrcpyPath = value; break;
            case "pin-delay":
                if (!int.TryParse(value, out var delay) || delay is < 0 or > 10000)
                {
                    WriteConsole("pin-delay must be an integer from 0 to 10000.");
                    return 2;
                }
                settings.UnlockPinDelayMs = delay;
                break;
            case "mirror-arguments": settings.MirrorArguments = value; break;
            case "auto-connect":
                if (!TryParseOnOff(value, out var autoConnect))
                {
                    WriteConsole("auto-connect must be on or off.");
                    return 2;
                }
                settings.AutoConnect = autoConnect;
                break;
            case "clipboard-sync":
                if (!TryParseOnOff(value, out var clipboardSync))
                {
                    WriteConsole("clipboard-sync must be on or off.");
                    return 2;
                }
                settings.ClipboardSyncEnabled = clipboardSync;
                break;
            case "logging":
                if (!TryParseOnOff(value, out var logging))
                {
                    WriteConsole("logging must be on or off.");
                    return 2;
                }
                settings.EnableLogging = logging;
                break;
            default:
                WriteConsole($"Unknown setting '{name}'.");
                return 2;
        }

        try
        {
            var temporary = settingsPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, settingsPath, overwrite: true);
            WriteConsole($"Saved setting {name}.");
            return 0;
        }
        catch (Exception ex)
        {
            WriteConsole("Could not save settings: " + ex.Message);
            return 1;
        }
    }

    internal static bool TryParseOnOff(string value, out bool enabled)
    {
        if (string.Equals(value, "on", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
        {
            enabled = true;
            return true;
        }
        if (string.Equals(value, "off", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
        {
            enabled = false;
            return true;
        }
        enabled = false;
        return false;
    }

    internal static void WriteConsole(string message)
    {
        try
        {
            Console.WriteLine(message);
            Console.Out.Flush();
        }
        catch
        {
            // Start Menu shortcuts normally have no parent console.
        }
    }
}

internal sealed class AppSettings
{
    public string TargetIp { get; set; } = "192.168.1.141";
    public string DeviceSerial { get; set; } = "";
    public string AdbPath { get; set; } = "";
    public string ScrcpyPath { get; set; } = "";
    public string MirrorArguments { get; set; } =
        "--gamepad=uhid --no-audio --no-mouse-hover --keep-active --background-color=000";
    public bool AutoConnect { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool ClipboardSyncEnabled { get; set; }
    public string ShortcutModifier { get; set; } = "";
    public string EncryptedUnlockPin { get; set; } = "";
    public bool DisableUnlockButton { get; set; }
    public bool DisableBrightnessButton { get; set; }
    public bool DisableMirrorButton { get; set; }
    public bool DisableQuickActionsWidget { get; set; }
    public int UnlockPinDelayMs { get; set; } = 1500;
    public bool EnableLogging { get; set; } = true;
    public string UnlockDisplaySizeMode { get; set; } = "ip";
    public int ManualDisplayWidth { get; set; } = 1080;
    public int ManualDisplayHeight { get; set; } = 1920;
    public Dictionary<string, string> UnlockDisplaySizeCache { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
internal sealed record QuickActionDefinition(string Caption, string IconLibrary, int IconResourceId, Icon FallbackIcon, Func<Task> Action);

internal sealed class TrayApplicationContext : ApplicationContext
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AdbCandidateTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan AdbTransportProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AutoConnectIdleThreshold = TimeSpan.FromMinutes(1);
    private const long MaxLogFileBytes = 128 * 1024;
    private const int MaxLogMessageCharacters = 4000;
    private const string ClipboardPackage = "com.aaaupo.adbhelper";
    private const string ClipboardActivity = "com.aaaupo.adbhelper/.ClipboardActivity";
    private const int MaxClipboardCharacters = 16000;

    private readonly string _appDirectory;
    private readonly string _dataDirectory;
    private readonly string _settingsFile;
    private readonly string _logFile;
    private readonly NotifyIcon _trayIcon;
    private readonly TrayMenuOwnerWindow _trayMenuOwner;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly SemaphoreSlim _clipboardSendGate = new(1, 1);
    private readonly SemaphoreSlim _connectionHealthGate = new(1, 1);
    private readonly object _logLock = new();

    private AppSettings _settings;
    private readonly string[]? _commandLineArguments;
    private bool _lastUnlockSucceeded;
    private string? _currentSerial;
    private string? _currentEndpoint;
    private DateTime _lastUserActionUtc = DateTime.UtcNow;
    private string? _lastClipboardPushed;
    private string? _clipboardHelperSerial;
    private string? _clipboardScrcpySerial;
    private Process? _clipboardScrcpyProcess;
    private ClipboardWatcher? _clipboardWatcher;
    private QuickActionsForm? _quickActions;
    private SettingsForm? _settingsForm;
    private string _statusText = "Starting…";
    private bool _nativeMenuOpen;
    private bool _isDisposed;

    public TrayApplicationContext(string[]? commandLineArguments = null)
    {
        _commandLineArguments = commandLineArguments;
        _appDirectory = Path.GetFullPath(AppContext.BaseDirectory);
        _dataDirectory = Path.Combine(_appDirectory, "AdbBuddyData");
        Directory.CreateDirectory(_dataDirectory);
        _settingsFile = Path.Combine(_dataDirectory, "settings.json");
        _logFile = Path.Combine(_dataDirectory, "adb-buddy.log");

        CopyAdjacentLegacyFilesWithoutRemovingSources();
        _settings = LoadSettings();

        _trayMenuOwner = new TrayMenuOwnerWindow();

        var commandLineMode = _commandLineArguments is not null;
        _trayIcon = new NotifyIcon
        {
            Icon = ShellIconLoader.Load(310) ?? (Icon)SystemIcons.Application.Clone(),
            Text = "ADB Buddy: starting",
            Visible = !commandLineMode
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

        if (commandLineMode)
        {
            Log("ADB Buddy command-line operation started.");
            _ = RunCommandLineOperationAsync(_commandLineArguments!);
        }
        else
        {
            Log("ADB Buddy started.");
            if (_settings.ClipboardSyncEnabled)
            {
                _clipboardWatcher = new ClipboardWatcher(HandleWindowsClipboardChangedAsync);
                if (_settings.AutoConnect)
                {
                    SetStatus("Clipboard sync on — connecting…");
                    // Phone-to-PC clipboard updates need a live scrcpy channel.
                    // This is one startup discovery, never a polling loop.
                    _ = ScanAndConnectAsync(manual: false);
                }
                else
                {
                    SetStatus("Clipboard sync on — waiting for an existing ADB connection");
                }
            }
            else
            {
                SetStatus("Ready — waiting for an action");
            }
        }
    }

    private void CopyAdjacentLegacyFilesWithoutRemovingSources()
    {
        // ver8 stored settings and the active log beside the executable.
        // Copy them only when absent in the new folder; never touch AppData
        // and never move or delete the original files.
        foreach (var name in new[] { "settings.json", "adb-buddy.log" })
        {
            var source = Path.Combine(_appDirectory, name);
            var destination = Path.Combine(_dataDirectory, name);
            if (File.Exists(source) && !File.Exists(destination))
                File.Copy(source, destination, overwrite: false);
        }
    }

    private async Task RunCommandLineOperationAsync(string[] args)
    {
        await Task.Yield();
        var keepApplicationOpen = false;
        try
        {
            switch (args[0].Trim().ToLowerInvariant())
            {
                case "--status":
                    await PrintStatusAsync();
                    break;
                case "--connect":
                    await ScanAndConnectAsync(manual: false);
                    if (_currentSerial is null)
                    {
                        Program.WriteConsole("No device connected.");
                        Environment.ExitCode = 1;
                    }
                    else
                        Program.WriteConsole($"Connected: {_currentSerial}");
                    break;
                case "--disconnect":
                    await DisconnectConfiguredPhoneAsync();
                    break;
                case "--mirror":
                    await LaunchMirrorAsync();
                    if (Environment.ExitCode == 0 && !string.IsNullOrWhiteSpace(_currentSerial))
                        Program.WriteConsole("scrcpy launch requested.");
                    break;
                case "--brightness":
                    await RunBrightnessAsync();
                    if (Environment.ExitCode == 0)
                        Program.WriteConsole("Brightness action completed.");
                    break;
                case "--unlock":
                    await UnlockPhoneAsync();
                    Program.WriteConsole(_lastUnlockSucceeded ? "PIN digit events sent." : "Unlock failed; see diagnostic log.");
                    break;
                default:
                    throw new ArgumentException("Unknown command. Use --help.");
            }
        }
        catch (Exception ex)
        {
            Program.WriteConsole("ADB Buddy command failed: " + ex.Message);
            Environment.ExitCode = 1;
            keepApplicationOpen = false;
        }
        finally
        {
            if (!keepApplicationOpen)
                ExitThread();
        }
    }

    private async Task PrintStatusAsync()
    {
        Program.WriteConsole($"Auto-connect: {(_settings.AutoConnect ? "on" : "off")}");
        Program.WriteConsole($"Clipboard sync: {(_settings.ClipboardSyncEnabled ? "on" : "off")}");
        Program.WriteConsole($"Configured IP: {_settings.TargetIp}");
        var adb = ResolveExecutable(_settings.AdbPath, "adb.exe");
        if (adb is null)
        {
            Program.WriteConsole("ADB: not found");
            Environment.ExitCode = 1;
            return;
        }
        var result = await RunProcessAsync(adb, new[] { "devices", "-l" }, ProcessTimeout);
        Program.WriteConsole(result.StdOut.TrimEnd());
        Program.WriteConsole("Status is read-only; it does not initiate a connection.");
    }

    private async Task DisconnectConfiguredPhoneAsync()
    {
        var adb = ResolveExecutable(_settings.AdbPath, "adb.exe")
                  ?? throw new InvalidOperationException("adb.exe was not found.");
        var result = await RunProcessAsync(adb, new[] { "devices" }, ProcessTimeout);
        var targetIp = _settings.TargetIp?.Trim() ?? "";
        var configuredSerial = _settings.DeviceSerial?.Trim() ?? "";
        var hasTargetIp = IPAddress.TryParse(targetIp, out var parsedTargetIp)
            && parsedTargetIp.AddressFamily == AddressFamily.InterNetwork;
        if (!hasTargetIp && string.IsNullOrWhiteSpace(configuredSerial))
        {
            Program.WriteConsole("No target IP or serial is configured; refusing to disconnect unrelated Wi-Fi devices.");
            Environment.ExitCode = 2;
            return;
        }

        foreach (var device in ParseDevices(result.StdOut).Where(device =>
                     IsNetworkSerial(device.Serial)
                     && ((hasTargetIp && SerialHasIp(device.Serial, parsedTargetIp!.ToString()))
                         || (!string.IsNullOrWhiteSpace(configuredSerial)
                             && string.Equals(device.Serial, configuredSerial, StringComparison.OrdinalIgnoreCase)))))
            await DisconnectAdbEndpointAsync(adb, device.Serial);
        if (_currentSerial is not null && IsNetworkSerial(_currentSerial))
            ClearCurrentDevice();
        Program.WriteConsole("Disconnected matching Wi-Fi ADB transports. USB connections were left untouched.");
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

    private bool SaveSettings()
    {
        try
        {
            var temporaryFile = _settingsFile + ".tmp";
            File.WriteAllText(temporaryFile,
                JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(_settingsFile))
                File.Move(temporaryFile, _settingsFile, overwrite: true);
            else
                File.Move(temporaryFile, _settingsFile);
            return true;
        }
        catch (Exception ex)
        {
            Log($"Could not save settings: {ex.Message}");
            MessageBox.Show($"Could not save settings.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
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

            // Recovery strategy: preserve an already-online target transport first;
            // clear offline target transports; try every advertised mDNS endpoint with
            // verification; refresh discovery once. Do not restart the ADB server,
            // because that can interrupt a working USB or unrelated transport.
            var rejectedOnlineSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AdbDevice? existing = null;

            while (true)
            {
                var possible = ChooseConnectedDevice(
                    devices.Where(device => !rejectedOnlineSerials.Contains(device.Serial)).ToList());
                if (possible is null)
                    break;

                if (await VerifyAdbTransportReachableAsync(adb, possible.Serial, force: manual))
                {
                    existing = possible;
                    break;
                }

                Log($"ADB listed {possible.Serial} as online, but the device shell probe failed; treating the transport as stale.");
                rejectedOnlineSerials.Add(possible.Serial);
                if (IsNetworkSerial(possible.Serial))
                    await DisconnectAdbEndpointAsync(adb, possible.Serial);

                var refreshedDevices = await RunProcessAsync(adb,
                    new[] { "devices", "-l" }, ProcessTimeout);
                devices = ParseDevices(refreshedDevices.StdOut);
            }

            if (existing is not null)
            {
                SelectCurrentDevice(existing.Serial);
                _currentEndpoint = IsNetworkSerial(existing.Serial) ? existing.Serial : null;
                await DisconnectDuplicateNetworkTransportsAsync(adb, devices, existing.Serial);
                SetStatus(existing.LooksLikeUsb
                    ? $"Connected by USB: {existing.Serial}"
                    : $"Connected: {existing.Serial}");

                if (_settings.ClipboardSyncEnabled)
                {
                    await EnsureClipboardHelperInstalledAsync(adb, existing.Serial);
                    EnsureClipboardScrcpyRunning();
                }
                return;
            }

            ClearCurrentDevice();

            if (!string.IsNullOrWhiteSpace(_settings.DeviceSerial)
                && !TryCreateServiceFromEndpoint(_settings.DeviceSerial.Trim(), out _)
                && !_settings.DeviceSerial.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase))
            {
                SetStatus($"Waiting for device: {_settings.DeviceSerial}");
                if (manual)
                    MessageBox.Show($"The configured device serial is not connected:{Environment.NewLine}{_settings.DeviceSerial}",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            await DisconnectOfflineTargetConnectionsAsync(adb, devices);

            List<DiscoveredAdbService> candidates;
            string? configuredEndpointIp = null;
            if (!string.IsNullOrWhiteSpace(_settings.DeviceSerial)
                && TryCreateServiceFromEndpoint(_settings.DeviceSerial.Trim(), out var configuredEndpoint))
            {
                // A saved IP:port is tried first, but it is not the only possible
                // port. If stale, try every mDNS endpoint advertised for that IP.
                configuredEndpointIp = configuredEndpoint.Ip;
                candidates = new List<DiscoveredAdbService> { configuredEndpoint };
                foreach (var discovered in await FindTargetServicesAsync(adb, configuredEndpointIp))
                {
                    if (!candidates.Any(old => string.Equals(old.Endpoint, discovered.Endpoint,
                            StringComparison.OrdinalIgnoreCase)))
                        candidates.Add(discovered);
                }
            }
            else
            {
                candidates = await FindTargetServicesAsync(adb);
                if (!string.IsNullOrWhiteSpace(_settings.DeviceSerial)
                    && _settings.DeviceSerial.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase))
                {
                    candidates = candidates
                        .Where(service => IsMatchingServiceSerial(_settings.DeviceSerial.Trim(), service))
                        .ToList();
                }
            }

            if (candidates.Count == 0)
            {
                SetStatus("Waiting for ADB device / wireless debugging");
                if (manual)
                    MessageBox.Show(
                        "No connected ADB device and no matching _adb-tls-connect._tcp services were found." +
                        Environment.NewLine + Environment.NewLine +
                        "Connect the phone by USB, or enable Wireless debugging and check adb mdns services.",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var attemptedEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failures = new List<string>();

            for (var discoveryPass = 0; discoveryPass < 2; discoveryPass++)
            {
                if (discoveryPass == 1)
                {
                    var refreshed = await FindTargetServicesAsync(adb, configuredEndpointIp);
                    if (!string.IsNullOrWhiteSpace(_settings.DeviceSerial)
                        && _settings.DeviceSerial.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase))
                    {
                        refreshed = refreshed
                            .Where(service => IsMatchingServiceSerial(_settings.DeviceSerial.Trim(), service))
                            .ToList();
                    }

                    foreach (var service in refreshed)
                    {
                        if (!candidates.Any(old =>
                                string.Equals(old.Endpoint, service.Endpoint, StringComparison.OrdinalIgnoreCase)))
                            candidates.Add(service);
                    }
                }

                foreach (var service in candidates)
                {
                    if (!attemptedEndpoints.Add(service.Endpoint))
                        continue;

                    SetStatus($"Trying ADB endpoint {service.Endpoint}…");
                    Log($"Trying mDNS endpoint {service.Endpoint} (candidate {attemptedEndpoints.Count}).");

                    string connectReason;
                    try
                    {
                        var connectResult = await RunProcessAsync(adb,
                            new[] { "connect", service.Endpoint }, AdbCandidateTimeout);
                        connectReason = FirstUsefulLine(connectResult.StdOut, connectResult.StdErr);

                        var verifyResult = await RunProcessAsync(adb,
                            new[] { "devices", "-l" }, ProcessTimeout);
                        var verified = ParseDevices(verifyResult.StdOut)
                            .FirstOrDefault(device => device.IsOnline
                                && IsMatchingServiceSerial(device.Serial, service));

                        if (verified is not null
                            && !await VerifyAdbTransportReachableAsync(adb, verified.Serial, force: true))
                        {
                            connectReason = "ADB listed the endpoint online, but its device shell probe did not respond.";
                            verified = null;
                        }

                        if (verified is not null)
                        {
                            SelectCurrentDevice(verified.Serial);
                            _currentEndpoint = service.Endpoint;
                            await DisconnectDuplicateNetworkTransportsAsync(
                                adb, ParseDevices(verifyResult.StdOut), verified.Serial);

                            var finalDevices = await RunProcessAsync(adb,
                                new[] { "devices", "-l" }, ProcessTimeout);
                            var finalDevice = ParseDevices(finalDevices.StdOut)
                                .FirstOrDefault(device => device.IsOnline
                                    && IsMatchingServiceSerial(device.Serial, service));
                            if (finalDevice is null)
                                throw new InvalidOperationException(
                                    $"ADB reported {service.Endpoint} online, but it disappeared during duplicate cleanup.");

                            SelectCurrentDevice(finalDevice.Serial);
                            _currentEndpoint = service.Endpoint;
                            SetStatus($"Connected: {service.Endpoint}");
                            Log($"Connected to {service.Endpoint}. {connectReason}");
                            if (_settings.ClipboardSyncEnabled)
                            {
                                await EnsureClipboardHelperInstalledAsync(adb, finalDevice.Serial);
                                EnsureClipboardScrcpyRunning();
                            }
                            return;
                        }

                        connectReason = FirstUsefulLine(connectResult.StdErr, connectResult.StdOut,
                            verifyResult.StdErr, verifyResult.StdOut);
                    }
                    catch (Exception ex)
                    {
                        connectReason = ex.Message;
                    }

                    failures.Add($"{service.Endpoint}: {connectReason}");
                    Log($"ADB endpoint {service.Endpoint} failed verification: {connectReason}");
                    await DisconnectAdbEndpointAsync(adb, service.Endpoint);
                }
            }

            ClearCurrentDevice();
            var attemptedList = string.Join(Environment.NewLine, attemptedEndpoints.Select(endpoint => " • " + endpoint));
            var summary = failures.Count == 0
                ? "No reachable ADB mDNS endpoints remained after refreshing discovery."
                : string.Join(Environment.NewLine, failures.Take(6));

            SetStatus($"Could not connect — tried {attemptedEndpoints.Count} endpoint(s)");
            Log($"Could not connect after trying {attemptedEndpoints.Count} endpoint(s). {summary}");
            if (manual)
                MessageBox.Show(
                    "ADB Buddy tried every discovered endpoint for the configured phone but none became online." +
                    $"{Environment.NewLine}{Environment.NewLine}Tried:{Environment.NewLine}{attemptedList}" +
                    $"{Environment.NewLine}{Environment.NewLine}Last results:{Environment.NewLine}{summary}",
                    "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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

    private async Task<bool> VerifyAdbTransportReachableAsync(string adb, string serial, bool force = true)
    {
        try
        {
            var probe = await RunAdbForDeviceAsync(adb, serial,
                new[] { "shell", "echo", "ADB_BUDDY_PING" }, AdbTransportProbeTimeout);
            var reachable = probe.ExitCode == 0
                && probe.StdOut.Contains("ADB_BUDDY_PING", StringComparison.Ordinal);
            if (!reachable)
                Log($"ADB device probe failed for {serial}: {FirstUsefulLine(probe.StdErr, probe.StdOut)}");
            return reachable;
        }
        catch (Exception ex)
        {
            Log($"ADB device probe failed for {serial}: {ex.Message}");
            return false;
        }
    }

    private string? BeginUserAction()
    {
        var serial = _currentSerial;
        var now = DateTime.UtcNow;
        var shouldCheck = _settings.AutoConnect
            && !string.IsNullOrWhiteSpace(serial)
            && now - _lastUserActionUtc >= AutoConnectIdleThreshold;

        _lastUserActionUtc = now;
        if (shouldCheck && serial is not null)
        {
            // Queue the probe onto the UI message loop after this action has
            // returned control, so the existing-transport action starts first.
            var uiContext = SynchronizationContext.Current;
            if (uiContext is not null)
                uiContext.Post(state => { _ = CheckConnectionAfterIdleAsync(serial); }, null);
            else
                _ = CheckConnectionAfterIdleAsync(serial);
        }

        return serial;
    }

    private async Task<string?> GetDeviceForExplicitActionAsync()
    {
        var serial = BeginUserAction();
        if (!string.IsNullOrWhiteSpace(serial))
            return serial;

        if (!_settings.AutoConnect)
        {
            // Auto-connect off still permits an explicit action to reuse a
            // transport that ADB already has online. It never issues adb connect
            // or starts mDNS discovery in this path.
            var adbExisting = ResolveExecutable(_settings.AdbPath, "adb.exe");
            if (adbExisting is not null)
            {
                var listed = await RunProcessAsync(adbExisting, new[] { "devices", "-l" }, ProcessTimeout);
                var existing = ChooseConnectedDevice(ParseDevices(listed.StdOut));
                if (existing is not null)
                {
                    SelectCurrentDevice(existing.Serial);
                    _currentEndpoint = IsNetworkSerial(existing.Serial) ? existing.Serial : null;
                    SetStatus($"Using existing ADB connection: {existing.Serial}");
                    if (_settings.ClipboardSyncEnabled)
                    {
                        await EnsureClipboardHelperInstalledAsync(adbExisting, existing.Serial);
                        EnsureClipboardScrcpyRunning();
                    }
                    return existing.Serial;
                }
            }

            SetStatus("Not connected — Auto-connect is off");
            return null;
        }

        await ScanAndConnectAsync(manual: false);
        return _currentSerial;
    }

    private async Task CheckConnectionAfterIdleAsync(string expectedSerial)
    {
        if (!_settings.AutoConnect || !await _connectionHealthGate.WaitAsync(0))
            return;

        try
        {
            if (!_settings.AutoConnect
                || !string.Equals(_currentSerial, expectedSerial, StringComparison.OrdinalIgnoreCase))
                return;

            var adb = ResolveExecutable(_settings.AdbPath, "adb.exe");
            if (adb is null || !await VerifyAdbTransportReachableAsync(adb, expectedSerial))
            {
                if (!_settings.AutoConnect)
                    return;
                Log($"Connection {expectedSerial} failed the idle health check; starting recovery.");
                if (string.Equals(_currentSerial, expectedSerial, StringComparison.OrdinalIgnoreCase))
                    ClearCurrentDevice();
                if (_settings.AutoConnect)
                    await ScanAndConnectAsync(manual: false);
            }
            else
            {
                Log($"Connection {expectedSerial} passed the idle health check.");
            }
        }
        finally
        {
            _connectionHealthGate.Release();
        }
    }

    private async Task DisconnectOfflineTargetConnectionsAsync(string adb, IReadOnlyList<AdbDevice> devices)
    {
        if (!IPAddress.TryParse(_settings.TargetIp?.Trim(), out var targetAddress)
            || targetAddress.AddressFamily != AddressFamily.InterNetwork)
            return;

        foreach (var device in devices.Where(device =>
                     !device.IsOnline && SerialHasIp(device.Serial, targetAddress.ToString())))
            await DisconnectAdbEndpointAsync(adb, device.Serial);
    }

    private async Task DisconnectDuplicateNetworkTransportsAsync(
        string adb, IReadOnlyList<AdbDevice> devices, string keepSerial)
    {
        var targetIp = GetCurrentPhoneIp(keepSerial, _currentEndpoint, _settings.TargetIp);
        if (string.IsNullOrWhiteSpace(targetIp))
            return;

        foreach (var device in devices.Where(device =>
                     device.IsOnline
                     && IsNetworkSerial(device.Serial)
                     && SerialHasIp(device.Serial, targetIp)
                     && !string.Equals(device.Serial, keepSerial, StringComparison.OrdinalIgnoreCase)))
        {
            Log($"Disconnecting duplicate ADB transport {device.Serial}; keeping {keepSerial}.");
            await DisconnectAdbEndpointAsync(adb, device.Serial);
        }
    }

    private async Task DisconnectAdbEndpointAsync(string adb, string endpoint)
    {
        try
        {
            var result = await RunProcessAsync(adb,
                new[] { "disconnect", endpoint }, TimeSpan.FromSeconds(4));
            Log($"ADB disconnect {endpoint}: {FirstUsefulLine(result.StdOut, result.StdErr)}");
        }
        catch (Exception ex)
        {
            Log($"Could not disconnect stale ADB endpoint {endpoint}: {ex.Message}");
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

    private async Task<List<DiscoveredAdbService>> FindTargetServicesAsync(string adb, string? targetIpOverride = null)
    {
        try
        {
            var result = await RunProcessAsync(adb, new[] { "mdns", "services" }, ProcessTimeout);
            if (result.ExitCode != 0)
            {
                Log($"adb mdns services failed ({result.ExitCode}): {FirstUsefulLine(result.StdErr, result.StdOut)}");
                return new List<DiscoveredAdbService>();
            }

            var targetIp = string.IsNullOrWhiteSpace(targetIpOverride) ? _settings.TargetIp : targetIpOverride;
            var services = FindTargetServices(result.StdOut, targetIp);
            Log($"ADB mDNS returned {services.Count} matching endpoint(s): {string.Join(", ", services.Select(service => service.Endpoint))}");
            return services;
        }
        catch (Exception ex)
        {
            Log($"Could not query ADB mDNS services: {ex.Message}");
            return new List<DiscoveredAdbService>();
        }
    }

    private AdbDevice? ChooseConnectedDevice(IReadOnlyList<AdbDevice> devices)
    {
        var online = devices.Where(device => device.IsOnline).ToList();
        if (online.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(_settings.DeviceSerial))
        {
            var configured = online.FirstOrDefault(device =>
                string.Equals(device.Serial, _settings.DeviceSerial.Trim(), StringComparison.OrdinalIgnoreCase));
            if (configured is not null)
                return configured;
        }

        if (!string.IsNullOrWhiteSpace(_settings.TargetIp))
        {
            var ipMatches = online.Where(device => SerialHasIp(device.Serial, _settings.TargetIp.Trim())).ToList();
            if (ipMatches.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(_currentSerial))
                {
                    var currentIpMatch = ipMatches.FirstOrDefault(device =>
                        string.Equals(device.Serial, _currentSerial, StringComparison.OrdinalIgnoreCase));
                    if (currentIpMatch is not null)
                        return currentIpMatch;
                }

                if (ipMatches.Count > 1)
                    Log($"ADB lists {ipMatches.Count} online transports for {_settings.TargetIp}; retaining one and disconnecting duplicates.");
                return ipMatches[0];
            }
        }

        if (!string.IsNullOrWhiteSpace(_currentSerial))
        {
            var current = online.FirstOrDefault(device =>
                string.Equals(device.Serial, _currentSerial, StringComparison.OrdinalIgnoreCase));
            if (current is not null)
                return current;
        }

        var usb = online.FirstOrDefault(device => device.LooksLikeUsb);
        if (usb is not null)
            return usb;

        if (online.Count == 1)
            return online[0];

        Log("Multiple unrelated ADB devices are online; using the first. Set Device serial in Settings to select one explicitly.");
        return online[0];
    }

    private static List<DiscoveredAdbService> FindTargetServices(string output, string targetIp)
    {
        var result = new List<DiscoveredAdbService>();
        var seenEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

            var endpoint = $"{ipText}:{port}";
            if (!seenEndpoints.Add(endpoint))
                continue;

            var prefix = line[..match.Index].Trim();
            var tokens = Regex.Split(prefix, @"\s+").Where(token => token.Length > 0).ToArray();
            var instance = tokens.FirstOrDefault(token =>
                token.StartsWith("adb-", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("studio-", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(instance))
                instance = prefix;

            result.Add(new DiscoveredAdbService(instance, ipText, port));
        }

        return result;
    }

    private static bool TryCreateServiceFromEndpoint(string endpoint, out DiscoveredAdbService service)
    {
        service = null!;
        var match = Regex.Match(endpoint.Trim(),
            @"^(?<ip>(?:\d{1,3}\.){3}\d{1,3}):(?<port>\d{1,5})$");
        if (!match.Success
            || !IPAddress.TryParse(match.Groups["ip"].Value, out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork
            || !int.TryParse(match.Groups["port"].Value, out var port)
            || port is < 1 or > 65535)
            return false;

        service = new DiscoveredAdbService("configured", ip.ToString(), port);
        return true;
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
            var serial = await GetDeviceForExplicitActionAsync();
            if (string.IsNullOrWhiteSpace(serial))
            {
                if (_commandLineArguments is not null)
                {
                    Program.WriteConsole("No ADB device is connected. Use --connect or enable Auto-connect.");
                    Environment.ExitCode = 1;
                }
                else
                    MessageBox.Show("No ADB device is connected. Use Connect now, or enable Auto-connect.",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var tools = ResolveScrcpyTools();
            if (tools is null)
            {
                const string message = "scrcpy was not found. Set the path to scrcpy.exe or scrcpy-noconsole.vbs in Settings.";
                if (_commandLineArguments is not null)
                {
                    Program.WriteConsole(message);
                    Environment.ExitCode = 1;
                }
                else
                    MessageBox.Show(message, "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var args = new List<string> { "--serial", serial };
            var customArgs = ParseCommandLine(_settings.MirrorArguments);
            var shortcutModifier = _settings.ShortcutModifier?.Trim() ?? "";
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

                if (!string.IsNullOrWhiteSpace(shortcutModifier)
                    && string.Equals(arg, "--shortcut-mod", StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(shortcutModifier)
                    && arg.StartsWith("--shortcut-mod=", StringComparison.OrdinalIgnoreCase))
                    continue;

                args.Add(arg);
            }

            if (!string.IsNullOrWhiteSpace(shortcutModifier))
                args.Add("--shortcut-mod=" + shortcutModifier);

            var startInfo = CreateScrcpyStartInfo(tools, useNoConsoleScript: true);
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);

            Process.Start(startInfo);
            Log($"Started scrcpy mirror for {serial} with arguments: {string.Join(' ', args)}");
        }
        catch (Exception ex)
        {
            Log($"Could not launch scrcpy mirror: {ex}");
            if (_commandLineArguments is not null)
            {
                Program.WriteConsole("Could not launch scrcpy: " + ex.Message);
                Environment.ExitCode = 1;
            }
            else
                MessageBox.Show($"Could not launch scrcpy.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                    "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task UnlockPhoneAsync()
    {
        _lastUnlockSucceeded = false;
        if (string.IsNullOrWhiteSpace(_settings.EncryptedUnlockPin))
        {
            if (_commandLineArguments is not null)
            {
                Program.WriteConsole("No phone unlock PIN is saved. Set it in Settings first.");
                Environment.ExitCode = 1;
            }
            else
            {
                MessageBox.Show("No phone unlock PIN is saved. Set it in Settings first.",
                    "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                ShowSettings();
            }
            return;
        }

        char[]? pin = null;
        try
        {
            var serial = await GetDeviceForExplicitActionAsync();
            if (string.IsNullOrWhiteSpace(serial))
            {
                if (_commandLineArguments is null)
                    MessageBox.Show("No ADB device is connected. Use Connect now, or enable Auto-connect.",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else
                    Environment.ExitCode = 1;
                return;
            }

            pin = PinProtector.Unprotect(_settings.EncryptedUnlockPin);
            if (pin.Length is < 4 or > 16 || pin.Any(ch => ch is < '0' or > '9'))
                throw new InvalidOperationException("The saved PIN is invalid. Set it again in Settings.");

            var adb = ResolveExecutable(_settings.AdbPath, "adb.exe")
                      ?? throw new InvalidOperationException("adb.exe was not found.");

            SetStatus("Preparing phone unlock…");
            Log($"Unlock requested for {serial}.");

            // This action is intended after mirroring has already woken the display.
            // Do not send a wake key event here.
            var (width, height, cacheDescription) =
                await ResolveUnlockDisplaySizeAsync(adb, serial);

            var swipeX = Math.Clamp((int)Math.Round(width * 0.75), 1, width - 1);
            var startY = Math.Max(1, (int)Math.Round(height * 0.9375));
            var swipeDistance = (int)Math.Round(height * 0.46875);
            var endY = Math.Clamp(startY - swipeDistance, 1, height - 1);

            SetStatus("Swiping to PIN keypad…");
            Log($"Unlock swipe using {width}x{height} at X={swipeX}, Y={startY}→{endY} ({cacheDescription}).");

            var swipeResult = await RunAdbForDeviceAsync(adb, serial,
                new[] { "shell", "input", "swipe", swipeX.ToString(), startY.ToString(),
                    swipeX.ToString(), endY.ToString(), "50" });
            EnsureAdbOperationSucceeded(swipeResult, "Could not swipe to the phone PIN screen");
            Log("Unlock swipe command completed.");

            var keypadDelayMs = Math.Clamp(_settings.UnlockPinDelayMs, 0, 10000);
            if (keypadDelayMs > 0)
            {
                SetStatus($"Waiting {keypadDelayMs} ms for PIN keypad…");
                await Task.Delay(keypadDelayMs);
            }
            else
            {
                Log("PIN keypad delay is 0 ms; sending digits immediately after the swipe command.");
            }

            // Android keycodes 7..16 map to digits 0..9. No Enter key is sent.
            var keyEvents = new List<string> { "shell", "input", "keyevent" };
            foreach (var digit in pin)
                keyEvents.Add((7 + (digit - '0')).ToString());

            SetStatus("Sending PIN digits…");
            var keyResult = await RunAdbForDeviceAsync(adb, serial, keyEvents);
            EnsureAdbOperationSucceeded(keyResult, "Could not inject the phone PIN key events");

            SetStatus("Phone unlock completed");
            _lastUnlockSucceeded = true;
            Log($"Phone PIN digit events sent to {serial} (no Enter key).");
        }
        catch (Exception ex)
        {
            SetStatus("Phone unlock failed — see log");
            Log($"Phone unlock failed: {ex.Message}");
            if (_commandLineArguments is not null)
            {
                Program.WriteConsole("Unlock failed: " + ex.Message);
                Environment.ExitCode = 1;
            }
            else
                MessageBox.Show($"Could not send the phone unlock sequence.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                    "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (pin is not null)
                Array.Clear(pin, 0, pin.Length);
        }
    }

    private async Task<(int Width, int Height, string CacheDescription)> ResolveUnlockDisplaySizeAsync(
        string adb, string serial)
    {
        var mode = (_settings.UnlockDisplaySizeMode ?? "ip").Trim().ToLowerInvariant();

        if (mode == "manual")
        {
            if (!IsValidDisplaySize(_settings.ManualDisplayWidth, _settings.ManualDisplayHeight))
                throw new InvalidOperationException("The manual display dimensions are invalid. Set them in Settings.");

            return (_settings.ManualDisplayWidth, _settings.ManualDisplayHeight, "manual dimensions");
        }

        string cacheKey;
        if (mode == "serial")
        {
            cacheKey = "serial:" + serial.Trim().ToLowerInvariant();
        }
        else
        {
            var ip = GetCurrentPhoneIp(serial, _currentEndpoint, _settings.TargetIp);
            if (string.IsNullOrWhiteSpace(ip))
            {
                throw new InvalidOperationException(
                    "Cannot determine the phone's IPv4 address for display-size caching. " +
                    "Set Phone IPv4 address in Settings, or choose 'Per device serial' or 'Manual dimensions'.");
            }

            // Do not include the ADB TCP port in this cache key.
            cacheKey = "ip:" + ip;
        }

        _settings.UnlockDisplaySizeCache ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_settings.UnlockDisplaySizeCache.TryGetValue(cacheKey, out var cached)
            && TryParseDisplaySize(cached, out var cachedWidth, out var cachedHeight))
        {
            Log($"Using cached phone display dimensions {cachedWidth}x{cachedHeight} for {cacheKey}.");
            return (cachedWidth, cachedHeight, cacheKey + " (cached)");
        }

        // Query wm size only the first time this IP/serial is encountered.
        var sizeResult = await RunAdbForDeviceAsync(adb, serial, new[] { "shell", "wm", "size" });
        EnsureAdbOperationSucceeded(sizeResult, "Could not read the phone display size");
        if (!TryParseDisplaySize(sizeResult.StdOut, out var width, out var height))
        {
            throw new InvalidOperationException(
                "Android did not return a readable display size. Choose Manual dimensions in Settings, " +
                "or check the ADB connection and try again.");
        }

        _settings.UnlockDisplaySizeCache[cacheKey] = $"{width}x{height}";
        if (!SaveSettings())
        {
            _settings.UnlockDisplaySizeCache.Remove(cacheKey);
            throw new InvalidOperationException("Could not save the display-size cache. Check the settings file permissions and try again.");
        }

        Log($"Cached phone display dimensions {width}x{height} for {cacheKey}.");
        return (width, height, cacheKey + " (newly cached)");
    }

    private static string? GetCurrentPhoneIp(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var value = candidate.Trim();
            if (IPAddress.TryParse(value, out var directAddress)
                && directAddress.AddressFamily == AddressFamily.InterNetwork)
                return directAddress.ToString();

            var match = Regex.Match(value,
                @"^(?<ip>(?:\d{1,3}\.){3}\d{1,3})(?::\d{1,5})?$");
            if (match.Success
                && IPAddress.TryParse(match.Groups["ip"].Value, out var address)
                && address.AddressFamily == AddressFamily.InterNetwork)
                return address.ToString();
        }

        return null;
    }

    private static bool IsValidDisplaySize(int width, int height) =>
        width is >= 100 and <= 20000 && height is >= 100 and <= 20000;

    private static bool TryParseDisplaySize(string output, out int width, out int height)
    {
        width = 0;
        height = 0;
        var matches = Regex.Matches(output ?? "",
            @"(?:(?:Physical|Override)\s+size:\s*)?(?<width>\d+)x(?<height>\d+)",
            RegexOptions.IgnoreCase);
        if (matches.Count == 0)
            return false;

        // Android can report both Physical and Override; the last is active.
        var match = matches[matches.Count - 1];
        return int.TryParse(match.Groups["width"].Value, out width)
            && int.TryParse(match.Groups["height"].Value, out height)
            && IsValidDisplaySize(width, height);
    }

    private static void EnsureAdbOperationSucceeded(ProcessResult result, string operation)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{operation}: {FirstUsefulLine(result.StdErr, result.StdOut)}");
    }

    private async Task RunBrightnessAsync()
    {
        try
        {
            var serial = await GetDeviceForExplicitActionAsync();
            if (string.IsNullOrWhiteSpace(serial))
            {
                if (_commandLineArguments is not null)
                {
                    Program.WriteConsole("No ADB device is connected. Use --connect or enable Auto-connect.");
                    Environment.ExitCode = 1;
                }
                else
                    MessageBox.Show("No ADB device is connected. Use Connect now, or enable Auto-connect.",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var adb = ResolveExecutable(_settings.AdbPath, "adb.exe")
                      ?? throw new InvalidOperationException("adb.exe was not found.");

            var keyEvents = Enumerable.Repeat("220", 20).ToArray();
            await RunAdbForDeviceAsync(adb, serial,
                new[] { "shell", "input", "keyevent" }.Concat(keyEvents).ToArray());
            await RunAdbForDeviceAsync(adb, serial, new[] { "shell", "cmd", "statusbar", "expand-settings" });
            await Task.Delay(TimeSpan.FromSeconds(2));
            await RunAdbForDeviceAsync(adb, serial, new[] { "shell", "input", "tap", "50", "50" });
            Log($"Brightness quick action completed for {serial}.");
        }
        catch (Exception ex)
        {
            Log($"Brightness quick action failed: {ex}");
            if (_commandLineArguments is not null)
            {
                Program.WriteConsole("Brightness failed: " + ex.Message);
                Environment.ExitCode = 1;
            }
            else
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
            if (_commandLineArguments is not null)
            {
                Program.WriteConsole("Clipboard sync failed: " + ex.Message);
                Environment.ExitCode = 1;
            }
            else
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

        Directory.CreateDirectory(_dataDirectory);
        var apkPath = Path.Combine(_dataDirectory, "AdbBuddyClipboard.apk");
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

            var serial = await GetDeviceForExplicitActionAsync();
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

        if (configured is not null && Directory.Exists(configured))
        {
            var folder = Path.GetFullPath(configured);
            var folderExe = Path.Combine(folder, "scrcpy.exe");
            var folderScript = Path.Combine(folder, "scrcpy-noconsole.vbs");
            if (File.Exists(folderExe))
            {
                executable = folderExe;
                if (File.Exists(folderScript))
                    script = folderScript;
            }
        }
        else if (configured is not null && File.Exists(configured))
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
        if (_settings.DisableQuickActionsWidget)
            return;

        if (_quickActions is { IsDisposed: false })
        {
            _quickActions.Activate();
            return;
        }

        var actions = new List<QuickActionDefinition>();
        if (!_settings.DisableBrightnessButton)
            actions.Add(new QuickActionDefinition("Brightness", "shell32.dll", 322, SystemIcons.Information, RunBrightnessAsync));
        if (!_settings.DisableMirrorButton)
            actions.Add(new QuickActionDefinition("Wi-Fi mirroring", "shell32.dll", 310, SystemIcons.Application, LaunchMirrorAsync));
        if (!_settings.DisableUnlockButton)
            actions.Add(new QuickActionDefinition("Unlock", "imageres.dll", 82, SystemIcons.Shield, UnlockPhoneAsync));

        if (actions.Count == 0)
            return;

        _quickActions = new QuickActionsForm(actions);
        var cursor = Cursor.Position;
        var screen = Screen.FromPoint(cursor);
        int x;
        int y;

        if (TrayOverflowPositioning.TryGetBounds(cursor, out var overflowBounds))
        {
            // The overflow flyout already occupies the space above the taskbar.
            // Put the widget beside it, aligned to the clicked hidden tray icon.
            var location = TaskbarPositioning.GetOverflowWidgetLocation(
                screen, cursor, overflowBounds, _quickActions.Size);
            x = location.X;
            y = location.Y;
        }
        else
        {
            // Preserve horizontal centering for the regular notification area;
            // compute the vertical anchor from fresh per-monitor taskbar data.
            var monitor = TaskbarPositioning.GetMonitorBounds(screen, cursor);
            x = cursor.X - (_quickActions.Width / 2);
            y = TaskbarPositioning.GetWidgetTop(screen, cursor, _quickActions.Height);
            x = Math.Clamp(x, monitor.Left, Math.Max(monitor.Left, monitor.Right - _quickActions.Width));
        }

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
        RegisterContextMenuConnectionAction();
        try
        {
            using var menu = new NativePopupMenu();
            menu.AddDisabledItem(GetConnectionMenuStatus());
            menu.AddSeparator();
            menu.AddItem(NativePopupMenu.ConnectNow, "Connect now");
            menu.AddItem(NativePopupMenu.AutoConnect, "Auto-connect", isChecked: _settings.AutoConnect);
            menu.AddSeparator();
            menu.AddItem(NativePopupMenu.StartMirror, "Start scrcpy mirror");
            menu.AddItem(NativePopupMenu.Brightness, "Brightness");
            menu.AddItem(NativePopupMenu.UnlockPhone, "Unlock phone");
            menu.AddItem(NativePopupMenu.ClipboardSync, "Clipboard sync (PC ↔ phone)",
                isChecked: _settings.ClipboardSyncEnabled);
            menu.AddSeparator();
            menu.AddItem(NativePopupMenu.Settings, "Settings…");
            menu.AddItem(NativePopupMenu.Exit, "Exit");

            var cursor = Cursor.Position;
            var screen = Screen.FromPoint(cursor);
            var menuHeightEstimate = SystemInformation.MenuHeight * 12;
            var menuBottomY = TaskbarPositioning.GetMenuBottomY(screen, cursor, menuHeightEstimate);
            var menuAnchorX = cursor.X + 6;
            var alignMenuRight = false;

            // When the icon is inside Windows' hidden-icons flyout, place the
            // menu beside that flyout and vertically beside the clicked icon.
            // For the normal notification area, retain the established X position
            // and taskbar-relative Y placement.
            if (TrayOverflowPositioning.TryGetBounds(cursor, out var overflowBounds))
            {
                menuBottomY = TaskbarPositioning.GetMenuBottomNearPoint(
                    screen, cursor, menuHeightEstimate);
                var overflowAnchor = TaskbarPositioning.GetOverflowMenuAnchor(
                    screen, cursor, overflowBounds, estimatedMenuWidth: 280);
                menuAnchorX = overflowAnchor.X;
                alignMenuRight = overflowAnchor.AlignRight;
            }

            var selectedCommand = menu.TrackAt(
                _trayMenuOwner.Handle,
                menuAnchorX,
                menuBottomY,
                alignMenuRight);

            switch (selectedCommand)
            {
                case NativePopupMenu.ConnectNow:
                    _lastUserActionUtc = DateTime.UtcNow;
                    await ScanAndConnectAsync(manual: true);
                    break;
                case NativePopupMenu.AutoConnect:
                    _settings.AutoConnect = !_settings.AutoConnect;
                    SaveSettings();
                    if (_settings.AutoConnect)
                        SetStatus("Auto-connect enabled — checks after an idle minute on the next action");
                    else
                        SetStatus("Auto-connect paused");
                    break;
                case NativePopupMenu.Brightness:
                    await RunBrightnessAsync();
                    break;
                case NativePopupMenu.UnlockPhone:
                    await UnlockPhoneAsync();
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

    private void RegisterContextMenuConnectionAction()
    {
        // Opening the right-click menu is itself an ADB Buddy connection action.
        // With Auto-connect enabled, a missing selection starts discovery; an
        // existing selection is checked in the background only after an idle minute.
        var serial = BeginUserAction();
        if (string.IsNullOrWhiteSpace(serial) && _settings.AutoConnect
            && _scanGate.CurrentCount > 0)
        {
            SetStatus("Looking for ADB connection…");
            _ = ScanAndConnectAsync(manual: false);
        }
    }

    private string GetConnectionMenuStatus()
    {
        var serial = _currentSerial;
        if (string.IsNullOrWhiteSpace(serial))
            return "Connection: no device selected";

        return IsNetworkSerial(serial)
            ? $"Selected ADB transport: {serial}"
            : $"Selected USB transport: {serial}";
    }

    private void ShowSettings()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            if (_settingsForm.WindowState == FormWindowState.Minimized)
                _settingsForm.WindowState = FormWindowState.Normal;
            _settingsForm.Activate();
            return;
        }

        var form = new SettingsForm(_settings, OpenLog, ClearSavedUnlockPin, ClearDisplaySizeCache);
        _settingsForm = form;
        form.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_settingsForm, form))
                _settingsForm = null;

            if (form.DialogResult == DialogResult.OK)
                ApplySettings(form);
        };
        form.Show();
        form.Activate();
    }

    private bool ClearDisplaySizeCache()
    {
        _settings.UnlockDisplaySizeCache ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_settings.UnlockDisplaySizeCache.Count == 0)
            return true;

        var previous = new Dictionary<string, string>(_settings.UnlockDisplaySizeCache, StringComparer.OrdinalIgnoreCase);
        _settings.UnlockDisplaySizeCache.Clear();
        if (!SaveSettings())
        {
            _settings.UnlockDisplaySizeCache = previous;
            return false;
        }

        Log("Cached phone display dimensions cleared.");
        return true;
    }

    private bool ClearSavedUnlockPin()
    {
        if (string.IsNullOrEmpty(_settings.EncryptedUnlockPin))
            return true;

        var previousEncryptedPin = _settings.EncryptedUnlockPin;
        _settings.EncryptedUnlockPin = "";
        if (!SaveSettings())
        {
            _settings.EncryptedUnlockPin = previousEncryptedPin;
            return false;
        }

        Log("Saved phone unlock PIN cleared.");
        return true;
    }

    private void ApplySettings(SettingsForm form)
    {
        var wasClipboardEnabled = _settings.ClipboardSyncEnabled;
        var wasStartupEnabled = _settings.StartWithWindows;
        var oldScrcpyPath = _settings.ScrcpyPath;
        var encryptedPin = _settings.EncryptedUnlockPin;

        // Protect the new PIN before mutating any live settings. If DPAPI fails,
        // retain the previous settings and the previous encrypted PIN unchanged.
        try
        {
            if (form.RemoveSavedUnlockPin && string.IsNullOrWhiteSpace(form.NewUnlockPin))
                encryptedPin = "";
            else if (!string.IsNullOrWhiteSpace(form.NewUnlockPin))
                encryptedPin = PinProtector.Protect(form.NewUnlockPin);
        }
        catch (Exception ex)
        {
            Log($"Could not protect the phone unlock PIN: {ex.Message}");
            MessageBox.Show($"Windows could not securely save the phone PIN. Your previous settings were not changed.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        _settings.TargetIp = form.TargetIp;
        _settings.DeviceSerial = form.DeviceSerial;
        _settings.AdbPath = form.AdbPath;
        _settings.ScrcpyPath = form.ScrcpyPath;
        _settings.MirrorArguments = form.MirrorArguments;
        _settings.StartWithWindows = form.StartWithWindows;
        _settings.ShortcutModifier = form.ShortcutModifier;
        _settings.DisableUnlockButton = form.DisableUnlockButton;
        _settings.DisableBrightnessButton = form.DisableBrightnessButton;
        _settings.DisableMirrorButton = form.DisableMirrorButton;
        _settings.DisableQuickActionsWidget = form.DisableQuickActionsWidget;
        _settings.UnlockPinDelayMs = form.UnlockPinDelayMs;
        _settings.EnableLogging = form.EnableLogging;
        _settings.UnlockDisplaySizeMode = form.UnlockDisplaySizeMode;
        _settings.ManualDisplayWidth = form.ManualDisplayWidth;
        _settings.ManualDisplayHeight = form.ManualDisplayHeight;
        _settings.EncryptedUnlockPin = encryptedPin;

        _quickActions?.Close();
        SaveSettings();

        if (!string.Equals(oldScrcpyPath, _settings.ScrcpyPath, StringComparison.OrdinalIgnoreCase))
            StopClipboardScrcpy();

        if (wasStartupEnabled != _settings.StartWithWindows)
            SetRunAtStartup(_settings.StartWithWindows);

        if (wasClipboardEnabled != _settings.ClipboardSyncEnabled)
            _ = SetClipboardSyncAsync(_settings.ClipboardSyncEnabled, saveSetting: false);
    }

    private void OpenLog()
    {
        if (!_settings.EnableLogging)
        {
            MessageBox.Show("Diagnostic logging is disabled in Settings.",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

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
            throw new TimeoutException($"{Path.GetFileName(executable)} timed out.");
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
        if (!_settings.EnableLogging)
            return;

        try
        {
            var safeMessage = (message ?? "").Replace("\r", " ").Replace("\n", " | ");
            if (safeMessage.Length > MaxLogMessageCharacters)
                safeMessage = safeMessage[..MaxLogMessageCharacters] + "… [truncated]";

            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {safeMessage}{Environment.NewLine}";
            var entryBytes = Encoding.UTF8.GetByteCount(entry);

            lock (_logLock)
            {
                if (File.Exists(_logFile)
                    && new FileInfo(_logFile).Length + entryBytes > MaxLogFileBytes)
                    TrimLogFileToLimit(_logFile, (int)Math.Max(0, MaxLogFileBytes - entryBytes));

                File.AppendAllText(_logFile, entry, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never stop the tray app.
        }
    }

    private static void TrimLogFileToLimit(string path, int keepBytes)
    {
        if (!File.Exists(path) || new FileInfo(path).Length <= keepBytes)
            return;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        stream.Position = Math.Max(0, stream.Length - keepBytes);

        var buffer = new byte[keepBytes];
        var totalRead = 0;
        while (totalRead < keepBytes)
        {
            var read = stream.Read(buffer, totalRead, keepBytes - totalRead);
            if (read == 0)
                break;
            totalRead += read;
        }

        var firstNewLine = Array.IndexOf(buffer, (byte)'\n', 0, totalRead);
        var offset = firstNewLine >= 0 ? firstNewLine + 1 : 0;
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(buffer, offset, totalRead - offset);
        stream.Flush(flushToDisk: true);
    }

    protected override void ExitThreadCore()
    {
        _isDisposed = true;
        _clipboardWatcher?.Dispose();
        _clipboardWatcher = null;
        StopClipboardScrcpy();
        _quickActions?.Close();
        _settingsForm?.Close();
        _settingsForm = null;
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
    public const uint UnlockPhone = 1008;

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

    public uint TrackAt(IntPtr owner, int x, int y, bool alignRight = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (owner == IntPtr.Zero)
            throw new InvalidOperationException("The tray menu owner window is unavailable.");

        // Required Win32 notification-icon menu lifecycle:
        // foreground owner -> TrackPopupMenuEx -> post WM_NULL after it returns.
        if (!SetForegroundWindow(owner) && GetForegroundWindow() != owner)
            throw new InvalidOperationException("Windows did not activate the tray menu owner.");

        const uint TpmRightAlign = 0x0008;
        var flags = TpmRightButton | TpmBottomAlign |
                    TpmNoNotify | TpmReturnCommand | TpmWorkArea |
                    (alignRight ? TpmRightAlign : 0);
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

internal sealed class QuickActionButton : Control
{
    private bool _hovered;
    private bool _pressed;
    public Image? ActionImage { get; set; }

    public QuickActionButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        Cursor = Cursors.Hand;
        BackColor = SystemColors.Control;
        Font = new Font(SystemFonts.DefaultFont.FontFamily, 8.25f);
        AccessibleRole = AccessibleRole.PushButton;
    }

    protected override bool ShowFocusCues => false;

    protected override void OnMouseEnter(EventArgs e)
    {
        _hovered = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hovered = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && Enabled)
        {
            _pressed = true;
            Capture = true;
            Invalidate();
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        var invokeClick = e.Button == MouseButtons.Left && _pressed
            && ClientRectangle.Contains(e.Location) && Enabled;
        _pressed = false;
        Capture = false;
        Invalidate();
        base.OnMouseUp(e);
        if (invokeClick)
            ActionInvoked?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? ActionInvoked;

    protected override void OnEnabledChanged(EventArgs e)
    {
        _pressed = false;
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var bounds = ClientRectangle;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var background = _pressed ? SystemColors.ControlDark
            : _hovered && Enabled ? SystemColors.ControlLight
            : SystemColors.Control;
        using (var brush = new SolidBrush(background))
            e.Graphics.FillRectangle(brush, bounds);

        if (_hovered && Enabled)
        {
            using var border = new Pen(SystemColors.ControlDark);
            e.Graphics.DrawRectangle(border, 0, 0,
                Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 1));
        }

        if (ActionImage is { } icon)
        {
            const int iconSize = 32;
            var destination = new Rectangle((bounds.Width - iconSize) / 2,
                Math.Max(7, (bounds.Height - iconSize - 25) / 2), iconSize, iconSize);
            e.Graphics.DrawImage(icon, destination);
        }

        var textBounds = new Rectangle(3, Math.Max(0, bounds.Height - 30),
            Math.Max(0, bounds.Width - 6), 25);
        TextRenderer.DrawText(e.Graphics, Text, Font, textBounds,
            Enabled ? SystemColors.ControlText : SystemColors.GrayText,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
            | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

internal sealed class QuickActionsForm : Form
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const int WmXButtonDown = 0x020B;

    private readonly List<Image> _buttonImages = new();
    private readonly LowLevelMouseProc _mouseHookCallback;
    private IntPtr _mouseHook;
    private int _outsideDismissPending;

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookData
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int hookType, LowLevelMouseProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallNextHookEx(
        IntPtr hook, int code, IntPtr message, IntPtr data);

    public QuickActionsForm(IReadOnlyList<QuickActionDefinition> actions)
    {
        _mouseHookCallback = GlobalMouseHookCallback;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        ShowIcon = false;
        ControlBox = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = SystemColors.Control;
        Padding = new Padding(6);
        ClientSize = new Size(12 + actions.Count * 96, 108);

        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = actions.Count,
            RowCount = 1,
            Padding = System.Windows.Forms.Padding.Empty,
            Margin = System.Windows.Forms.Padding.Empty,
            TabStop = false
        };
        var columnWidth = 100F / actions.Count;
        for (var i = 0; i < actions.Count; i++)
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, columnWidth));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        for (var i = 0; i < actions.Count; i++)
            panel.Controls.Add(CreateActionButton(actions[i]), i, 0);
        Controls.Add(panel);

        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        var moduleHandle = GetModuleHandle(null);
        _mouseHook = moduleHandle == IntPtr.Zero
            ? IntPtr.Zero
            : SetWindowsHookEx(WhMouseLl, _mouseHookCallback, moduleHandle, 0);
        if (_mouseHook == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            Debug.WriteLine($"Could not install quick-actions outside-click hook (Win32 error {error}).");
        }
    }

    private IntPtr GlobalMouseHookCallback(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && IsMouseButtonDown(message.ToInt32())
            && Volatile.Read(ref _outsideDismissPending) == 0
            && !IsDisposed && IsHandleCreated)
        {
            try
            {
                var mouse = Marshal.PtrToStructure<MouseHookData>(data);
                var clickPoint = new Point(mouse.Point.X, mouse.Point.Y);
                if (!Bounds.Contains(clickPoint)
                    && Interlocked.Exchange(ref _outsideDismissPending, 1) == 0)
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (!IsDisposed && !Disposing)
                            Close();
                    }));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Quick-actions mouse hook callback failed: {ex.Message}");
            }
        }

        return CallNextHookEx(_mouseHook, code, message, data);
    }

    private static bool IsMouseButtonDown(int message) =>
        message is WmLButtonDown or WmRButtonDown or WmMButtonDown or WmXButtonDown;

    private QuickActionButton CreateActionButton(QuickActionDefinition action)
    {
        using var icon = ShellIconLoader.LoadFromLibrary(action.IconLibrary, action.IconResourceId);
        using var sourceBitmap = (icon ?? action.FallbackIcon).ToBitmap();
        var image = new Bitmap(sourceBitmap, new Size(32, 32));
        _buttonImages.Add(image);

        var button = new QuickActionButton
        {
            Text = action.Caption,
            Dock = DockStyle.Fill,
            Margin = new Padding(3, 4, 3, 4),
            ActionImage = image,
            AccessibleName = action.Caption
        };
        button.ActionInvoked += async (_, _) =>
        {
            if (!button.Enabled || IsDisposed)
                return;
            button.Enabled = false;
            try
            {
                await action.Action();
            }
            finally
            {
                if (!IsDisposed && !button.IsDisposed)
                {
                    button.Enabled = true;
                    button.Invalidate();
                }
            }
        };
        return button;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
            foreach (var image in _buttonImages)
                image.Dispose();
            _buttonImages.Clear();
        }
        base.Dispose(disposing);
    }
}

internal static class TrayOverflowPositioning
{
    private const int GaRoot = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;

        public NativePoint(Point point)
        {
            X = point.X;
            Y = point.Y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public Rectangle ToRectangle() =>
            Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetParent(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsWindowVisible(IntPtr window);

    public static bool TryGetBounds(Point point, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        var child = WindowFromPoint(new NativePoint(point));
        if (child == IntPtr.Zero)
            return false;

        // Windows 10 uses NotifyIconOverflowWindow. Windows 11's XAML taskbar
        // uses TopLevelWindowForOverflowXamlIsland for the same hidden-icons flyout.
        var candidates = new HashSet<IntPtr>();
        var root = GetAncestor(child, GaRoot);
        if (root != IntPtr.Zero)
            candidates.Add(root);

        var current = child;
        for (var depth = 0; current != IntPtr.Zero && depth < 8; depth++)
        {
            candidates.Add(current);
            current = GetParent(current);
        }

        foreach (var candidate in candidates)
        {
            var className = new StringBuilder(128);
            if (GetClassName(candidate, className, className.Capacity) <= 0)
                continue;

            var name = className.ToString();
            if (!string.Equals(name, "NotifyIconOverflowWindow", StringComparison.Ordinal)
                && !string.Equals(name, "TopLevelWindowForOverflowXamlIsland", StringComparison.Ordinal))
                continue;

            if (!IsWindowVisible(candidate)
                || !GetWindowRect(candidate, out var nativeBounds))
                continue;

            var candidateBounds = nativeBounds.ToRectangle();
            if (candidateBounds.Width < 100 || candidateBounds.Height < 40
                || !candidateBounds.Contains(point))
                continue;

            bounds = candidateBounds;
            return true;
        }

        return false;
    }
}

internal static class TaskbarPositioning
{
    private const uint AbmGetState = 0x00000004;
    private const uint AbmGetAutoHideBarEx = 0x0000000B;
    private const uint AbsAutoHide = 0x00000001;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int MdtEffectiveDpi = 0;
    private const int DefaultAutoHideTaskbarThicknessAt96Dpi = 48;
    private const int DefaultGap = 8;

    private enum TaskbarEdge
    {
        None,
        Left,
        Top,
        Right,
        Bottom,
        AutoHideLeft,
        AutoHideTop,
        AutoHideRight,
        AutoHideBottom
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;

        public NativePoint(Point point)
        {
            X = point.X;
            Y = point.Y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public NativeRect(Rectangle rect)
        {
            Left = rect.Left;
            Top = rect.Top;
            Right = rect.Right;
            Bottom = rect.Bottom;
        }

        public Rectangle ToRectangle() =>
            Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public int Size;
        public IntPtr Window;
        public uint CallbackMessage;
        public uint Edge;
        public NativeRect MonitorRect;
        public IntPtr Parameter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern IntPtr SHAppBarMessage(uint message, ref AppBarData data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("shcore.dll", SetLastError = true)]
    private static extern int GetDpiForMonitor(
        IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    public static Rectangle GetMonitorBounds(Screen screen, Point referencePoint) =>
        GetMonitorGeometry(screen, referencePoint).Bounds;

    public static int GetWidgetTop(Screen screen, Point referencePoint, int widgetHeight)
    {
        var (bounds, workArea, monitor) = GetMonitorGeometry(screen, referencePoint);
        var (edge, thickness) = GetTaskbarEdge(bounds, workArea, monitor);

        int top;
        switch (edge)
        {
            case TaskbarEdge.Bottom:
                top = workArea.Bottom - widgetHeight - DefaultGap;
                break;
            case TaskbarEdge.Top:
                top = workArea.Top + DefaultGap;
                break;
            case TaskbarEdge.AutoHideBottom:
                top = bounds.Bottom - thickness - widgetHeight - DefaultGap;
                break;
            case TaskbarEdge.AutoHideTop:
                top = bounds.Top + thickness + DefaultGap;
                break;
            default:
                // A left/right taskbar still reserves a monitor work area. Keep
                // the popup aligned near the lower taskbar edge, away from it.
                top = workArea.Bottom - widgetHeight - DefaultGap;
                break;
        }

        var clampTop = IsAutoHideEdge(edge) ? bounds.Top : workArea.Top;
        var clampBottom = IsAutoHideEdge(edge) ? bounds.Bottom : workArea.Bottom;
        return Math.Clamp(top, clampTop, Math.Max(clampTop, clampBottom - widgetHeight));
    }

    public static int GetMenuBottomY(Screen screen, Point referencePoint, int estimatedMenuHeight)
    {
        var (bounds, workArea, monitor) = GetMonitorGeometry(screen, referencePoint);
        var (edge, thickness) = GetTaskbarEdge(bounds, workArea, monitor);

        int bottom;
        switch (edge)
        {
            case TaskbarEdge.Top:
                // TrackPopupMenuEx uses TPM_BOTTOMALIGN. Offset the bottom anchor
                // by the estimated menu height so the menu starts below the bar.
                bottom = workArea.Top + estimatedMenuHeight + DefaultGap;
                break;
            case TaskbarEdge.AutoHideTop:
                bottom = bounds.Top + thickness + estimatedMenuHeight + DefaultGap;
                break;
            case TaskbarEdge.AutoHideBottom:
                bottom = bounds.Bottom - thickness - DefaultGap;
                break;
            default:
                bottom = workArea.Bottom - DefaultGap;
                break;
        }

        return Math.Clamp(bottom, bounds.Top + Math.Min(estimatedMenuHeight, bounds.Height),
            bounds.Bottom);
    }

    public static int GetMenuBottomNearPoint(Screen screen, Point referencePoint, int estimatedMenuHeight)
    {
        var bounds = GetMonitorGeometry(screen, referencePoint).Bounds;
        var minimumBottom = bounds.Top + Math.Min(estimatedMenuHeight, bounds.Height);
        return Math.Clamp(referencePoint.Y + estimatedMenuHeight / 2,
            minimumBottom, bounds.Bottom);
    }

    public static Point GetOverflowWidgetLocation(
        Screen screen, Point referencePoint, Rectangle overflowBounds, Size widgetSize)
    {
        var bounds = GetMonitorGeometry(screen, referencePoint).Bounds;
        const int gap = DefaultGap;

        var leftSpace = overflowBounds.Left - bounds.Left;
        var rightSpace = bounds.Right - overflowBounds.Right;
        int x;
        int y = referencePoint.Y - widgetSize.Height / 2;

        if (leftSpace >= widgetSize.Width + gap)
        {
            x = overflowBounds.Left - widgetSize.Width - gap;
        }
        else if (rightSpace >= widgetSize.Width + gap)
        {
            x = overflowBounds.Right + gap;
        }
        else
        {
            x = Math.Clamp(referencePoint.X - widgetSize.Width / 2,
                bounds.Left, Math.Max(bounds.Left, bounds.Right - widgetSize.Width));

            if (overflowBounds.Top - bounds.Top >= widgetSize.Height + gap)
                y = overflowBounds.Top - widgetSize.Height - gap;
            else if (bounds.Bottom - overflowBounds.Bottom >= widgetSize.Height + gap)
                y = overflowBounds.Bottom + gap;
        }

        y = Math.Clamp(y, bounds.Top + gap,
            Math.Max(bounds.Top + gap, bounds.Bottom - widgetSize.Height - gap));
        return new Point(x, y);
    }

    public static (int X, bool AlignRight) GetOverflowMenuAnchor(
        Screen screen, Point referencePoint, Rectangle overflowBounds, int estimatedMenuWidth)
    {
        var bounds = GetMonitorGeometry(screen, referencePoint).Bounds;
        const int gap = DefaultGap;

        var leftSpace = overflowBounds.Left - bounds.Left;
        var rightSpace = bounds.Right - overflowBounds.Right;

        if (leftSpace >= estimatedMenuWidth + gap)
            return (overflowBounds.Left - gap, true);

        if (rightSpace >= estimatedMenuWidth + gap)
            return (overflowBounds.Right + gap, false);

        return (Math.Clamp(referencePoint.X + 6,
            bounds.Left, Math.Max(bounds.Left, bounds.Right - estimatedMenuWidth)), false);
    }

    private static bool IsAutoHideEdge(TaskbarEdge edge) =>
        edge is TaskbarEdge.AutoHideLeft or TaskbarEdge.AutoHideTop
            or TaskbarEdge.AutoHideRight or TaskbarEdge.AutoHideBottom;

    private static (Rectangle Bounds, Rectangle WorkArea, IntPtr Monitor) GetMonitorGeometry(
        Screen fallbackScreen, Point referencePoint)
    {
        var monitor = MonitorFromPoint(new NativePoint(referencePoint), MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var bounds = info.Monitor.ToRectangle();
                var workArea = info.Work.ToRectangle();
                if (bounds.Width > 0 && bounds.Height > 0
                    && workArea.Width > 0 && workArea.Height > 0)
                    return (bounds, workArea, monitor);
            }
        }

        return (fallbackScreen.Bounds, fallbackScreen.WorkingArea, monitor);
    }

    private static (TaskbarEdge Edge, int Thickness) GetTaskbarEdge(
        Rectangle monitorBounds, Rectangle workArea, IntPtr monitor)
    {
        // Query the live auto-hide state before trusting the work area. Screen/
        // work-area data can briefly lag Explorer after login or resume from sleep.
        var autoHide = GetAutoHideTaskbarEdge(monitorBounds, monitor);
        if (IsAutoHideEdge(autoHide.Edge))
            return autoHide;

        if (workArea.Bottom < monitorBounds.Bottom)
            return (TaskbarEdge.Bottom, 0);
        if (workArea.Top > monitorBounds.Top)
            return (TaskbarEdge.Top, 0);
        if (workArea.Left > monitorBounds.Left)
            return (TaskbarEdge.Left, 0);
        if (workArea.Right < monitorBounds.Right)
            return (TaskbarEdge.Right, 0);

        return (TaskbarEdge.None, 0);
    }

    private static (TaskbarEdge Edge, int Thickness) GetAutoHideTaskbarEdge(
        Rectangle monitorBounds, IntPtr monitor)
    {
        var stateData = new AppBarData { Size = Marshal.SizeOf<AppBarData>() };
        var state = unchecked((uint)SHAppBarMessage(AbmGetState, ref stateData).ToInt64());
        if ((state & AbsAutoHide) == 0)
            return (TaskbarEdge.None, 0);

        var edges = new[]
        {
            TaskbarEdge.AutoHideLeft,
            TaskbarEdge.AutoHideTop,
            TaskbarEdge.AutoHideRight,
            TaskbarEdge.AutoHideBottom
        };

        // Explorer can take a moment to restore its appbar registration after
        // resume. Retry only when Windows reports auto-hide is enabled, so normal
        // taskbar positioning does not incur a delay.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            for (uint edge = 0; edge < edges.Length; edge++)
            {
                var data = new AppBarData
                {
                    Size = Marshal.SizeOf<AppBarData>(),
                    Edge = edge,
                    MonitorRect = new NativeRect(monitorBounds)
                };

                var taskbarWindow = SHAppBarMessage(AbmGetAutoHideBarEx, ref data);
                if (taskbarWindow != IntPtr.Zero)
                {
                    var thickness = GetAutoHideTaskbarThickness(
                        taskbarWindow, edges[edge], monitor);
                    return (edges[edge], thickness);
                }
            }

            if (attempt < 2)
                Thread.Sleep(40);
        }

        // If Explorer has not restored the appbar registration yet, infer the
        // edge from its taskbar window rectangle instead of silently treating the
        // full monitor as an ordinary work area.
        var fallback = GuessAutoHideTaskbarEdge(monitorBounds, monitor);
        return fallback.Edge != TaskbarEdge.None
            ? fallback
            : (TaskbarEdge.AutoHideBottom, GetDefaultAutoHideThickness(monitor));
    }

    private static (TaskbarEdge Edge, int Thickness) GuessAutoHideTaskbarEdge(
        Rectangle monitorBounds, IntPtr monitor)
    {
        var bestEdge = TaskbarEdge.None;
        var bestThickness = GetDefaultAutoHideThickness(monitor);
        var bestDistance = int.MaxValue;

        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window))
                return true;

            var className = new StringBuilder(64);
            if (GetClassName(window, className, className.Capacity) <= 0)
                return true;

            var name = className.ToString();
            if (!string.Equals(name, "Shell_TrayWnd", StringComparison.Ordinal)
                && !string.Equals(name, "Shell_SecondaryTrayWnd", StringComparison.Ordinal))
                return true;

            if (!GetWindowRect(window, out var nativeRect))
                return true;

            var rect = nativeRect.ToRectangle();
            var overlapX = Math.Max(0, Math.Min(rect.Right, monitorBounds.Right)
                - Math.Max(rect.Left, monitorBounds.Left));
            var overlapY = Math.Max(0, Math.Min(rect.Bottom, monitorBounds.Bottom)
                - Math.Max(rect.Top, monitorBounds.Top));

            var candidates = new[]
            {
                (Edge: TaskbarEdge.AutoHideLeft, Distance: Math.Abs(rect.Right - monitorBounds.Left),
                    Thickness: rect.Width, OrthogonalOverlap: overlapY),
                (Edge: TaskbarEdge.AutoHideTop, Distance: Math.Abs(rect.Bottom - monitorBounds.Top),
                    Thickness: rect.Height, OrthogonalOverlap: overlapX),
                (Edge: TaskbarEdge.AutoHideRight, Distance: Math.Abs(rect.Left - monitorBounds.Right),
                    Thickness: rect.Width, OrthogonalOverlap: overlapY),
                (Edge: TaskbarEdge.AutoHideBottom, Distance: Math.Abs(rect.Top - monitorBounds.Bottom),
                    Thickness: rect.Height, OrthogonalOverlap: overlapX)
            };

            foreach (var candidate in candidates)
            {
                if (candidate.OrthogonalOverlap < Math.Min(160,
                        candidate.Edge is TaskbarEdge.AutoHideLeft or TaskbarEdge.AutoHideRight
                            ? monitorBounds.Height / 3 : monitorBounds.Width / 3))
                    continue;

                if (candidate.Distance >= bestDistance || candidate.Distance > 180)
                    continue;

                bestDistance = candidate.Distance;
                bestEdge = candidate.Edge;
                if (candidate.Thickness is >= 24 and <= 160)
                    bestThickness = candidate.Thickness;
            }

            return true;
        }, IntPtr.Zero);

        return (bestEdge, bestThickness);
    }

    private static int GetAutoHideTaskbarThickness(
        IntPtr taskbarWindow, TaskbarEdge edge, IntPtr monitor)
    {
        if (GetWindowRect(taskbarWindow, out var nativeRect))
        {
            var rect = nativeRect.ToRectangle();
            var measured = edge is TaskbarEdge.AutoHideLeft or TaskbarEdge.AutoHideRight
                ? rect.Width : rect.Height;
            if (measured is >= 24 and <= 160)
                return measured;
        }

        return GetDefaultAutoHideThickness(monitor);
    }

    private static int GetDefaultAutoHideThickness(IntPtr monitor)
    {
        try
        {
            if (monitor != IntPtr.Zero
                && GetDpiForMonitor(monitor, MdtEffectiveDpi, out _, out var dpiY) == 0
                && dpiY > 0)
                return Math.Max(24, (int)Math.Round(
                    DefaultAutoHideTaskbarThicknessAt96Dpi * dpiY / 96.0));
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }

        return DefaultAutoHideTaskbarThicknessAt96Dpi;
    }
}
internal sealed class NoWheelComboBox : ComboBox
{
    private const int WmMouseWheel = 0x020A;

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmMouseWheel && !DroppedDown)
            return;

        base.WndProc(ref message);
    }
}

internal sealed class SettingsForm : Form
{
    private const string AppVersion = "ver10";

    private readonly TextBox _ipText = new();
    private readonly TextBox _serialText = new();
    private readonly TextBox _adbText = new();
    private readonly TextBox _scrcpyText = new();
    private readonly TextBox _pinText = new();
    private readonly NumericUpDown _pinDelayInput = new();
    private readonly NoWheelComboBox _displaySizeMode = new();
    private readonly NumericUpDown _manualDisplayWidthInput = new();
    private readonly NumericUpDown _manualDisplayHeightInput = new();
    private readonly DomainUpDown _cachedDisplaySizesText = new();
    private readonly Button _clearDisplayCacheButton = new();
    private readonly TextBox _argumentsText = new();
    private readonly Button _clearPinButton = new();
    private readonly System.Windows.Forms.Timer _clearPinConfirmTimer = new() { Interval = 3000 };
    private readonly Icon _windowIcon;
    private bool _clearPinArmed;
    private bool _removeSavedUnlockPin;
    private bool _hasSavedPin;
    private readonly CheckBox _disableUnlockCheck = new();
    private readonly CheckBox _disableBrightnessCheck = new();
    private readonly CheckBox _disableMirrorCheck = new();
    private readonly CheckBox _disableWidgetCheck = new();
    private readonly CheckBox _startupCheck = new();
    private readonly CheckBox _enableLoggingCheck = new();
    private readonly NoWheelComboBox _shortcutModifier = new();
    private readonly ToolTip _toolTip = new();
    private readonly Func<bool> _clearSavedPinAction;
    private readonly Func<bool> _clearDisplayCacheAction;

    private bool _updatingWidgetState;
    private bool _widgetAutoDisabledByButtons;

    public string TargetIp => _ipText.Text.Trim();
    public string DeviceSerial => _serialText.Text.Trim();
    public string AdbPath => _adbText.Text.Trim();
    public string ScrcpyPath => _scrcpyText.Text.Trim();
    public string MirrorArguments => Regex.Replace(_argumentsText.Text, @"[\r\n]+", " ").Trim();
    public bool StartWithWindows => _startupCheck.Checked;
    public bool EnableLogging => _enableLoggingCheck.Checked;
    public string ShortcutModifier => _shortcutModifier.SelectedValue?.ToString() ?? "";
    public string NewUnlockPin => _pinText.Text;
    public int UnlockPinDelayMs => decimal.ToInt32(_pinDelayInput.Value);
    public string UnlockDisplaySizeMode => _displaySizeMode.SelectedIndex switch
    {
        1 => "serial",
        2 => "manual",
        _ => "ip"
    };
    public int ManualDisplayWidth => decimal.ToInt32(_manualDisplayWidthInput.Value);
    public int ManualDisplayHeight => decimal.ToInt32(_manualDisplayHeightInput.Value);
    public bool RemoveSavedUnlockPin => _removeSavedUnlockPin;
    public bool DisableUnlockButton => _disableUnlockCheck.Checked;
    public bool DisableBrightnessButton => _disableBrightnessCheck.Checked;
    public bool DisableMirrorButton => _disableMirrorCheck.Checked;
    public bool DisableQuickActionsWidget => _disableWidgetCheck.Checked
        || (_disableUnlockCheck.Checked && _disableBrightnessCheck.Checked && _disableMirrorCheck.Checked);

    public SettingsForm(
        AppSettings settings,
        Action openLog,
        Func<bool> clearSavedPinAction,
        Func<bool> clearDisplayCacheAction)
    {
        _clearSavedPinAction = clearSavedPinAction;
        _clearDisplayCacheAction = clearDisplayCacheAction;
        Text = "ADB Buddy — Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MinimizeBox = true;
        MaximizeBox = false;
        ShowInTaskbar = true;
        ClientSize = new Size(860, 900);
        MinimumSize = new Size(820, 860);
        Font = new Font("Segoe UI", 9F);
        BackColor = Color.FromArgb(245, 247, 250);
        _windowIcon = ShellIconLoader.Load(310) ?? (Icon)SystemIcons.Application.Clone();
        Icon = _windowIcon;

        _ipText.Text = settings.TargetIp;
        _serialText.Text = settings.DeviceSerial;
        _adbText.Text = settings.AdbPath;
        _scrcpyText.Text = settings.ScrcpyPath;
        _argumentsText.Text = Regex.Replace(settings.MirrorArguments ?? "", @"[\r\n]+", " ").Trim();

        _hasSavedPin = !string.IsNullOrWhiteSpace(settings.EncryptedUnlockPin);
        _pinText.UseSystemPasswordChar = true;
        _pinText.MaxLength = 16;
        _pinText.ShortcutsEnabled = false;
        _pinText.PlaceholderText = _hasSavedPin
            ? "PIN saved securely — enter a new one to replace"
            : "Enter a 4–16 digit PIN";
        _pinDelayInput.Minimum = 0;
        _pinDelayInput.Maximum = 10000;
        _pinDelayInput.Increment = 50;
        _pinDelayInput.Value = Math.Clamp(settings.UnlockPinDelayMs, 0, 10000);
        _pinDelayInput.TextAlign = HorizontalAlignment.Right;

        _displaySizeMode.DropDownStyle = ComboBoxStyle.DropDownList;
        _displaySizeMode.Items.AddRange(new object[]
        {
            "Cache once per IP address (ignore port)",
            "Cache once per device serial",
            "Enter dimensions manually"
        });
        _displaySizeMode.SelectedIndex = string.Equals(settings.UnlockDisplaySizeMode, "serial", StringComparison.OrdinalIgnoreCase)
            ? 1
            : string.Equals(settings.UnlockDisplaySizeMode, "manual", StringComparison.OrdinalIgnoreCase) ? 2 : 0;

        ConfigureDisplaySizeInput(_manualDisplayWidthInput, settings.ManualDisplayWidth);
        ConfigureDisplaySizeInput(_manualDisplayHeightInput, settings.ManualDisplayHeight);
        _displaySizeMode.SelectedIndexChanged += (_, _) => UpdateDisplaySizeControls();

        PopulateDisplaySizeCacheSelector(settings.UnlockDisplaySizeCache);
        _clearDisplayCacheButton.Text = "Clear cache";
        _clearDisplayCacheButton.Enabled = settings.UnlockDisplaySizeCache is { Count: > 0 };
        _clearDisplayCacheButton.Height = 28;
        _clearDisplayCacheButton.Click += (_, _) => HandleClearDisplayCacheClick();

        _clearPinButton.Text = _hasSavedPin ? "Clear saved PIN" : "No saved PIN";
        _clearPinButton.Enabled = _hasSavedPin;
        _clearPinButton.Width = 116;
        _clearPinButton.Height = 28;
        _clearPinButton.Click += (_, _) => HandleClearPinButtonClick();
        _clearPinConfirmTimer.Tick += (_, _) =>
        {
            _clearPinConfirmTimer.Stop();
            _clearPinArmed = false;
            if (!_removeSavedUnlockPin && _hasSavedPin)
                _clearPinButton.Text = "Clear saved PIN";
        };
        _pinText.KeyPress += (_, e) =>
        {
            if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar))
                e.Handled = true;
        };
        _pinText.TextChanged += (_, _) =>
        {
            if (_pinText.TextLength > 0)
            {
                _removeSavedUnlockPin = false;
                if (_clearPinArmed)
                {
                    _clearPinConfirmTimer.Stop();
                    _clearPinArmed = false;
                    _clearPinButton.Text = "Clear saved PIN";
                }
            }
        };
        _toolTip.SetToolTip(_pinText,
            "Optional numeric phone lock PIN. Characters are masked and the saved value is encrypted with Windows DPAPI for this Windows user. Leave blank to keep an existing PIN.");
        _toolTip.SetToolTip(_clearPinButton,
            "Click once, then click Are you sure? within three seconds to immediately clear the saved PIN from the settings file.");
        _toolTip.SetToolTip(_pinDelayInput,
            "Wait after the swipe before sending PIN digits. Set 0 to disable the wait completely.");
        _toolTip.SetToolTip(_displaySizeMode,
            "Measure and cache the display once per IPv4 address (without port), once per device serial, or use manually entered dimensions.");
        _toolTip.SetToolTip(_manualDisplayWidthInput, "Manual display width in pixels, used only in manual mode.");
        _toolTip.SetToolTip(_manualDisplayHeightInput, "Manual display height in pixels, used only in manual mode.");
        _toolTip.SetToolTip(_cachedDisplaySizesText, "Use the spinner arrows to view each cached display-size entry. Cache keys use IP without port or the exact device serial.");
        _toolTip.SetToolTip(_clearDisplayCacheButton, "Delete all cached display dimensions. The next unlock will measure the display again in cache mode.");

        _startupCheck.Text = "Start ADB Buddy with Windows";
        _startupCheck.Checked = settings.StartWithWindows;
        _enableLoggingCheck.Text = "Enable diagnostic logging";
        _enableLoggingCheck.Checked = settings.EnableLogging;
        _disableUnlockCheck.Text = "Disable unlock";
        _disableBrightnessCheck.Text = "Disable brightness";
        _disableMirrorCheck.Text = "Disable mirror";
        _disableWidgetCheck.Text = "Disable widget";
        _disableUnlockCheck.Checked = settings.DisableUnlockButton;
        _disableBrightnessCheck.Checked = settings.DisableBrightnessButton;
        _disableMirrorCheck.Checked = settings.DisableMirrorButton;
        _disableWidgetCheck.Checked = settings.DisableQuickActionsWidget;

        if (AllWidgetButtonsDisabled())
            _disableWidgetCheck.Checked = true;
        _widgetAutoDisabledByButtons = AllWidgetButtonsDisabled() && _disableWidgetCheck.Checked;
        _disableUnlockCheck.CheckedChanged += (_, _) => UpdateAutoWidgetDisable();
        _disableBrightnessCheck.CheckedChanged += (_, _) => UpdateAutoWidgetDisable();
        _disableMirrorCheck.CheckedChanged += (_, _) => UpdateAutoWidgetDisable();
        _disableWidgetCheck.CheckedChanged += (_, _) =>
        {
            if (_updatingWidgetState)
                return;

            if (AllWidgetButtonsDisabled() && !_disableWidgetCheck.Checked)
            {
                _widgetAutoDisabledByButtons = true;
                _updatingWidgetState = true;
                _disableWidgetCheck.Checked = true;
                _updatingWidgetState = false;
            }
            else
            {
                _widgetAutoDisabledByButtons = false;
            }
        };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(18, 14, 18, 12),
            ColumnCount = 1,
            RowCount = 3,
            BackColor = BackColor
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));

        var header = new Panel { Dock = DockStyle.Fill };
        var heading = new Label
        {
            Text = "ADB Buddy",
            Font = new Font("Segoe UI Semibold", 15F),
            ForeColor = Color.FromArgb(32, 43, 58),
            AutoSize = true,
            Location = new Point(2, 0)
        };
        var subtitle = new Label
        {
            Text = "Connection, mirroring and application preferences",
            ForeColor = Color.FromArgb(105, 116, 130),
            AutoSize = true,
            Location = new Point(4, 27)
        };
        header.Controls.Add(heading);
        header.Controls.Add(subtitle);
        root.Controls.Add(header, 0, 0);

        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 9F),
            Padding = new Point(14, 5)
        };
        var generalTab = new TabPage("General") { BackColor = Color.FromArgb(245, 247, 250), Padding = new Padding(12) };
        var shortcutsTab = new TabPage("Shortcuts") { BackColor = Color.FromArgb(245, 247, 250), Padding = new Padding(12) };
        tabs.TabPages.Add(generalTab);
        tabs.TabPages.Add(shortcutsTab);
        root.Controls.Add(tabs, 0, 1);

        BuildGeneralPage(generalTab, settings, openLog);
        BuildShortcutsPage(shortcutsTab, settings);

        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            Padding = new Padding(0, 8, 0, 0)
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 95));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 95));
        var version = new Label
        {
            Text = AppVersion,
            ForeColor = Color.FromArgb(120, 130, 143),
            TextAlign = ContentAlignment.MiddleLeft,
            Dock = DockStyle.Fill
        };
        var cancel = new Button { Text = "Cancel", Dock = DockStyle.Fill, DialogResult = DialogResult.Cancel };
        var save = new Button { Text = "Save", Dock = DockStyle.Fill };
        save.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(TargetIp)
                && (!IPAddress.TryParse(TargetIp, out var address) || address.AddressFamily != AddressFamily.InterNetwork))
            {
                MessageBox.Show(this, "Enter a valid IPv4 address, or leave the field empty.",
                    "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
                _ipText.Focus();
                return;
            }

            if (NewUnlockPin.Length > 0
                && (NewUnlockPin.Length is < 4 or > 16 || NewUnlockPin.Any(ch => ch is < '0' or > '9')))
            {
                MessageBox.Show(this, "The phone unlock PIN must contain 4 to 16 digits.",
                    "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
                _pinText.Focus();
                return;
            }

            DialogResult = DialogResult.OK;
            Close();
        };
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        footer.Controls.Add(version, 0, 0);
        footer.Controls.Add(cancel, 1, 0);
        footer.Controls.Add(save, 2, 0);
        root.Controls.Add(footer, 0, 2);

        Controls.Add(root);
        AcceptButton = null;
        CancelButton = cancel;
        _toolTip.SetToolTip(tabs, "Switch between general settings and the scrcpy keyboard/mouse shortcut reference.");
    }

    private static void ConfigureDisplaySizeInput(NumericUpDown input, int value)
    {
        input.Minimum = 100;
        input.Maximum = 20000;
        input.Increment = 10;
        input.TextAlign = HorizontalAlignment.Right;
        input.Value = Math.Clamp(value, 100, 20000);
    }

    private void UpdateDisplaySizeControls()
    {
        var manual = _displaySizeMode.SelectedIndex == 2;
        _manualDisplayWidthInput.Enabled = manual;
        _manualDisplayHeightInput.Enabled = manual;
    }

    private void PopulateDisplaySizeCacheSelector(Dictionary<string, string>? cache)
    {
        _cachedDisplaySizesText.ReadOnly = true;
        _cachedDisplaySizesText.Wrap = false;
        _cachedDisplaySizesText.Items.Clear();
        var entries = cache is null
            ? Array.Empty<string>()
            : cache.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}    {pair.Value}")
                .ToArray();

        if (entries.Length == 0)
        {
            _cachedDisplaySizesText.Items.Add("No cached display sizes");
            _cachedDisplaySizesText.SelectedIndex = 0;
            _cachedDisplaySizesText.Enabled = false;
        }
        else
        {
            foreach (var entry in entries)
                _cachedDisplaySizesText.Items.Add(entry);
            _cachedDisplaySizesText.SelectedIndex = 0;
            _cachedDisplaySizesText.Enabled = true;
        }
    }

    private void HandleClearDisplayCacheClick()
    {
        if (_clearDisplayCacheAction())
        {
            PopulateDisplaySizeCacheSelector(null);
            _clearDisplayCacheButton.Enabled = false;
        }
    }

    private void HandleClearPinButtonClick()
    {
        if (!_hasSavedPin || _removeSavedUnlockPin)
            return;

        if (!_clearPinArmed)
        {
            _clearPinArmed = true;
            _clearPinButton.Text = "Are you sure?";
            _clearPinConfirmTimer.Stop();
            _clearPinConfirmTimer.Start();
            return;
        }

        _clearPinConfirmTimer.Stop();
        _clearPinArmed = false;
        try
        {
            if (!_clearSavedPinAction())
            {
                _clearPinButton.Text = "Clear saved PIN";
                return;
            }

            _removeSavedUnlockPin = true;
            _hasSavedPin = false;
            _pinText.PlaceholderText = "No saved PIN — enter a new one to set";
            _clearPinButton.Text = "PIN cleared";
            _clearPinButton.Enabled = false;
        }
        catch (Exception ex)
        {
            _removeSavedUnlockPin = false;
            _clearPinButton.Text = "Clear saved PIN";
            MessageBox.Show(this, $"Could not clear the saved PIN.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private bool AllWidgetButtonsDisabled() =>
        _disableUnlockCheck.Checked && _disableBrightnessCheck.Checked && _disableMirrorCheck.Checked;

    private void UpdateAutoWidgetDisable()
    {
        if (_updatingWidgetState)
            return;

        if (AllWidgetButtonsDisabled())
        {
            _widgetAutoDisabledByButtons = true;
            _updatingWidgetState = true;
            _disableWidgetCheck.Checked = true;
            _updatingWidgetState = false;
        }
        else if (_widgetAutoDisabledByButtons)
        {
            _widgetAutoDisabledByButtons = false;
            _updatingWidgetState = true;
            _disableWidgetCheck.Checked = false;
            _updatingWidgetState = false;
        }
    }

    private void BuildGeneralPage(TabPage page, AppSettings settings, Action openLog)
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(4)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 300));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 178));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));

        var connection = new GroupBox
        {
            Text = "Device and tool locations",
            Dock = DockStyle.Fill,
            Padding = new Padding(12, 10, 12, 8),
            ForeColor = Color.FromArgb(43, 57, 75)
        };
        var fields = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 6,
            Padding = new Padding(4, 6, 4, 2)
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 178));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116));
        for (var i = 0; i < 6; i++)
            fields.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        AddField(fields, 0, "Phone IPv4 address", _ipText,
            "Optional. The phone's local IPv4 address. Used to prefer the matching existing ADB connection and to filter wireless debugging discovery.");
        AddField(fields, 1, "Device serial", _serialText,
            "Optional. Exact serial from 'adb devices -l'. Use this when more than one Android device is connected.");
        AddPathField(fields, 2, "adb.exe location", _adbText, "Browse exe…", BrowseAdb,
            "Optional. Full path to adb.exe. Leave blank to use adb.exe from your Windows PATH.");
        AddPathField(fields, 3, "scrcpy folder or file", _scrcpyText, "Browse folder…", BrowseScrcpyFolder,
            "Optional. Select the folder containing scrcpy.exe, or enter a full path to scrcpy.exe / scrcpy-noconsole.vbs. Leave blank to search PATH.");

        var pinLabel = new Label
        {
            Text = "Phone unlock PIN",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(53, 67, 84)
        };
        _pinText.Dock = DockStyle.Fill;
        _pinText.Margin = new Padding(3, 7, 8, 7);
        _clearPinButton.Dock = DockStyle.Fill;
        _clearPinButton.Margin = new Padding(0, 7, 0, 7);
        fields.Controls.Add(pinLabel, 0, 4);
        fields.Controls.Add(_pinText, 1, 4);
        fields.Controls.Add(_clearPinButton, 2, 4);
        _toolTip.SetToolTip(pinLabel, "Stores a numeric PIN for the Unlock quick-action button. The PIN is never displayed as plain text.");
        _toolTip.SetToolTip(_pinText, "Type the phone PIN without it being shown. Leave blank to preserve the currently saved PIN.");

        var delayLabel = new Label
        {
            Text = "PIN keypad delay after swipe",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(53, 67, 84)
        };
        _pinDelayInput.Width = 110;
        _pinDelayInput.Margin = new Padding(0, 5, 0, 5);
        var delayRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0),
            Margin = new Padding(3, 0, 0, 0)
        };
        var delayUnit = new Label
        {
            Text = "ms (0 = no delay)",
            AutoSize = true,
            Margin = new Padding(7, 9, 0, 0),
            ForeColor = Color.FromArgb(105, 116, 130)
        };
        delayRow.Controls.Add(_pinDelayInput);
        delayRow.Controls.Add(delayUnit);
        fields.Controls.Add(delayLabel, 0, 5);
        fields.Controls.Add(delayRow, 1, 5);
        fields.SetColumnSpan(delayRow, 2);
        _toolTip.SetToolTip(delayLabel, "Wait after swiping to the lock screen before typing the PIN.");
        _toolTip.SetToolTip(delayUnit, "Set a longer delay if your phone takes longer to display the PIN keypad.");
        connection.Controls.Add(fields);

        var mirror = new GroupBox
        {
            Text = "Mirror launch arguments",
            Dock = DockStyle.Fill,
            Padding = new Padding(12, 10, 12, 8),
            ForeColor = Color.FromArgb(43, 57, 75)
        };
        _argumentsText.Dock = DockStyle.Fill;
        _argumentsText.Multiline = true;
        _argumentsText.WordWrap = true;
        _argumentsText.ScrollBars = ScrollBars.Vertical;
        _argumentsText.AcceptsReturn = false;
        _argumentsText.AcceptsTab = false;
        _argumentsText.Font = new Font("Consolas", 9F);
        mirror.Controls.Add(_argumentsText);
        _toolTip.SetToolTip(_argumentsText,
            "Arguments passed to scrcpy when mirroring starts. Enter them on one line, separated by spaces. Quotes keep values containing spaces together. The box wraps visually and is two text lines tall.");

        var mirrorHelp = new Label
        {
            Text = "One line, space-separated. Quotes are supported; the text wraps here for readability.",
            Dock = DockStyle.Fill,
            ForeColor = Color.FromArgb(105, 116, 130),
            TextAlign = ContentAlignment.MiddleLeft
        };

        var widget = new GroupBox
        {
            Text = "Left-click quick-actions widget",
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 8, 10, 6),
            ForeColor = Color.FromArgb(43, 57, 75)
        };
        var widgetOptions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Padding = new Padding(2, 5, 0, 0)
        };
        foreach (var check in new[] { _disableUnlockCheck, _disableBrightnessCheck, _disableMirrorCheck, _disableWidgetCheck })
        {
            check.AutoSize = true;
            check.Margin = new Padding(2, 3, 18, 4);
            widgetOptions.Controls.Add(check);
        }
        widget.Controls.Add(widgetOptions);

        var options = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(2, 7, 0, 0)
        };
        _startupCheck.AutoSize = true;
        _startupCheck.Margin = new Padding(2, 5, 18, 0);
        _toolTip.SetToolTip(_startupCheck,
            "When enabled, Windows starts ADB Buddy automatically after you sign in.");
        options.Controls.Add(_startupCheck);

        _enableLoggingCheck.AutoSize = true;
        _enableLoggingCheck.Margin = new Padding(2, 5, 18, 0);
        _toolTip.SetToolTip(_enableLoggingCheck,
            "When enabled, diagnostics are written to AdbBuddyData\\adb-buddy.log. The single log file is limited to 128 KB; unchecking stops new log writes.");
        options.Controls.Add(_enableLoggingCheck);

        var logButton = new Button
        {
            Text = "Open log",
            Width = 92,
            Height = 29,
            Margin = new Padding(0, 0, 10, 0),
            Enabled = _enableLoggingCheck.Checked
        };
        logButton.Click += (_, _) => openLog();
        _enableLoggingCheck.CheckedChanged += (_, _) => logButton.Enabled = _enableLoggingCheck.Checked;
        _toolTip.SetToolTip(logButton, "Open AdbBuddyData\\adb-buddy.log in Notepad.");
        options.Controls.Add(logButton);

        _toolTip.SetToolTip(_disableUnlockCheck, "Hides only the Unlock button from the left-click widget. It does not remove the PIN.");
        _toolTip.SetToolTip(_disableBrightnessCheck, "Hides only the Brightness button from the left-click widget. The right-click menu item remains available.");
        _toolTip.SetToolTip(_disableMirrorCheck, "Hides only the Mirror button from the left-click widget. The right-click menu item remains available.");
        _toolTip.SetToolTip(_disableWidgetCheck, "Hides the entire left-click quick-actions widget. If all three buttons are disabled, this is checked automatically.");

        var displaySizeGroup = new GroupBox
        {
            Text = "Unlock display dimensions",
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 8, 10, 6),
            ForeColor = Color.FromArgb(43, 57, 75)
        };
        var displayLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 3,
            Padding = new Padding(3, 4, 3, 1)
        };
        displayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 178));
        displayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        displayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116));
        displayLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        displayLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        displayLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));

        var modeLabel = new Label
        {
            Text = "Dimension source",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(53, 67, 84)
        };
        _displaySizeMode.Dock = DockStyle.Fill;
        _displaySizeMode.Margin = new Padding(3, 4, 8, 4);
        displayLayout.Controls.Add(modeLabel, 0, 0);
        displayLayout.Controls.Add(_displaySizeMode, 1, 0);
        displayLayout.SetColumnSpan(_displaySizeMode, 2);

        var manualLabel = new Label
        {
            Text = "Manual width × height",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(53, 67, 84)
        };
        var manualRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0, 2, 0, 0)
        };
        _manualDisplayWidthInput.Width = 92;
        _manualDisplayWidthInput.Margin = new Padding(3, 3, 8, 3);
        var dimensionSeparator = new Label
        {
            Text = "×",
            AutoSize = true,
            Margin = new Padding(0, 7, 8, 0),
            ForeColor = Color.FromArgb(75, 88, 105)
        };
        _manualDisplayHeightInput.Width = 92;
        _manualDisplayHeightInput.Margin = new Padding(0, 3, 8, 3);
        manualRow.Controls.Add(_manualDisplayWidthInput);
        manualRow.Controls.Add(dimensionSeparator);
        manualRow.Controls.Add(_manualDisplayHeightInput);
        displayLayout.Controls.Add(manualLabel, 0, 1);
        displayLayout.Controls.Add(manualRow, 1, 1);
        displayLayout.SetColumnSpan(manualRow, 2);

        var cacheLabel = new Label
        {
            Text = "Currently cached sizes",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(53, 67, 84)
        };
        _cachedDisplaySizesText.Dock = DockStyle.Fill;
        _cachedDisplaySizesText.Margin = new Padding(3, 2, 8, 2);
        _clearDisplayCacheButton.Dock = DockStyle.None;
        _clearDisplayCacheButton.Width = 108;
        _clearDisplayCacheButton.Height = 28;
        _clearDisplayCacheButton.Margin = new Padding(0, 4, 0, 4);
        var cacheButtons = new Panel { Dock = DockStyle.Fill };
        _clearDisplayCacheButton.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        cacheButtons.Controls.Add(_clearDisplayCacheButton);
        displayLayout.Controls.Add(cacheLabel, 0, 2);
        displayLayout.Controls.Add(_cachedDisplaySizesText, 1, 2);
        displayLayout.Controls.Add(cacheButtons, 2, 2);
        displaySizeGroup.Controls.Add(displayLayout);

        UpdateDisplaySizeControls();

        layout.Controls.Add(connection, 0, 0);
        layout.Controls.Add(displaySizeGroup, 0, 1);
        layout.Controls.Add(mirror, 0, 2);
        layout.Controls.Add(mirrorHelp, 0, 3);
        layout.Controls.Add(widget, 0, 4);
        layout.Controls.Add(options, 0, 5);

        layout.Dock = DockStyle.Fill;
        page.Controls.Add(layout);
    }

    private void BuildShortcutsPage(TabPage page, AppSettings settings)
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(4)
        };
        // The introduction only needs one compact line. Its reclaimed height
        // belongs to the two independently scrollable shortcut lists.
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        var intro = new Label
        {
            Dock = DockStyle.Fill,
            Text = "scrcpy keyboard and mouse shortcuts. MOD means the shortcut modifier selected below.",
            ForeColor = Color.FromArgb(75, 88, 105),
            TextAlign = ContentAlignment.MiddleLeft
        };
        layout.Controls.Add(intro, 0, 0);

        var modifierRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0, 1, 0, 0)
        };
        var modifierLabel = new Label
        {
            Text = "Shortcut modifier:",
            AutoSize = true,
            Margin = new Padding(0, 7, 10, 0)
        };
        _shortcutModifier.DropDownStyle = ComboBoxStyle.DropDownList;
        _shortcutModifier.Width = 245;
        _shortcutModifier.Items.Add(new ModifierChoice("Scrcpy default (left Alt or left Windows)", ""));
        _shortcutModifier.Items.Add(new ModifierChoice("Left Ctrl", "lctrl"));
        _shortcutModifier.Items.Add(new ModifierChoice("Right Ctrl", "rctrl"));
        _shortcutModifier.Items.Add(new ModifierChoice("Left Alt", "lalt"));
        _shortcutModifier.Items.Add(new ModifierChoice("Right Alt", "ralt"));
        _shortcutModifier.Items.Add(new ModifierChoice("Left Windows", "lsuper"));
        _shortcutModifier.Items.Add(new ModifierChoice("Right Windows", "rsuper"));
        _shortcutModifier.DisplayMember = nameof(ModifierChoice.Label);
        _shortcutModifier.ValueMember = nameof(ModifierChoice.Value);
        var selected = -1;
        for (var i = 0; i < _shortcutModifier.Items.Count; i++)
        {
            if (_shortcutModifier.Items[i] is ModifierChoice choice
                && string.Equals(choice.Value, settings.ShortcutModifier, StringComparison.OrdinalIgnoreCase))
            {
                selected = i;
                break;
            }
        }
        _shortcutModifier.SelectedIndex = selected >= 0 ? selected : 0;
        _toolTip.SetToolTip(_shortcutModifier,
            "Changes the modifier used for every MOD+key scrcpy shortcut. Individual shortcut keys cannot be remapped by scrcpy itself.");
        modifierRow.Controls.Add(modifierLabel);
        modifierRow.Controls.Add(_shortcutModifier);
        layout.Controls.Add(modifierRow, 0, 1);

        var list = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(0, 6, 0, 0)
        };
        list.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        list.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        var important = CreateShortcutSection("MOST IMPORTANT", new[]
        {
            ("Power button", "MOD + P"),
            ("Volume up / down", "MOD + Up / Down"),
            ("Turn display off (keep mirroring)", "MOD + O"),
            ("Turn display on", "MOD + Shift + O"),
            ("Reset video capture / encoding", "MOD + Shift + R"),
            ("Fullscreen", "MOD + F  |  F11"),
            ("Power on when screen is off", "Right-click"),
            ("Pinch-to-zoom / rotate", "Ctrl + left-click and drag"),
            ("Rotate the Android display", "MOD + R"),
            ("Tilt vertically", "Shift + left-click and drag"),
            ("Tilt horizontally", "Ctrl + Shift + left-click and drag")
        });
        var others = CreateShortcutSection("OTHERS", new[]
        {
            ("Home", "MOD + H  |  Middle-click"),
            ("Back", "MOD + B  |  MOD + Backspace  |  Right-click"),
            ("Recent apps", "MOD + S  |  4th mouse button"),
            ("Quit scrcpy", "MOD + Q"),
            ("Rotate mirror left / right", "MOD + Left / Right"),
            ("Flip mirror horizontally / vertically", "MOD + Shift + arrows"),
            ("Pause / resume video", "MOD + Z  |  MOD + Shift + Z"),
            ("Pixel-perfect window size", "MOD + G"),
            ("Remove black borders", "MOD + W  |  Double-click black border"),
            ("Android menu", "MOD + M"),
            ("Notification panel", "MOD + N  |  5th mouse button"),
            ("Quick Settings panel", "MOD + N twice"),
            ("Collapse panels", "MOD + Shift + N"),
            ("Copy / cut / paste", "MOD + C / X / V"),
            ("Inject PC clipboard text", "MOD + Shift + V"),
            ("Keyboard settings (HID only)", "MOD + K"),
            ("Install APK by drag and drop", "Drop an .apk file onto the scrcpy window"),
            ("Push file by drag and drop", "Drop a non-APK file onto the scrcpy window")
        });
        list.Controls.Add(important, 0, 0);
        list.Controls.Add(others, 1, 0);
        layout.Controls.Add(list, 0, 2);

        var note = new Label
        {
            Dock = DockStyle.Fill,
            Text = "Only the MOD key can be changed here; scrcpy defines individual actions. For double-press shortcuts such as MOD + N twice, keep MOD held and press N twice before releasing.",
            ForeColor = Color.FromArgb(105, 116, 130),
            TextAlign = ContentAlignment.MiddleLeft
        };
        layout.Controls.Add(note, 0, 3);
        page.Controls.Add(layout);
    }

    private static GroupBox CreateShortcutSection(string title, (string Action, string Keys)[] entries)
    {
        var group = new GroupBox
        {
            Text = title,
            Dock = DockStyle.Fill,
            Padding = new Padding(9, 12, 9, 8),
            ForeColor = Color.FromArgb(43, 57, 75)
        };
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = entries.Length,
            Padding = new Padding(3)
        };
        foreach (var entry in entries)
        {
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
            var item = new Panel { Dock = DockStyle.Top, Height = 39, Padding = new Padding(2, 2, 2, 2) };
            var action = new Label
            {
                Text = entry.Action,
                Dock = DockStyle.Top,
                Height = 17,
                Font = new Font("Segoe UI Semibold", 8.5F),
                ForeColor = Color.FromArgb(43, 57, 75)
            };
            var keys = new Label
            {
                Text = entry.Keys,
                Dock = DockStyle.Top,
                Height = 17,
                Font = new Font("Consolas", 8F),
                ForeColor = Color.FromArgb(83, 101, 122)
            };
            item.Controls.Add(keys);
            item.Controls.Add(action);
            table.Controls.Add(item, 0, table.Controls.Count);
        }
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(table);
        group.Controls.Add(scroll);
        return group;
    }

    private void AddField(TableLayoutPanel layout, int row, string labelText, TextBox textBox, string description)
    {
        var label = new Label
        {
            Text = labelText,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(53, 67, 84),
            Margin = new Padding(3, 0, 8, 0)
        };
        textBox.Dock = DockStyle.Fill;
        textBox.Margin = new Padding(3, 7, 8, 7);
        layout.Controls.Add(label, 0, row);
        layout.Controls.Add(textBox, 1, row);
        layout.SetColumnSpan(textBox, 2);
        _toolTip.SetToolTip(label, description);
        _toolTip.SetToolTip(textBox, description);
    }

    private void AddPathField(TableLayoutPanel layout, int row, string labelText, TextBox textBox,
        string buttonText, Action browse, string description)
    {
        var label = new Label
        {
            Text = labelText,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(53, 67, 84),
            Margin = new Padding(3, 0, 8, 0)
        };
        textBox.Dock = DockStyle.Fill;
        textBox.Margin = new Padding(3, 6, 8, 6);
        var button = new Button
        {
            Text = buttonText,
            Dock = DockStyle.Fill,
            AutoSize = false,
            Margin = new Padding(0, 6, 0, 6),
            UseVisualStyleBackColor = true
        };
        button.Click += (_, _) => browse();
        layout.Controls.Add(label, 0, row);
        layout.Controls.Add(textBox, 1, row);
        layout.Controls.Add(button, 2, row);
        _toolTip.SetToolTip(label, description);
        _toolTip.SetToolTip(textBox, description);
        _toolTip.SetToolTip(button, description);
    }

    private void BrowseAdb()
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "adb.exe|adb.exe|Executable files (*.exe)|*.exe|All files (*.*)|*.*",
            FileName = "adb.exe",
            CheckFileExists = true,
            Title = "Select adb.exe"
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _adbText.Text = dialog.FileName;
    }

    private void BrowseScrcpyFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Select the folder containing scrcpy.exe",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            SelectedPath = Directory.Exists(_scrcpyText.Text) ? _scrcpyText.Text : ""
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _scrcpyText.Text = dialog.SelectedPath;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
            _clearPinConfirmTimer.Dispose();
            _windowIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed record ModifierChoice(string Label, string Value)
    {
        public override string ToString() => Label;
    }
}

internal static class PinProtector
{
    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob input, string description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob input, IntPtr description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static string Protect(string pin)
    {
        var clearBytes = Encoding.UTF8.GetBytes(pin);
        var input = Allocate(clearBytes);
        DataBlob output = default;
        byte[]? protectedBytes = null;
        try
        {
            if (!CryptProtectData(ref input, "ADB Buddy phone unlock PIN", IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                    "Windows could not securely protect the phone unlock PIN.");

            protectedBytes = new byte[output.Length];
            Marshal.Copy(output.Data, protectedBytes, 0, output.Length);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clearBytes);
            FreeInput(ref input);
            if (protectedBytes is not null)
                CryptographicOperations.ZeroMemory(protectedBytes);
            if (output.Data != IntPtr.Zero)
                LocalFree(output.Data);
        }
    }

    public static char[] Unprotect(string encryptedPin)
    {
        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(encryptedPin);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("The saved PIN data is damaged. Enter it again in Settings.", ex);
        }

        var input = Allocate(protectedBytes);
        DataBlob output = default;
        byte[]? clearBytes = null;
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                    "Windows could not decrypt the saved PIN. Enter it again in Settings.");

            clearBytes = new byte[output.Length];
            Marshal.Copy(output.Data, clearBytes, 0, output.Length);
            return Encoding.UTF8.GetChars(clearBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
            if (clearBytes is not null)
                CryptographicOperations.ZeroMemory(clearBytes);
            FreeInput(ref input);
            if (output.Data != IntPtr.Zero)
                LocalFree(output.Data);
        }
    }

    private static DataBlob Allocate(byte[] bytes)
    {
        var memory = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, memory, bytes.Length);
        return new DataBlob { Length = bytes.Length, Data = memory };
    }

    private static void FreeInput(ref DataBlob blob)
    {
        if (blob.Data == IntPtr.Zero)
            return;

        var zeroBytes = new byte[blob.Length];
        Marshal.Copy(zeroBytes, 0, blob.Data, zeroBytes.Length);
        Marshal.FreeHGlobal(blob.Data);
        blob = default;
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
            var icon = Extract(candidate, resourceId);
            if (icon is not null)
                return icon;
        }

        return null;
    }

    public static Icon? LoadFromLibrary(string libraryFileName, int resourceId)
    {
        if (!string.Equals(Path.GetFileName(libraryFileName), libraryFileName, StringComparison.Ordinal))
            throw new ArgumentException("Only a Windows system-library file name is allowed.", nameof(libraryFileName));

        // shell32 resources already use this Windows-version-aware MUN-first lookup.
        if (string.Equals(libraryFileName, "shell32.dll", StringComparison.OrdinalIgnoreCase))
            return Load(resourceId);

        // Windows also stores refreshed system icons in SystemResources/*.dll.mun.
        // Try that resource container before the legacy DLL so imageres.dll,-82
        // is found on Windows versions where it has moved out of the PE image.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var munPath = Path.Combine(windows, "SystemResources",
            Path.GetFileNameWithoutExtension(libraryFileName) + ".dll.mun");
        var icon = Extract(munPath, resourceId);
        return icon ?? Extract(Path.Combine(Environment.SystemDirectory, libraryFileName), resourceId);
    }

    private static Icon? Extract(string filePath, int resourceId)
    {
        if (!File.Exists(filePath))
            return null;

        IntPtr[] large = { IntPtr.Zero };
        IntPtr[] small = { IntPtr.Zero };
        try
        {
            var count = ExtractIconEx(filePath, -Math.Abs(resourceId), large, small, 1);
            var handle = large[0] != IntPtr.Zero ? large[0] : small[0];
            if (count > 0 && handle != IntPtr.Zero)
                return (Icon)Icon.FromHandle(handle).Clone();
        }
        catch
        {
            // Missing or unavailable shell resource; caller uses its fallback icon.
        }
        finally
        {
            if (large[0] != IntPtr.Zero)
                DestroyIcon(large[0]);
            if (small[0] != IntPtr.Zero)
                DestroyIcon(small[0]);
        }

        return null;
    }
}
