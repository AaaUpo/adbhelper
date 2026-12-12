using System.Drawing;
using System.Runtime.InteropServices;

internal static class Program
{
    private const int MirrorIconResourceId = 310;

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern uint ExtractIconEx(
        string file,
        int iconIndex,
        [Out] IntPtr[] largeIcons,
        [Out] IntPtr[] smallIcons,
        uint iconCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    private static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Usage: IconExtractor <output.ico>");
            return 2;
        }

        try
        {
            var outputPath = Path.GetFullPath(args[0]);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

            var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var candidates = new[]
            {
                Path.Combine(windowsDirectory, "SystemResources", "shell32.dll.mun"),
                Path.Combine(Environment.SystemDirectory, "shell32.dll")
            };

            foreach (var candidate in candidates)
            {
                using var icon = TryExtract(candidate, MirrorIconResourceId);
                if (icon is null)
                    continue;

                using (var output = File.Create(outputPath))
                    icon.Save(output);
                var info = new FileInfo(outputPath);
                if (info.Length < 22)
                    throw new InvalidOperationException("The extracted icon file is unexpectedly small.");

                Console.WriteLine($"Extracted shell32.dll,-{MirrorIconResourceId} from {candidate}");
                Console.WriteLine($"Wrote {info.Length} bytes to {outputPath}");
                return 0;
            }

            throw new FileNotFoundException(
                $"Could not extract shell32.dll,-{MirrorIconResourceId} from the Windows icon resource files.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static Icon? TryExtract(string source, int resourceId)
    {
        if (!File.Exists(source))
            return null;

        IntPtr[] large = { IntPtr.Zero };
        IntPtr[] small = { IntPtr.Zero };
        try
        {
            var count = ExtractIconEx(source, -Math.Abs(resourceId), large, small, 1);
            var handle = large[0] != IntPtr.Zero ? large[0] : small[0];
            if (count == 0 || handle == IntPtr.Zero)
                return null;

            return (Icon)Icon.FromHandle(handle).Clone();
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
