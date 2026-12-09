# ADB Buddy (Windows tray app)

ADB Buddy discovers the current Android Wireless debugging connection endpoint through mDNS, connects to it with ADB, and targets that exact serial for scrcpy and helper actions. The default phone IPv4 is `192.168.1.141`.

## Requirements

- Windows 10/11 x64.
- Android with **Developer options → Wireless debugging** enabled and paired with this PC once.
- Android SDK Platform-Tools (`adb.exe`).
- scrcpy for mirroring and clipboard-only control. The app searches `PATH` and common SDK locations, or you can select the executable in Settings.
- For the Start menu shortcut updater: `scrcpy-noconsole.vbs` must be beside `scrcpy.exe` (it is included in the official Windows scrcpy archive).

## Build

On Windows with the .NET 8 SDK:

```bat
publish.bat
```

Or run the **Build self-contained Windows app** GitHub Actions workflow and download the `AdbBuddy-win-x64` artifact.

## Tray menu

- **Left-click or right-click** the tray icon to open the same menu.
- **Connect now** discovers the current `_adb-tls-connect._tcp` service and connects to its current IP/port.
- **Auto-connect** checks every five seconds.
- **Clipboard-only scrcpy (toggle)** starts/stops a scrcpy control-only session with `--no-video --no-audio`. It intentionally does **not** use `--no-window`: the control window must remain available to receive the keyboard. Focus that window and press **Ctrl+V** to synchronize the Windows clipboard to Android and paste. Text copied on Android continues to synchronize automatically back to Windows. This is scrcpy's documented control-only and clipboard behavior.
- **Start scrcpy mirror** starts a normal mirror with the preferred options `--gamepad=uhid --no-audio --no-mouse-hover --keep-active --background-color=000`.
- **Brightness** executes the saved brightness shortcut against the selected device: 19 brightness-up key events, expand quick settings, wait two seconds, then tap at (50, 50).
- **Keep “w” Start menu shortcut updated** creates/updates `ADB Buddy\w - Phone Mirror.lnk`. It invokes `wscript.exe` with scrcpy's `scrcpy-noconsole.vbs` and the currently discovered `--serial`. When the mDNS port changes, ADB Buddy updates the shortcut so Windows Search can launch the new endpoint without opening a console window.
- **Settings** changes the phone IPv4 and executable paths.
- **Start with Windows** enables/disables startup.
- **Open log** opens `%APPDATA%\AdbBuddy\adb-buddy.log`.

The app launches scrcpy without an attached CMD window. Clipboard-only scrcpy output is captured in the log file; normal mirror launch is silent, and the scrcpy window is shown on its own.

## Multiple ADB devices / stale 5555 connection

ADB Buddy selects the device matching the current mDNS endpoint and passes its exact serial to scrcpy using `--serial`. For example, when both `192.168.1.141:35277` and `192.168.1.141:5555` are listed, the app launches scrcpy with:

```bat
scrcpy --serial 192.168.1.141:35277 --gamepad=uhid --no-audio --no-mouse-hover --keep-active --background-color=000
```

The port is discovered dynamically; the Start menu shortcut updater rewrites the shortcut when it changes.

## Notes

- Pair the PC once using `adb pair PHONE_IP:PAIRING_PORT`. The app uses the separate `_adb-tls-connect._tcp` service for the actual connection.
- No Shizuku permission or Android companion APK is required.
- The app does not force legacy TCP port 5555. The old 5555 connection may remain listed in `adb devices`; the app and its shortcut explicitly target the discovered wireless-debugging endpoint.
- Clipboard-only mode needs the scrcpy control window to be focusable. `--no-window` is deliberately omitted because it removes the place that receives Ctrl+V.
