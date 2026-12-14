# Get AdbBuddy.exe without installing .NET on your PC

The GitHub Actions workflow builds a small Android clipboard helper APK, embeds it into the Windows application, then publishes a self-contained Windows x64 executable.

1. Open the repository's Actions tab.
2. Select Build self-contained Windows app.
3. Click Run workflow.
4. When both build jobs complete, open the Windows build job and download the AdbBuddy-win-x64 artifact.
5. Extract the artifact and run AdbBuddy.exe.

The .NET 8 SDK and Android SDK are used only on the hosted GitHub build runners. Neither SDK is required on the PC where you run ADB Buddy.

The finished executable still uses your existing adb.exe and (for scrcpy features) your existing scrcpy installation. When you first enable clipboard sync, ADB Buddy installs the bundled no-UI clipboard helper APK on the currently connected Android device.

For a local Windows build, install the .NET 8 SDK, build android/app with Android SDK / Gradle, copy android/app/build/outputs/apk/debug/app-debug.apk to src/Resources/AdbBuddyClipboard.apk, then run publish.bat.