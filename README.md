# ADB Buddy (Windows tray app)

ADB Buddy is a small Windows tray app for connecting to an Android phone with ADB, opening scrcpy, and synchronizing text clipboard contents in both directions.

The app reuses an existing ADB device connection first. That includes USB connections and existing Wi-Fi connections such as 192.168.1.141:5555. It only tries the current Wireless debugging mDNS endpoint when no suitable ADB device is already connected.

## Requirements

- Windows 10 or 11.
- Android with USB debugging or Wireless debugging enabled.
- Android SDK Platform-Tools (adb.exe).
- Optional: scrcpy. ADB Buddy searches PATH, or you can select scrcpy.exe / scrcpy-noconsole.vbs in Settings.
- For wireless auto-discovery, the phone and PC must be on the same Wi-Fi network and the network must pass mDNS multicast traffic.

## First-time setup

1. Enable USB debugging or Wireless debugging on the phone.
2. Authorize this PC in the Android debugging prompt.
3. Start ADB Buddy. By default, it looks for the phone at 192.168.1.141; change this in Settings if needed.
4. For Wireless debugging, pair once using the pairing port and code shown on the phone:
   - adb pair PHONE_IP:PAIRING_PORT
   - Enter the code shown by Android.
5. The app reuses a connected ADB transport. If none exists, it looks for _adb-tls-connect._tcp and connects to the currently advertised port.

You do not pair using the connection port. _adb-tls-pairing._tcp is used only for the one-time pairing flow; the app watches _adb-tls-connect._tcp.

## Tray controls

- Left-click the tray icon — opens the enabled quick actions in this order: Brightness, Wi-Fi mirroring, Unlock. The widget stays open after an action so multiple actions can be used in sequence. Clicking outside still dismisses it.
  - Brightness — repeats Android brightness-down keycode 220 twenty times, expands Quick Settings, waits two seconds, then taps at (50, 50), matching the supplied batch-file sequence.
  - Wi-Fi mirroring — launches scrcpy for the currently selected ADB device. It works over USB as well as Wi-Fi.
  - Unlock — assumes scrcpy has already woken the phone, swipes upward to the lock-screen PIN keypad using cached or manually configured display dimensions, waits the configured delay, then injects only the saved numeric PIN key events (no Enter).
- Right-click the tray icon — opens a standard Windows popup menu. It is placed to the right of and above the pointer when screen space allows, uses the system's normal outside-click dismissal, and includes connection, auto-connect, scrcpy mirroring, Brightness, Unlock phone, clipboard sync, Settings, and Exit controls. The menu uses standard Windows text and checkmarks; no custom menu icons are applied.
- Clipboard sync (PC ↔ phone) — enables automatic text clipboard synchronization. Windows clipboard text is sent to Android when the clipboard changes; scrcpy handles Android-to-Windows updates. The background scrcpy process has no video, audio, window, or console.
- Settings — a modeless General / Shortcuts window. It explains each setting on hover, accepts an scrcpy folder or executable path, and keeps the tray menu available while open. The mirror-arguments box accepts one space-separated command line and wraps visually. `ver8` adds a configurable lock-screen keypad delay and a masked phone-unlock PIN field, a double-click confirmation button for clearing the saved PIN, separate controls to hide the widget buttons or the entire widget, and the same mirroring icon on the Settings window and executable.

### Phone unlock quick action

The optional numeric PIN is protected with Windows DPAPI for the current Windows user before it is written to the ADB Buddy settings file. The PIN field is masked. The Unlock action does not wake the display; it is intended to be used after scrcpy has woken the phone. Display dimensions can be measured once and cached per IPv4 address (without the ADB port), cached per device serial, or entered manually. The cache and manual dimensions are configurable in Settings. The action swipes vertically at 75% of the display width, using a swipe 25% shorter than the previous path, waits for a configurable 500–10000 ms (1500 ms by default), then sends only numeric Android key events. It does not wake the display or send Enter; the PIN itself is never written to logs or inserted as plain text in an ADB command. Click Clear saved PIN once and then click Are you sure? within three seconds to remove the encrypted PIN immediately. A wrong PIN can still be rejected by the phone's own lock-screen policy.

The left-click widget uses non-focusable owner-drawn controls so mouse clicks do not leave a keyboard focus rectangle. It can independently hide Brightness, Mirror, or Unlock. Disabling all three automatically disables the widget; the right-click menu actions remain available. Widget buttons can be used repeatedly without closing the widget.

### Clipboard helper

Android does not provide a reliable general-purpose adb shell command for setting the system clipboard on current Android releases. When clipboard sync is enabled, ADB Buddy installs a tiny companion APK using the already-authorized ADB connection. The companion has no launcher screen; ADB starts a transparent/no-display activity to write text to Android's clipboard. It is built by the repository's GitHub Actions workflow and embedded inside AdbBuddy.exe.

Clipboard synchronization currently handles plain text up to 16,000 characters. Clipboard data is sensitive: copying PC text to Android makes it available in the Android clipboard, where apps with clipboard access may read it. Avoid using the feature for passwords or other secrets.

## scrcpy mirror arguments

The default mirror arguments are stored and shown as one space-separated line:

    --gamepad=uhid --no-audio --no-mouse-hover --keep-active --background-color=000

Edit them in Settings. The arguments box wraps visually but is parsed as one command line; use quotes around values containing spaces. In the Shortcuts tab, you can change scrcpy's shortcut modifier (the MOD key). scrcpy does not support remapping individual shortcut actions. ADB Buddy uses scrcpy-noconsole.vbs with wscript.exe when that script is beside scrcpy.exe, preventing the console window from appearing. Otherwise it starts scrcpy.exe with Windows console creation disabled.

## Build a standalone executable

Use the repository's Actions tab and run Build self-contained Windows app. The workflow builds the Android clipboard helper first, extracts shell32.dll,-310 (the same resource used for the Mirror widget button) from the Windows runner, embeds it as the executable application icon, then embeds the helper and publishes AdbBuddy.exe as the AdbBuddy-win-x64 artifact. The PC where you run the finished executable does not need the .NET or Android SDK.

A local Windows build needs .NET 8. To include PC-to-phone clipboard writing, build the debug helper APK under android/app and place it at src/Resources/AdbBuddyClipboard.apk before running publish.bat.

## Troubleshooting

### Wireless debugging is not discovered

Run adb mdns services in a terminal and check for _adb-tls-connect._tcp. If it is empty, the app cannot discover the current wireless port either. Guest Wi-Fi, access-point client isolation, VLAN separation, VPNs, or router multicast filtering can block mDNS. An already-connected USB or Wi-Fi ADB transport still works without mDNS.

### More than one device is connected

Set Device serial in Settings to the exact serial shown by adb devices -l. When this field is blank, ADB Buddy prefers an existing connection matching the configured phone IP, then an existing USB transport, and finally the first online device.

### Clipboard sync

Enable Clipboard sync (PC ↔ phone) from the right-click menu. The first activation installs the companion helper over the selected ADB connection. Keep scrcpy installed to receive clipboard updates from Android. If scrcpy is missing, Windows-to-Android clipboard writes still work, but Android-to-Windows synchronization is unavailable.

### scrcpy opens a console

Make sure scrcpy-noconsole.vbs is in the same folder as scrcpy.exe. You can also select the VBS file directly in Settings.

### Portable storage, logging, command line, and connection recovery (ver9)

- All ADB Buddy application data is stored in the `AdbBuddyData` folder beside `AdbBuddy.exe`: `settings.json`, the single `adb-buddy.log`, and the extracted clipboard helper APK.
- On the first ver9 launch, if needed, the app copies the ver8 `settings.json` and active `adb-buddy.log` from beside the executable into `AdbBuddyData`. The originals are left in place. It does not read, move, or delete anything in `%APPDATA%\AdbBuddy`; it does not create a `.portable-data-migrated` marker. Any old marker left by ver8 can be deleted manually and will not be recreated.
- Diagnostic logging is enabled by default, can be disabled in General settings, and uses one file capped at 128 KB. When it reaches the limit, old log content is trimmed in place; no backup log is created.
- Auto-connect does not poll in the background. There is no five-second timer or twenty-second probe loop. When enabled, the next ADB Buddy action after at least one minute without an action starts a health check in the background while that action immediately uses the currently selected transport. If the check fails, the app runs the multi-endpoint recovery process. If there is no selected device, an explicit action can initiate discovery only when Auto-connect is enabled. With Auto-connect disabled, the app does not scan or reconnect on its own; use Connect now or the explicit `--connect` command. The only startup discovery is when clipboard sync is separately enabled and Auto-connect is on, because phone-to-PC clipboard mirroring needs a live scrcpy channel.
- Command-line examples (run from CMD in the folder containing the executable):
  - `AdbBuddy.exe --help` — list commands.
  - `AdbBuddy.exe --status` — list current ADB transports without initiating a connection.
  - `AdbBuddy.exe --connect` — explicitly discover/connect to the configured phone.
  - `AdbBuddy.exe --disconnect` — disconnect matching Wi-Fi transports for the configured phone IP; USB is left alone.
  - `AdbBuddy.exe --mirror`, `--brightness`, or `--unlock` — run an action using the saved settings. `--unlock` sends the saved PIN without showing a tray icon.
  - `AdbBuddy.exe --set pin-delay 0` — set the post-swipe PIN delay; accepted range is 0–10000 ms.
  - Other `--set` names: `ip`, `serial`, `adb`, `scrcpy`, `mirror-arguments`, `auto-connect`, `clipboard-sync`, and `logging`. Use quotes in CMD for values containing spaces, for example `AdbBuddy.exe --set mirror-arguments "--no-audio --max-size=1600"`.
  - `--set` edits the saved configuration; restart ADB Buddy for a running tray instance to load those changes.
- Connection recovery checks existing online transports, probes them, disconnects stale ones, tries distinct matching mDNS endpoints, refreshes discovery once, and verifies the selected transport. It does not restart the ADB server because that can interrupt USB or unrelated transports.
