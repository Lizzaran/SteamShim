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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SleepEx(uint milliseconds, bool alertable);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    // Used only by the loader-lock scenario: hold the process loader lock while
    // an earlier loadlib/nt injection stage is still pending, then let the
    // delayed load complete without ever becoming an APC success on its own.
    [DllImport("ntdll.dll")]
    private static extern int LdrLockLoaderLock(uint flags, out uint disposition, out UIntPtr cookie);

    [DllImport("ntdll.dll")]
    private static extern int LdrUnlockLoaderLock(uint flags, UIntPtr cookie);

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
        int holdMs = ParseMillisecondsArg(args, "-holdms=");
        int alertableWaitMs = ParseMillisecondsArg(args, "-alertablewait=");
        int lockLoaderMs = ParseMillisecondsArg(args, "-lockloader=");
        string? selfLoadPath = ParseStringArg(args, "-selfload=");
        bool spinMode =
            spinMs > 0
            || holdMs > 0
            || alertableWaitMs > 0
            || lockLoaderMs > 0
            || !string.IsNullOrEmpty(selfLoadPath);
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
            if (!spinMode)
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

        // The spin modes keep the main thread in a non-alertable CPU loop. A
        // classic QueueUserAPC is never delivered there; the main thread reports
        // its error mode before and after an optional later alertable wait, so a
        // loader under test can be observed keeping the suppression until the
        // queued APC actually ran.
        if (spinMode)
        {
            File.WriteAllText(
                Path.Combine(dir, $"spintid_{Environment.ProcessId}.txt"),
                GetCurrentThreadId().ToString(CultureInfo.InvariantCulture)
            );

            void SpinWaitFor(int milliseconds)
            {
                if (milliseconds <= 0)
                {
                    return;
                }
                var spin = Stopwatch.StartNew();
                while (spin.ElapsedMilliseconds < milliseconds)
                {
                    Thread.SpinWait(2000);
                }
            }

            // Optional: hold the process loader lock for a bounded time. An
            // earlier loadlib/nt remote thread of the loader blocks on it and
            // may complete its LoadLibraryW only after the injection stage
            // already timed out and fell back to the APC.
            bool loaderLockHeld = false;
            UIntPtr loaderLockCookie = UIntPtr.Zero;
            if (lockLoaderMs > 0)
            {
                int lockStatus = LdrLockLoaderLock(0, out _, out loaderLockCookie);
                loaderLockHeld = lockStatus == 0;
                File.WriteAllText(
                    Path.Combine(dir, $"lock_{Environment.ProcessId}.txt"),
                    $"status={lockStatus} held={loaderLockHeld}"
                );
            }

            SpinWaitFor(spinMs);
            if (loaderLockHeld)
            {
                SpinWaitFor(lockLoaderMs);
                int unlockStatus = LdrUnlockLoaderLock(0, loaderLockCookie);
                loaderLockHeld = false;
                File.WriteAllText(
                    Path.Combine(dir, $"unlock_{Environment.ProcessId}.txt"),
                    $"status={unlockStatus}"
                );
            }

            if (!string.IsNullOrEmpty(selfLoadPath))
            {
                // Target self-load at the exact injected path, while the queued
                // classic APC is still parked on this non-alertable thread.
                IntPtr selfLoaded = LoadLibraryW(selfLoadPath);
                File.WriteAllText(
                    Path.Combine(dir, $"selfload_{Environment.ProcessId}.txt"),
                    $"module=0x{selfLoaded.ToInt64():X}"
                );
            }

            SpinWaitFor(holdMs);
            if (trackErrorMode)
            {
                // Snapshot at the end of the non-alertable phase: a loader that
                // restored the hard-error mode on its bounded timeout would
                // show the old mode here instead of the quiet mode.
                WriteErrorModeMarker(dir, "spin", GetErrorMode());
            }
            if (alertableWaitMs > 0)
            {
                // A classic APC is delivered here. The queued completion stub
                // has to restore the target's previous error mode only after its
                // LoadLibraryW returned.
                SleepEx((uint)alertableWaitMs, true);
                bool lateLoaded = GetModuleHandleW("LoaderTestDll.dll") != IntPtr.Zero;
                File.WriteAllText(
                    Path.Combine(dir, $"lateapc_{Environment.ProcessId}.txt"),
                    $"loaded={lateLoaded} errorMode={GetErrorMode().ToString(CultureInfo.InvariantCulture)}"
                );
                // Give the loader a moment to observe the completion flag, clean
                // the completion stub and finish its own restore.
                Thread.Sleep(500);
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

    private static string? ParseStringArg(string[] args, string prefix)
    {
        foreach (string arg in args)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string value = arg[prefix.Length..].Trim().Trim('"');
                if (value.Length > 0)
                {
                    return value;
                }
            }
        }
        return null;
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
