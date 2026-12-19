using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim.Loader.Tests;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static int Main(string[] args)
    {
        string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"target_{Environment.ProcessId}.txt"), string.Join(" ", args));
        Console.WriteLine($"[LoaderTestTarget] pid={Environment.ProcessId} args='{string.Join("|", args)}'");

        // Error-mode observability ( opt-in through the test environment so the
        // long-standing scenarios stay untouched ): the loader suppresses the
        // target's process-wide hard-error mode for the injection and must
        // restore the previous value afterwards. The initial marker is written
        // before the optional -errormode=<n> is applied ( attach scenarios use a
        // known non-zero previous mode ); the final marker is refreshed
        // continuously so tests can read the settled value while the target is
        // still alive.
        bool trackErrorMode = Environment.GetEnvironmentVariable("LOADERTEST_TRACK_ERRORMODE") == "1";
        int spinMs = ParseMillisecondsArg(args, "-spinms=");
        if (trackErrorMode)
        {
            WriteErrorModeMarker(dir, "initial", GetErrorMode());
            string? errorModeArg = Array.Find(args, a =>
                a.StartsWith("-errormode=", StringComparison.OrdinalIgnoreCase)
            );
            if (errorModeArg is not null)
            {
                string raw = errorModeArg["-errormode=".Length..];
                uint parsed = 0;
                bool parsedOk = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? uint.TryParse(
                        raw[2..],
                        NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture,
                        out parsed
                    )
                    : uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed);
                if (parsedOk)
                {
                    SetErrorMode(parsed);
                }
            }
            if (spinMs <= 0)
            {
                var tracker = new Thread(() =>
                {
                    while (true)
                    {
                        try
                        {
                            WriteErrorModeMarker(dir, "final", GetErrorMode());
                        }
                        catch
                        {
                            // Marker directory removed/blocked: keep the target alive.
                        }
                        Thread.Sleep(25);
                    }
                })
                {
                    IsBackground = true,
                };
                tracker.Start();
            }
        }

        // -spinms keeps the main thread in a non-alertable CPU loop. A classic
        // QueueUserAPC is never delivered there; the spin ends with a final
        // error-mode snapshot instead of a background tracker thread, so a
        // loader under test can be observed restoring the target's mode.
        if (spinMs > 0)
        {
            File.WriteAllText(
                Path.Combine(dir, $"spintid_{Environment.ProcessId}.txt"),
                GetCurrentThreadId().ToString(CultureInfo.InvariantCulture)
            );
            var spin = Stopwatch.StartNew();
            while (spin.ElapsedMilliseconds < spinMs)
            {
                Thread.SpinWait(2000);
            }
            if (trackErrorMode)
            {
                WriteErrorModeMarker(dir, "final", GetErrorMode());
            }
            return 0;
        }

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
        // LOADERTEST_TARGET_LIFETIME_MS overrides the lifetime for scenarios
        // that must observe the target ( and its per-process map ) while it is
        // still alive.
        int lifetimeMs = Array.Exists(args, a => a.Equals("-waitlong", StringComparison.OrdinalIgnoreCase))
            ? 15000
            : 2500;
        if (
            int.TryParse(
                Environment.GetEnvironmentVariable("LOADERTEST_TARGET_LIFETIME_MS"),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int configuredLifetime
            )
            && configuredLifetime > 0
        )
        {
            lifetimeMs = configuredLifetime;
        }
        Thread.Sleep(lifetimeMs);
        return 0;
    }

    private static int ParseMillisecondsArg(string[] args, string prefix)
    {
        foreach (string arg in args)
        {
            if (
                arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(
                    arg[prefix.Length..],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int value
                )
                && value > 0
            )
            {
                return value;
            }
        }
        return 0;
    }

    private static void WriteErrorModeMarker(string dir, string kind, uint mode)
    {
        string path = Path.Combine(dir, $"error_{kind}_{Environment.ProcessId}.txt");
        string temp =
            path + "." + Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture) + ".tmp";
        File.WriteAllText(temp, mode.ToString(CultureInfo.InvariantCulture));
        File.Move(temp, path, overwrite: true);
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
            int delayMs =
                Environment.GetEnvironmentVariable("LOADERTEST_CONSUME_MAP_FAST") == "1" ? 300 : 3000;
            if (
                int.TryParse(
                    Environment.GetEnvironmentVariable("LOADERTEST_CONSUME_MAP_DELAY_MS"),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int configuredDelay
                )
                && configuredDelay >= 0
            )
            {
                delayMs = configuredDelay;
            }
            Thread.Sleep(delayMs);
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
