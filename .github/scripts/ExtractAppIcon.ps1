$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.Drawing

$sourceCode = @'
using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;

public static class AdbBuddyIconExtractor
{
    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ExtractIconEx(string file, int iconIndex,
        [Out] IntPtr[] largeIcons, [Out] IntPtr[] smallIcons, uint iconCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    public static bool Save(string source, int resourceId, string destination)
    {
        IntPtr[] large = { IntPtr.Zero };
        IntPtr[] small = { IntPtr.Zero };
        try
        {
            uint count = ExtractIconEx(source, -Math.Abs(resourceId), large, small, 1);
            IntPtr handle = large[0] != IntPtr.Zero ? large[0] : small[0];
            if (count == 0 || handle == IntPtr.Zero)
                return false;

            using (Icon icon = (Icon)Icon.FromHandle(handle).Clone())
            using (FileStream stream = File.Create(destination))
                icon.Save(stream);

            return true;
        }
        finally
        {
            if (large[0] != IntPtr.Zero)
                DestroyIcon(large[0]);
            if (small[0] != IntPtr.Zero)
                DestroyIcon(small[0]);
        }
    }
}
'@

Add-Type -TypeDefinition $sourceCode

$resourceDirectory = Join-Path $PWD 'src\Resources'
New-Item -ItemType Directory -Path $resourceDirectory -Force | Out-Null
$iconPath = Join-Path $resourceDirectory 'AdbBuddy.ico'

$iconSources = @(
    (Join-Path $env:WINDIR 'SystemResources\shell32.dll.mun'),
    (Join-Path $env:WINDIR 'System32\shell32.dll')
)

$iconCreated = $false
foreach ($source in $iconSources) {
    if ((Test-Path $source) -and [AdbBuddyIconExtractor]::Save($source, 310, $iconPath)) {
        Write-Host "Extracted shell32.dll,-310 from $source"
        $iconCreated = $true
        break
    }
}

if (-not $iconCreated -or -not (Test-Path $iconPath) -or (Get-Item $iconPath).Length -lt 22) {
    throw "Could not extract shell32.dll,-310. The executable icon must match the widget mirroring icon."
}

Write-Host "Created executable icon: $iconPath ($((Get-Item $iconPath).Length) bytes)"