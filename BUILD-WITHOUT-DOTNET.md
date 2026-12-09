# Get AdbBuddy.exe without installing .NET on your PC

This project includes a GitHub Actions workflow that builds a self-contained Windows x64 executable on a hosted Windows runner. The .NET 8 SDK is installed only on that temporary build machine; it is not required on the PC where you run AdbBuddy.

1. Create a new empty repository on GitHub.
2. Extract this ZIP and upload the **contents** of the `AdbBuddy` folder to the repository (keep the `.github` folder; if your file manager hides dot-folders, enable hidden items).
3. Open the repository's **Actions** tab and select **Build self-contained Windows app**.
4. Click **Run workflow**.
5. When the run completes, open it and download the `AdbBuddy-win-x64` artifact.
6. Extract the artifact and run `AdbBuddy.exe`.

The result targets Windows x64 and bundles the .NET runtime. It still uses your existing Android `adb.exe` and (if you use the scrcpy menu item) your existing `scrcpy.exe`.

You can also build locally with `publish.bat`, but that route requires the .NET 8 SDK on the build PC.
