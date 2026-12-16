namespace SteamShim.Loader.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"target_{Environment.ProcessId}.txt"), string.Join(" ", args));
        Console.WriteLine($"[LoaderTestTarget] pid={Environment.ProcessId} args='{string.Join("|", args)}'");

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
}
