using System.Diagnostics;
using System.Runtime.InteropServices;

// Hot-path benchmark for the shim's process-global hooks.
//
// mode "ref"  : clean process, no DLL loaded - the raw OS call cost.
// mode "hook": loads SteamShim.dll ( self-bootstrap installs the hooks ),
//               waits for the attach, then measures the SAME calls through
//               the installed hook chain.
//
// The harness prints one line per round so an outer runner can INTERLEAVE
// ref/hook processes ( machine load drifts over minutes - only interleaved
// rounds give honest overhead numbers ).
//
// Both modes run the SAME call sequence: LoadLibraryW followed by
// FreeLibraryW ( a balanced pair keeps the module reference count stable
// across the 170k calls - the hook-vs-ref delta stays honest ).

internal static unsafe class Program
{
    private const int RegIterations = 200_000;
    private const int LoadIterations = 50_000;
    private const int Rounds = 3;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        nint key,
        string name,
        nint reserved,
        nint type,
        nint data,
        nint size
    );

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyW(nint key, string subKey, out nint result);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(nint key);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadLibraryW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool FreeLibrary(nint module);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, EntryPoint = "GetProcAddress")]
    private static extern nint GetProcAddress(nint module, string name);

    [DllImport("kernel32.dll", ExactSpelling = true, EntryPoint = "GetProcAddress")]
    private static extern nint GetProcAddressOrdinal(nint module, nint ordinal);

    private static nint HkeyCurrentUser => unchecked((nint)(long)0x80000001);

    private static void Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "ref";
        if (mode == "hook")
        {
            var shim = LoadLibraryW("SteamShim.dll");
            if (shim == 0)
            {
                Console.WriteLine("FATAL: SteamShim.dll not loadable next to the bench exe.");
                Environment.Exit(1);
            }

            // The shim stays loaded for the rest of the process: it is a
            // NativeAOT module with process-global hooks pointing into it -
            // a FreeLibrary would unmap live hook targets. The process exits
            // right after the measurement.
            var attach = GetProcAddress(shim, "SteamShim_Attach");
            if (attach == 0)
            {
                // The final x64 shim hides the contract names; pinned ordinal 50.
                attach = GetProcAddressOrdinal(shim, (nint)50);
            }
            if (attach != 0)
            {
                ((delegate* unmanaged[Cdecl]<nint, byte>)attach)(shim);
            }
        }

        nint keyHandle;
        var openStatus = RegOpenKeyW(HkeyCurrentUser, "Software", out keyHandle);
        if (openStatus != 0)
        {
            Console.WriteLine($"FATAL: RegOpenKeyW {openStatus}");
            Environment.Exit(1);
        }

        // Warmup ( also completes the attach round trip in hook mode ).
        for (var i = 0; i < 20_000; i++)
        {
            RegQueryValueExW(keyHandle, "SteamShimBenchName", 0, 0, 0, 0);
            var kernel32 = LoadLibraryW("kernel32.dll");
            if (kernel32 != 0)
            {
                FreeLibrary(kernel32);
            }
        }

        for (var round = 1; round <= Rounds; round++)
        {
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < RegIterations; i++)
            {
                RegQueryValueExW(keyHandle, "SteamShimBenchName", 0, 0, 0, 0);
            }

            sw.Stop();
            var regNs = sw.Elapsed.TotalNanoseconds / RegIterations;

            sw.Restart();
            for (var i = 0; i < LoadIterations; i++)
            {
                var kernel32 = LoadLibraryW("kernel32.dll");
                if (kernel32 != 0)
                {
                    FreeLibrary(kernel32);
                }
            }

            sw.Stop();
            var loadNs = sw.Elapsed.TotalNanoseconds / LoadIterations;
            Console.WriteLine($"ROUND {round} {mode} reg={regNs:F0} load={loadNs:F0}");
        }

        _ = RegCloseKey(keyHandle);
    }
}
