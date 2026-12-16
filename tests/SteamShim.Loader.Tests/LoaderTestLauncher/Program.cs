using System.Diagnostics;

namespace SteamShim.Loader.Tests;

internal static class Program
{
    private static int Main()
    {
        string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"launcher_{Environment.ProcessId}.txt"), "start");
        Console.WriteLine($"[LoaderTestLauncher] pid={Environment.ProcessId}");
        Thread.Sleep(300);
        string exe = Path.Combine(AppContext.BaseDirectory, "LoaderTestTarget.exe");
        using Process p = Process.Start(
            new ProcessStartInfo(exe, "from-launcher") { UseShellExecute = false }
        )!;
        p.WaitForExit();
        Console.WriteLine($"[LoaderTestLauncher] child exited with {p.ExitCode}");
        return p.ExitCode;
    }
}
