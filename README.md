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

- Left-click the tray icon — opens two square quick actions:
  - Brightness — repeats Android brightness-down keycode 220 twenty times, expands Quick Settings, waits two seconds, then taps at (50, 50), matching the supplied batch-file sequence.
  - Wi-Fi mirroring — launches scrcpy for the currently selected ADB device. It works over USB as well as Wi-Fi.
- Right-click the tray icon — opens a standard Windows popup menu. It is placed to the right of and above the pointer when screen space allows, uses the system's normal outside-click dismissal, and includes connection, auto-connect, Brightness, scrcpy mirroring, clipboard sync, Settings, and Exit controls. The menu uses standard Windows text and checkmarks; no custom menu icons are applied.
- Clipboard sync (PC ↔ phone) — enables automatic text clipboard synchronization. Windows clipboard text is sent to Android when the clipboard changes; scrcpy handles Android-to-Windows updates. The background scrcpy process has no video, audio, window, or console.
- Settings — a modeless General / Shortcuts window. It explains each setting on hover, accepts an scrcpy folder or executable path, and keeps the tray menu available while open. The mirror-arguments box accepts one space-separated command line and wraps visually. `ver2` includes a masked phone-unlock PIN field, an Unlock widget button, and separate controls to hide widget buttons or the entire widget.

### Phone unlock quick action

The optional numeric PIN is protected with Windows DPAPI for the current Windows user before it is written to the ADB Buddy settings file. The PIN is never written to the log or passed to ADB as literal text: the Unlock quick action wakes the display, swipes to the PIN screen, waits for the keypad animation, then sends numeric Android key events. A wrong PIN can still be rejected by the phone's own lock-screen policy. Leave the PIN field blank to keep an existing PIN, or use the clear-PIN checkbox to remove it.

The left-click widget can independently hide Unlock, Brightness, or Mirror. Disabling all three automatically disables the widget; the right-click menu actions remain available.

### Clipboard helper

Android does not provide a reliable general-purpose adb shell command for setting the system clipboard on current Android releases. When clipboard sync is enabled, ADB Buddy installs a tiny companion APK using the already-authorized ADB connection. The companion has no launcher screen; ADB starts a transparent/no-display activity to write text to Android's clipboard. It is built by the repository's GitHub Actions workflow and embedded inside AdbBuddy.exe.

Clipboard synchronization currently handles plain text up to 16,000 characters. Clipboard data is sensitive: copying PC text to Android makes it available in the Android clipboard, where apps with clipboard access may read it. Avoid using the feature for passwords or other secrets.

## scrcpy mirror arguments

The default mirror arguments are stored and shown as one space-separated line:

    --gamepad=uhid --no-audio --no-mouse-hover --keep-active --background-color=000

Edit them in Settings. The arguments box wraps visually but is parsed as one command line; use quotes around values containing spaces. In the Shortcuts tab, you can change scrcpy's shortcut modifier (the MOD key). scrcpy does not support remapping individual shortcut actions. ADB Buddy uses scrcpy-noconsole.vbs with wscript.exe when that script is beside scrcpy.exe, preventing the console window from appearing. Otherwise it starts scrcpy.exe with Windows console creation disabled.

## Build a standalone executable

Use the repository's Actions tab and run Build self-contained Windows app. The workflow builds the Android clipboard helper first, embeds it in the Windows app, and publishes AdbBuddy.exe as the AdbBuddy-win-x64 artifact. The PC where you run the finished executable does not need the .NET or Android SDK.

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