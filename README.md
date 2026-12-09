# ADB Buddy (Windows tray app)

ADB Buddy watches Android's wireless-debugging mDNS service and runs `adb connect <phone-ip>:<current-port>` whenever the phone advertises a new port. It is designed for the Android Wireless debugging feature (the TLS service), not for legacy `adb tcpip 5555`.

**Default phone address:** `192.168.1.141` (editable from the tray menu).

## Why there is no Android APK

The Android device already advertises its current ADB TLS connection port as `_adb-tls-connect._tcp`. The Windows ADB client can discover that record using `adb mdns services`. A second Android app would need extra privileges such as Shizuku, and would duplicate data already being broadcast by Android. A fixed `5555` setup is a separate, legacy transport and is not necessary here.

## Requirements

- Windows 10 or 11.
- Android 11 or newer with **Developer options → Wireless debugging** enabled.
- Android SDK Platform-Tools (`adb.exe`). The app searches the usual Android SDK location and `PATH`, or you can point it to `adb.exe` in Settings.
- Optional: scrcpy in `PATH` or a path to `scrcpy.exe` in Settings.
- The phone and PC must be on the same Wi-Fi network, and the network must pass mDNS multicast traffic.

## First-time setup

1. On the phone, enable **Developer options → Wireless debugging** and allow it on your home Wi-Fi network.
2. Pair the PC once using the pairing port/code shown by the phone:
   - `adb pair PHONE_IP:PAIRING_PORT`
   - Enter the pairing code from the phone.
3. Verify the PC sees a connection service:
   - `adb mdns services`
   - Look for a row containing `_adb-tls-connect._tcp` and `192.168.1.141:<port>`.
4. Start ADB Buddy. It will poll mDNS every five seconds and connect to the currently advertised port. Pairing normally persists until you forget the PC or revoke ADB authorizations on the phone.

You do **not** pair using the connection port. The `_adb-tls-pairing._tcp` service is temporary and is only for the one-time pairing flow; the app watches `_adb-tls-connect._tcp`.

## Build

The project is a .NET 8 Windows Forms app. On a Windows machine with the .NET 8 SDK installed, run `publish.bat`. It creates a self-contained single-file build under `publish\AdbBuddy.exe`.

```bat
publish.bat
```

Then copy `publish\AdbBuddy.exe` anywhere and run it. The app lives in the system tray; right-click its tray icon for actions and settings.

## Tray menu

- **Connect now** — immediately discover and connect.
- **Auto-connect** — poll mDNS every five seconds while enabled.
- **Start clipboard-only scrcpy** — starts scrcpy with `--no-video --no-audio --no-window`, keeping the control/clipboard connection without opening the phone video window. This requires a scrcpy build that supports these options.
- **Start scrcpy mirror** — opens the normal scrcpy window.
- **Settings** — change the phone IPv4 or executable paths.
- **Start with Windows** — adds/removes the app from the current user's Windows startup registry key.
- **Open log** — opens `%APPDATA%\AdbBuddy\adb-buddy.log`.

## Troubleshooting

### `adb mdns services` does not show `_adb-tls-connect._tcp`

- Make sure Wireless debugging is enabled on the phone and that both devices are on the same Wi-Fi.
- Update Android SDK Platform-Tools.
- Run `adb mdns services` from a terminal. If it is empty, the app cannot discover the port either.
- Some guest Wi-Fi networks, access points with client isolation, VLANs, VPNs, or firewall rules block mDNS multicast. Allow local-network discovery / UDP multicast between the devices.
- On recent Platform-Tools, `adb server-status` reports `mdns_enabled`. If it is false, enable mDNS for ADB and restart the server as described in the Android developer documentation.

### The service is visible, but connection fails

- Pair the PC with the phone again if you revoked authorizations or selected **Forget** under the phone's paired devices.
- Confirm the phone's IP in Settings matches the configured IP in ADB Buddy.
- Make sure Windows Firewall allows `adb.exe` on your Private network.

### Clipboard-only mode

The tray action uses:

```bat
scrcpy --serial 192.168.1.141:PORT --no-video --no-audio --no-window
```

The app substitutes the live port and the ADB serial it discovered. Clipboard synchronization depends on scrcpy's control connection and your scrcpy version/device support.

## Notes

- ADB Buddy does not turn Wireless debugging on or bypass Android's pairing/authentication. You still approve the PC once.
- The app only connects to the configured IPv4 address (or the first discovered TLS service if the address is left blank).
- No phone-side Shizuku permission is requested.


## Build a standalone executable without installing .NET locally

See [BUILD-WITHOUT-DOTNET.md](BUILD-WITHOUT-DOTNET.md). A GitHub Actions workflow is included under `.github/workflows`; GitHub builds the self-contained Windows x64 executable, so the .NET SDK is not needed on the PC that runs the app.
