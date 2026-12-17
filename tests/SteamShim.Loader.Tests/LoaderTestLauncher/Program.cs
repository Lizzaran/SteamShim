using System.Diagnostics;

namespace SteamShim.Loader.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"launcher_{Environment.ProcessId}.txt"), "start");
        Console.WriteLine($"[LoaderTestLauncher] pid={Environment.ProcessId}");
        Thread.Sleep(300);
        // Optional argument: directory holding LoaderTestTarget.exe. Existing
        // scenarios pass no argument and keep using the launcher folder.
        string targetDir = args.Length > 0 && Directory.Exists(args[0]) ? args[0] : AppContext.BaseDirectory;
        string exe = Path.Combine(targetDir, "LoaderTestTarget.exe");
        using Process p = Process.Start(
            new ProcessStartInfo(exe, "from-launcher") { UseShellExecute = false }
        )!;
        p.WaitForExit();
        Console.WriteLine($"[LoaderTestLauncher] child exited with {p.ExitCode}");
        return p.ExitCode;
    }
}
