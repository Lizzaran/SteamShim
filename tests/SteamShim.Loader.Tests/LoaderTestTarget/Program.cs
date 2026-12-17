using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim.Loader.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"target_{Environment.ProcessId}.txt"), string.Join(" ", args));
        Console.WriteLine($"[LoaderTestTarget] pid={Environment.ProcessId} args='{string.Join("|", args)}'");

        if (Environment.GetEnvironmentVariable("LOADERTEST_CONSUME_MAP") == "1")
        {
            var consumer = new Thread(DelayedMapConsumer) { IsBackground = true };
            consumer.Start();
        }

        // Observability only: if any 'steam_appid.txt' happens to sit next to
        // the exe while the target runs, report it ( the historical
        // loader-writes-the-file scenario was removed; this stays as a
        // neutral witness for future scenarios ).
        string appIdPath = Path.Combine(AppContext.BaseDirectory, "steam_appid.txt");
        if (File.Exists(appIdPath))
        {
            string appId = File.ReadAllText(appIdPath).Trim();
            File.WriteAllText(Path.Combine(dir, $"appid_{Environment.ProcessId}.txt"), appId);
            Console.WriteLine($"[LoaderTestTarget] steam_appid.txt present: '{appId}'");
        }

        // '-waitlong' keeps the process alive long enough for --attach
        // scenarios ( injection takes a moment to find the module list ).
        if (Array.Exists(args, a => a.Equals("-waitlong", StringComparison.OrdinalIgnoreCase)))
        {
            Thread.Sleep(15000);
        }
        else
        {
            Thread.Sleep(2500);
        }
        return 0;
    }

    private static void DelayedMapConsumer()
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            // Debug/HiddenMap child scenarios need the marker before the
            // target's normal 2.5 s lifetime ends; the fast mode is opt-in via
            // a test environment variable and leaves the existing scenarios
            // ( 3 s delayed consumption ) unchanged.
            Thread.Sleep(
                Environment.GetEnvironmentVariable("LOADERTEST_CONSUME_MAP_FAST") == "1" ? 300 : 3000
            );
            int pid = Environment.ProcessId;
            byte[] hash = SHA256.HashData(
                Encoding.UTF8.GetBytes("SteamShim.IniMap.v1:" + pid.ToString(CultureInfo.InvariantCulture))
            );
            string name = @"Local\" + Convert.ToHexString(hash.AsSpan(0, 16));
            using var file = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite);
            using var view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            int length = view.ReadInt32(0);
            if (length < 0 || length > view.Capacity - 8)
                return;
            byte[] payload = new byte[length];
            view.ReadArray(8, payload, 0, length);
            view.Write(5, (byte)1);
            view.Flush();
            string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"map_{pid}.txt"), Encoding.UTF8.GetString(payload));
        }
        catch
        {
            // Map not present or already released: no marker.
        }
    }
}
