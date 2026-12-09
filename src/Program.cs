using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    public string AdbPath { get; set; } = "";
    public string ScrcpyPath { get; set; } = "";
    public bool AutoConnect { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
}

internal sealed record DiscoveredAdbService(string Instance, string Ip, int Port)
{
    public string Endpoint => $"{Ip}:{Port}";
    public string MdnsSerial => $"{Instance}._adb-tls-connect._tcp";
}

internal sealed class TrayApplicationContext : ApplicationContext
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(10);
    private readonly string _appDirectory;
    private readonly string _settingsFile;
    private readonly string _logFile;
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _autoConnectItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly System.Windows.Forms.Timer _timer;
    private AppSettings _settings;
    private string? _currentEndpoint;
    private string? _currentSerial;
    private int _scanInProgress;
    private bool _isDisposed;

    public TrayApplicationContext()
    {
        _appDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AdbBuddy");
        Directory.CreateDirectory(_appDirectory);
        _settingsFile = Path.Combine(_appDirectory, "settings.json");
        _logFile = Path.Combine(_appDirectory, "adb-buddy.log");
        _settings = LoadSettings();

        var menu = new ContextMenuStrip();
        _statusItem = new ToolStripMenuItem("Starting…") { Enabled = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());

        var connectItem = new ToolStripMenuItem("Connect now");
        connectItem.Click += async (_, _) => await ScanAndConnectAsync(manual: true);
        menu.Items.Add(connectItem);

        _autoConnectItem = new ToolStripMenuItem("Auto-connect") { CheckOnClick = true, Checked = _settings.AutoConnect };
        _autoConnectItem.CheckedChanged += (_, _) =>
        {
            _settings.AutoConnect = _autoConnectItem.Checked;
            SaveSettings();
            if (_settings.AutoConnect)
                _ = ScanAndConnectAsync(manual: false);
            else
                SetStatus("Auto-connect paused");
        };
        menu.Items.Add(_autoConnectItem);

        menu.Items.Add(new ToolStripSeparator());

        var clipboardItem = new ToolStripMenuItem("Start clipboard-only scrcpy");
        clipboardItem.Click += async (_, _) => await LaunchScrcpyAsync(clipboardOnly: true);
        menu.Items.Add(clipboardItem);

        var mirrorItem = new ToolStripMenuItem("Start scrcpy mirror");
        mirrorItem.Click += async (_, _) => await LaunchScrcpyAsync(clipboardOnly: false);
        menu.Items.Add(mirrorItem);

        menu.Items.Add(new ToolStripSeparator());

        var settingsItem = new ToolStripMenuItem("Settings…");
        settingsItem.Click += (_, _) => ShowSettings();
        menu.Items.Add(settingsItem);

        var logItem = new ToolStripMenuItem("Open log");
        logItem.Click += (_, _) => OpenLog();
        menu.Items.Add(logItem);

        _startupItem = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = _settings.StartWithWindows };
        _startupItem.CheckedChanged += (_, _) =>
        {
            _settings.StartWithWindows = _startupItem.Checked;
            SaveSettings();
            SetRunAtStartup(_settings.StartWithWindows);
        };
        menu.Items.Add(_startupItem);

        menu.Items.Add(new ToolStripSeparator());
        var exitItem = new ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => ExitThread();
        menu.Items.Add(exitItem);

        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "ADB Buddy: starting",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += async (_, _) => await ScanAndConnectAsync(manual: true);

        _timer = new System.Windows.Forms.Timer { Interval = 5000 };
        _timer.Tick += async (_, _) =>
        {
            if (_settings.AutoConnect)
                await ScanAndConnectAsync(manual: false);
        };
        _timer.Start();

        Log("ADB Buddy started.");
        _ = ScanAndConnectAsync(manual: false);
    }

    private AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsFile))
            {
                var json = File.ReadAllText(_settingsFile);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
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
            var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_settingsFile, json);
        }
        catch (Exception ex)
        {
            Log($"Could not save settings: {ex.Message}");
            MessageBox.Show($"Could not save settings.\n\n{ex.Message}", "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ScanAndConnectAsync(bool manual)
    {
        if (Interlocked.Exchange(ref _scanInProgress, 1) != 0)
            return;

        try
        {
            _currentEndpoint = null;
            _currentSerial = null;
            var adb = ResolveExecutable(_settings.AdbPath, "adb.exe");
            if (adb is null)
            {
                SetStatus("ADB not found — set adb.exe path");
                if (manual)
                    MessageBox.Show("ADB was not found. Install Android SDK Platform-Tools or select adb.exe in Settings.", "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var mdnsResult = await RunProcessAsync(adb, new[] { "mdns", "services" }, ProcessTimeout);
            if (mdnsResult.ExitCode != 0)
            {
                var reason = FirstUsefulLine(mdnsResult.StdErr, mdnsResult.StdOut);
                SetStatus("mDNS query failed");
                Log($"adb mdns services failed ({mdnsResult.ExitCode}): {reason}");
                if (manual)
                    MessageBox.Show($"ADB could not list mDNS services.\n\n{reason}\n\nTry updating Android SDK Platform-Tools and check `adb mdns services` in a terminal.", "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var service = FindTargetService(mdnsResult.StdOut, _settings.TargetIp);
            if (service is null)
            {
                var targetText = string.IsNullOrWhiteSpace(_settings.TargetIp) ? "any phone" : _settings.TargetIp;
                SetStatus($"Waiting for wireless debugging ({targetText})");
                if (manual)
                {
                    MessageBox.Show(
                        $"No _adb-tls-connect._tcp service was found for {targetText}.\n\nOn the phone, turn on Developer options → Wireless debugging and keep it on the same Wi-Fi network.\n\nTest with: adb mdns services",
                        "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                Log("No matching _adb-tls-connect._tcp service found.");
                return;
            }

            _currentEndpoint = service.Endpoint;
            var devicesResult = await RunProcessAsync(adb, new[] { "devices" }, ProcessTimeout);
            var connectedSerial = FindConnectedSerial(devicesResult.StdOut, service);
            if (connectedSerial is not null)
            {
                _currentSerial = connectedSerial;
                SetStatus($"Connected: {service.Endpoint}");
                return;
            }

            SetStatus($"Connecting to {service.Endpoint}…");
            var connectResult = await RunProcessAsync(adb, new[] { "connect", service.Endpoint }, ProcessTimeout);
            var verifyResult = await RunProcessAsync(adb, new[] { "devices" }, ProcessTimeout);
            connectedSerial = FindConnectedSerial(verifyResult.StdOut, service);

            if (connectedSerial is not null)
            {
                _currentSerial = connectedSerial;
                SetStatus($"Connected: {service.Endpoint}");
                Log($"Connected to {service.Endpoint}. {FirstUsefulLine(connectResult.StdOut, connectResult.StdErr)}");
            }
            else
            {
                var reason = FirstUsefulLine(connectResult.StdErr, connectResult.StdOut, verifyResult.StdErr);
                SetStatus($"Connect failed: {service.Endpoint}");
                Log($"Connect to {service.Endpoint} did not appear in `adb devices`: {reason}");
                if (manual)
                    MessageBox.Show($"ADB did not connect to {service.Endpoint}.\n\n{reason}", "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            SetStatus("Error — open log");
            Log($"Scan error: {ex}");
            if (manual)
                MessageBox.Show(ex.Message, "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            Interlocked.Exchange(ref _scanInProgress, 0);
        }
    }

    private async Task LaunchScrcpyAsync(bool clipboardOnly)
    {
        try
        {
            // Refresh the discovered endpoint before launching scrcpy so a stale port is never reused.
            await ScanAndConnectAsync(manual: true);

            if (string.IsNullOrWhiteSpace(_currentEndpoint) || string.IsNullOrWhiteSpace(_currentSerial))
                return;

            var scrcpy = ResolveExecutable(_settings.ScrcpyPath, "scrcpy.exe");
            if (scrcpy is null)
            {
                MessageBox.Show("scrcpy.exe was not found. Set its path in Settings or add its folder to PATH.", "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var args = new List<string> { "--serial", _currentSerial ?? _currentEndpoint };
            if (clipboardOnly)
            {
                // Control/clipboard channel remains active; video/audio/window are suppressed.
                args.AddRange(new[] { "--no-video", "--no-audio", "--no-window" });
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = scrcpy,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(scrcpy) ?? AppContext.BaseDirectory
            };
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);

            Process.Start(startInfo);
            Log($"Started scrcpy ({(clipboardOnly ? "clipboard-only" : "mirror")}) for {_currentSerial ?? _currentEndpoint}.");
        }
        catch (Exception ex)
        {
            Log($"Could not launch scrcpy: {ex}");
            MessageBox.Show($"Could not launch scrcpy.\n\n{ex.Message}", "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ShowSettings()
    {
        using var form = new SettingsForm(_settings);
        if (form.ShowDialog() != DialogResult.OK)
            return;

        _settings.TargetIp = form.TargetIp;
        _settings.AdbPath = form.AdbPath;
        _settings.ScrcpyPath = form.ScrcpyPath;
        SaveSettings();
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
        _statusItem.Text = text.Length > 80 ? text[..77] + "…" : text;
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
            MessageBox.Show($"Could not change the Windows startup setting.\n\n{ex.Message}", "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static string? ResolveExecutable(string configuredPath, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
            return Path.GetFullPath(configuredPath);

        var localSdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", fileName);
        if (File.Exists(localSdk))
            return localSdk;

        var userProfileSdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local", "Android", "Sdk", "platform-tools", fileName);
        if (File.Exists(userProfileSdk))
            return userProfileSdk;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(folder.Trim('"'), fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { /* Ignore malformed PATH entries. */ }
        }

        if (File.Exists(Path.Combine(AppContext.BaseDirectory, fileName)))
            return Path.Combine(AppContext.BaseDirectory, fileName);

        // Also permit standard Windows executable lookup by PATH when no absolute file was found.
        return null;
    }

    private static DiscoveredAdbService? FindTargetService(string output, string targetIp)
    {
        foreach (var line in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase))
                continue;

            // `adb mdns services` prints: instance  _adb-tls-connect._tcp  IPv4:port
            var match = Regex.Match(line, @"(?<ip>(?:\d{1,3}\.){3}\d{1,3}):(?<port>\d{1,5})\s*$");
            if (!match.Success || !IPAddress.TryParse(match.Groups["ip"].Value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                continue;

            var ipText = ip.ToString();
            if (!string.IsNullOrWhiteSpace(targetIp) && !string.Equals(ipText, targetIp.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            if (!int.TryParse(match.Groups["port"].Value, out var port) || port is < 1 or > 65535)
                continue;

            var prefix = line[..match.Index].Trim();
            var tokens = Regex.Split(prefix, @"\s+").Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            var instance = tokens.FirstOrDefault(t => t.StartsWith("adb-", StringComparison.OrdinalIgnoreCase)
                                                    || t.StartsWith("studio-", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(instance))
                instance = prefix;

            return new DiscoveredAdbService(instance, ipText, port);
        }
        return null;
    }

    private static string? FindConnectedSerial(string devicesOutput, DiscoveredAdbService service)
    {
        foreach (var line in devicesOutput.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var columns = Regex.Split(line.Trim(), @"\s+");
            if (columns.Length < 2 || !string.Equals(columns[1], "device", StringComparison.OrdinalIgnoreCase))
                continue;

            var serial = columns[0];
            if (string.Equals(serial, service.Endpoint, StringComparison.OrdinalIgnoreCase)
                || string.Equals(serial, service.MdnsSerial, StringComparison.OrdinalIgnoreCase)
                || serial.StartsWith(service.Instance + "._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase))
            {
                return serial;
            }
        }
        return null;
    }

    private static async Task<ProcessResult> RunProcessAsync(string executable, IEnumerable<string> arguments, TimeSpan timeout)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory
        };
        foreach (var argument in arguments)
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
            throw new TimeoutException($"{Path.GetFileName(executable)} {string.Join(' ', arguments)} timed out.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return new ProcessResult(process.ExitCode, stdout, stderr);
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
            File.AppendAllText(_logFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { /* Logging must never stop the tray app. */ }
    }

    protected override void ExitThreadCore()
    {
        _isDisposed = true;
        _timer.Stop();
        _timer.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        Log("ADB Buddy exited.");
        base.ExitThreadCore();
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);
}

internal sealed class SettingsForm : Form
{
    private readonly TextBox _ipText = new();
    private readonly TextBox _adbText = new();
    private readonly TextBox _scrcpyText = new();

    public string TargetIp => _ipText.Text.Trim();
    public string AdbPath => _adbText.Text.Trim();
    public string ScrcpyPath => _scrcpyText.Text.Trim();

    public SettingsForm(AppSettings settings)
    {
        Text = "ADB Buddy settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = true;
        ClientSize = new Size(570, 220);

        _ipText.Text = settings.TargetIp;
        _adbText.Text = settings.AdbPath;
        _scrcpyText.Text = settings.ScrcpyPath;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 3,
            RowCount = 5
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 82));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        layout.Controls.Add(new Label { Text = "Phone IPv4", TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 0);
        layout.Controls.Add(_ipText, 1, 0);
        layout.SetColumnSpan(_ipText, 2);

        layout.Controls.Add(new Label { Text = "adb.exe (optional)", TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 1);
        layout.Controls.Add(_adbText, 1, 1);
        var adbBrowse = new Button { Text = "Browse…", Dock = DockStyle.Fill };
        adbBrowse.Click += (_, _) => Browse(_adbText, "adb.exe");
        layout.Controls.Add(adbBrowse, 2, 1);

        layout.Controls.Add(new Label { Text = "scrcpy.exe (optional)", TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 2);
        layout.Controls.Add(_scrcpyText, 1, 2);
        var scrcpyBrowse = new Button { Text = "Browse…", Dock = DockStyle.Fill };
        scrcpyBrowse.Click += (_, _) => Browse(_scrcpyText, "scrcpy.exe");
        layout.Controls.Add(scrcpyBrowse, 2, 2);

        var hint = new Label
        {
            Text = "Leave an executable path blank to search the Android SDK / PATH. Leave Phone IPv4 blank to accept the first discovered wireless-debugging device.",
            Dock = DockStyle.Fill,
            ForeColor = SystemColors.GrayText,
            AutoSize = false
        };
        layout.Controls.Add(hint, 0, 3);
        layout.SetColumnSpan(hint, 3);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Width = 88 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 88 };
        ok.Click += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(TargetIp)
                && (!IPAddress.TryParse(TargetIp, out var address) || address.AddressFamily != AddressFamily.InterNetwork))
            {
                MessageBox.Show("Enter a valid IPv4 address, or leave the field empty.", "ADB Buddy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
            }
        };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        layout.Controls.Add(buttons, 0, 4);
        layout.SetColumnSpan(buttons, 3);

        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    private static void Browse(TextBox target, string expectedFile)
    {
        using var dialog = new OpenFileDialog
        {
            Filter = $"{expectedFile}|{expectedFile}|Executable files (*.exe)|*.exe|All files (*.*)|*.*",
            FileName = expectedFile,
            CheckFileExists = true,
            Title = $"Select {expectedFile}"
        };
        if (dialog.ShowDialog() == DialogResult.OK)
            target.Text = dialog.FileName;
    }
}
