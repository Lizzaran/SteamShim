using System.Diagnostics;
using System.Text.Json;
using SteamShim;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Store;

public sealed partial class LauncherTests
{
    // Use warm median timings for comparison and allocation budgets for the automated gate.
    // Disk latency and machine load do not determine pass or fail.
    internal void RunBenchmarks()
    {
        const int count = 3000;
        var path = root.CreateSubdirectory("bench-library").FullName;
        using var library = new GameLibrary(path);
        var data = new LibraryDocument();
        for (int i = 1; i <= count; i++)
            data.Games.Add(
                new GameRecord
                {
                    Id = i,
                    Folder = Path.Combine(path, $"F{i}"),
                    Title = $"Game {i:D4}",
                }
            );
        File.WriteAllBytes(
            library.LibraryPath,
            JsonSerializer.SerializeToUtf8Bytes(data, LibraryJsonContext.Default.LibraryDocument)
        );
        var refresh = Measure("library refresh (3000)", () => library.LoadGames().Count, count, 3_000_000);
        foreach (
            var (label, folder, expected) in new[]
            {
                ("first", data.Games[0].Folder, 1),
                ("last", data.Games[^1].Folder, count),
                ("missing", Path.Combine(path, "missing"), 0),
            }
        )
        {
            var lookup = Measure(
                $"cached folder lookup ({label} of 3000)",
                () => (int)(library.FindByFolder(folder)?.Id ?? 0),
                expected,
                8_192
            );
            if (lookup > refresh / 4)
                throw new InvalidOperationException(
                    "Cached lookup approached the cost of a full library refresh."
                );
        }
        var ini = new IniDocument();
        for (int i = 0; i < 20000; i++)
            ini.Set("Stats", $"sample-{i}", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Measure("UTF-8 export (20000)", () => ini.ToUtf8Bytes().Length, ini.ToUtf8Bytes().Length, 700_000);
        var rows = Enumerable.Range(1, count).Select(i => new StoreItem((uint)i, $"Sample {i}")).ToArray();
        var words = StoreSearch.FilterWords("Sample 3000");
        Measure("catalog filter (3000)", () => rows.Count(r => StoreSearch.Matches(r, words)), 1, 4_096);
    }

    private static double Measure(string name, Func<int> operation, int expected, long budget)
    {
        for (int i = 0; i < 3; i++)
            operation();
        var elapsed = new double[11];
        var bytes = new long[11];
        for (int i = 0; i < elapsed.Length; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            int actual = operation();
            elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bytes[i] = GC.GetAllocatedBytesForCurrentThread() - before;
            if (actual != expected)
                throw new InvalidOperationException($"Unexpected result in {name}.");
        }
        Array.Sort(elapsed);
        Array.Sort(bytes);
        Console.WriteLine($"{name}   {elapsed[5]:F4} ms   {bytes[5]} bytes allocated");
        if (bytes[5] > budget)
            throw new InvalidOperationException($"{name} exceeded the allocation budget of {budget} bytes.");
        return elapsed[5];
    }
}
