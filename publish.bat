@echo off
setlocal
cd /d "%~dp0src"
dotnet publish AdbBuddy.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true -o "%~dp0publish"
if errorlevel 1 (
  echo Publish failed. Install the .NET 8 SDK for Windows and retry.
  exit /b 1
)
echo.
echo Built: %~dp0publish\AdbBuddy.exe
