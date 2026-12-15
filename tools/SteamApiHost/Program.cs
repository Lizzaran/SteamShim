using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

// Minimal diagnostic host: loads our SteamShim.dll (SteamShim_Attach) and then
// the game's steam_api64.dll, calls SteamAPI_InitFlat and prints the failure
// reason. This makes it possible to iterate the init chain in seconds without
// launching the full game every time.
// Usage: SteamApiHost <our-dll> <game-steam_api64.dll> [working-directory]

internal static class Program
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint LoadLibraryW(string path);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern nint GetProcAddress(nint module, string name);

    [UnmanagedCallersOnly]
    private static byte AttachShim(nint module) => 0;

    private static unsafe int Main(string[] args)
    {
        // Own log (SH_LOG): additionally route console output to a file so the
        // results survive under the loader, where no console can be observed.
        var logPath = Environment.GetEnvironmentVariable("SH_LOG");
        StreamWriter? logWriter = null;
        if (logPath is { Length: > 0 })
        {
            try
            {
                logWriter = File.AppendText(logPath);
                logWriter.AutoFlush = true;
                var consoleOut = Console.Out;
                Console.SetOut(
                    Encoding.UTF8.Equals(Console.OutputEncoding)
                        ? logWriter
                        : TextWriter.Synchronized(logWriter)
                );
                _ = consoleOut;
            }
            catch (Exception) { }
        }

        // Launcher-capable: without CLI arguments the ENV variables SH_DLL,
        // SH_API, SH_CWD, SH_APPID are evaluated (for tests under the loader).
        if (args.Length < 2)
        {
            args =
            [
                Environment.GetEnvironmentVariable("SH_DLL") ?? "",
                Environment.GetEnvironmentVariable("SH_API") ?? "",
                Environment.GetEnvironmentVariable("SH_CWD") ?? "",
            ];
            var appId = Environment.GetEnvironmentVariable("SH_APPID");
            if (!string.IsNullOrEmpty(appId))
            {
                args = [.. args, "x", appId];
            }
        }

        if (args.Length < 2 || args[0].Length == 0 || args[1].Length == 0)
        {
            Console.WriteLine(
                "Usage: SteamApiHost <SteamShim.dll> <steam_api64.dll> [cwd] [facepunch] [appid]"
                    + "  (alternatively ENV: SH_DLL/SH_API/SH_CWD/SH_APPID)"
            );
            return 2;
        }

        if (args.Length >= 3)
        {
            Environment.CurrentDirectory = args[2];
        }

        Console.WriteLine($"CWD: {Environment.CurrentDirectory}");

        // 1) Load our module and run the bootstrap - SHIM_DEBUG_LOG/SHIM_TRACE
        // are controlled via the environment.
        var ours = LoadLibraryW(args[0]);
        if (ours == 0)
        {
            Console.WriteLine($"ERROR: LoadLibrary({args[0]}) -> {Marshal.GetLastWin32Error()}");
            return 1;
        }
        Console.WriteLine($"SteamShim loaded: 0x{ours:X}");

        var attach = GetProcAddress(ours, "SteamShim_Attach");
        if (attach == 0)
        {
            Console.WriteLine("ERROR: SteamShim_Attach is not exported.");
            return 1;
        }

        var attachFn = (delegate* unmanaged[Cdecl]<nint, byte>)attach;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SH_NO_ATTACH")))
        {
            // DllMain proof mode: NO explicit attach - if the module initializer
            // (default load bootstrap) is working, the AttachCore lines still
            // appear in the SHIM_DEBUG_LOG.
            Console.WriteLine("SH_NO_ATTACH set - waiting for self-bootstrap (ModuleInit)...");
            System.Threading.Thread.Sleep(2500);
            Console.WriteLine($"attached status via second call: {attachFn(ours)} (1 = someone attached)");
        }
        else
        {
            var attached = attachFn(ours);
            Console.WriteLine($"SteamShim_Attach -> {attached}");
            if (attached == 0)
            {
                Console.WriteLine("Bootstrap failed - see the debug log.");
                return 1;
            }
        }

        // 2) Load the game's steam_api (it finds our module via the registry
        //    redirection).
        var steamApi = LoadLibraryW(args[1]);
        if (steamApi == 0)
        {
            Console.WriteLine($"ERROR: LoadLibrary({args[1]}) -> {Marshal.GetLastWin32Error()}");
            return 1;
        }
        Console.WriteLine($"steam_api loaded: 0x{steamApi:X}");

        // 2b) Exactly like Steamworks.NET: RestartAppIfNecessary first, then Init.
        var restart = GetProcAddress(steamApi, "SteamAPI_RestartAppIfNecessary");
        if (restart != 0)
        {
            var restartFn = (delegate* unmanaged[Cdecl]<uint, byte>)restart;
            var appId = args.Length >= 5 ? uint.Parse(args[4]) : 1445790u;
            var needsRestart = restartFn(appId);
            Console.WriteLine($"SteamAPI_RestartAppIfNecessary({appId}) -> {needsRestart}");
        }

        // 3) SteamAPI_InitFlat with a reason buffer when available (modern SDKs),
        //    otherwise the classic SteamAPI_Init.
        var initFlat = GetProcAddress(steamApi, "SteamAPI_InitFlat");
        if (initFlat != 0)
        {
            var buffer = Marshal.AllocHGlobal(1024);
            unsafe
            {
                *(byte*)buffer = 0;
            }
            var initFlatFn = (delegate* unmanaged[Cdecl]<nint, int, int>)initFlat;
            var result = initFlatFn(buffer, 1024);
            var reason = Marshal.PtrToStringAnsi(buffer) ?? "";
            Console.WriteLine($"SteamAPI_InitFlat -> {result} ({ReasonName(result)})");
            Console.WriteLine($"Reason: {reason}");
        }
        else
        {
            Console.WriteLine("SteamAPI_InitFlat not exported - using SteamAPI_Init.");
            var init = GetProcAddress(steamApi, "SteamAPI_Init");
            if (init == 0)
            {
                Console.WriteLine("ERROR: SteamAPI_Init is not exported.");
                return 1;
            }
            var initFn = (delegate* unmanaged[Cdecl]<byte>)init;
            var ok = initFn();
            Console.WriteLine($"SteamAPI_Init -> {ok}");
        }

        // 4b) Inspect steam_api internals (offsets are valid for Pyramids'
        //     steam_api64.dll): does the client cache hold our wrapper or the
        //     raw original? BEFORE the persona test, since AVs are fatal.
        const long OffFactory = 0x49828;
        const long OffClientCache = 0x49820;
        const long OffPipe = 0x49830;
        const long OffUser = 0x49834;
        try
        {
            var factory = ReadQword(steamApi + OffFactory);
            var cachedClient = ReadQword(steamApi + OffClientCache);
            var pipe = (int)ReadQword(steamApi + OffPipe);
            var user = (int)ReadQword(steamApi + OffUser);
            Console.WriteLine($"steam_api internals: pipe={pipe} user={user} factory=0x{factory:X}");
            Console.WriteLine($"  cachedClient=0x{cachedClient:X}");
            if (cachedClient != 0)
            {
                var vtable = ReadQword(cachedClient);
                var slot12 = ReadQword(vtable + 12 * 8);
                var oursBase = (long)ours;
                var realClient = (long)GetModuleHandleW("steamclient64.dll");
                var owner =
                    vtable >= oursBase && vtable < oursBase + 0x10000000 ? "OUR module"
                    : realClient != 0 && vtable >= realClient && vtable < realClient + 0x10000000
                        ? "REAL steamclient64"
                    : "unknown";
                Console.WriteLine($"  vtable=0x{vtable:X} slot12=0x{slot12:X} -> {owner}");
            }
        }
        catch (Exception error)
        {
            Console.WriteLine($"Internals read error: {error.Message}");
        }

        // 4) Sample accessors after init (informational only).
        foreach (var export in new[] { "SteamAPI_SteamFriends_v017", "SteamFriends" })
        {
            var accessor = GetProcAddress(steamApi, export);
            if (accessor == 0)
            {
                Console.WriteLine($"{export}: not exported");
                continue;
            }
            var fn = (delegate* unmanaged[Cdecl]<nint>)accessor;
            var instance = fn();
            Console.WriteLine($"{export} -> 0x{instance:X}");

            // Who is the returned object? vtable + slot0 + ownership.
            if (instance != 0)
            {
                var oursBase = (long)ours;
                var realClient = (long)GetModuleHandleW("steamclient64.dll");
                var vtable = ReadQword(instance);
                var slot0 = ReadQword(vtable);
                var owner =
                    vtable >= oursBase && vtable < oursBase + 0x10000000 ? "module image"
                    : realClient != 0 && vtable >= realClient && vtable < realClient + 0x10000000
                        ? "REAL steamclient64"
                    : "heap (our table or the original heap)";
                var slot0Owner = slot0 >= oursBase && slot0 < oursBase + 0x10000000 ? "OUR stub" : "foreign";
                Console.WriteLine($"  vtable=0x{vtable:X} ({owner}), slot0=0x{slot0:X} ({slot0Owner})");
            }

            // PersonaName end-to-end via the game's FLAT API.
            var getPersona = GetProcAddress(steamApi, "SteamAPI_ISteamFriends_GetPersonaName");
            if (instance != 0 && getPersona != 0)
            {
                var personaFn = (delegate* unmanaged[Cdecl]<nint, nint>)getPersona;
                var namePtr = personaFn(instance);
                // Print the RAW pointer FIRST (an AV while dereferencing is
                // fatal), check readability via VirtualQuery, only then decode.
                Console.WriteLine($"GetPersonaName -> ptr=0x{namePtr:X}");
                if (namePtr != 0 && IsReadable(namePtr, 64))
                {
                    Console.WriteLine($"GetPersonaName -> '{Marshal.PtrToStringAnsi(namePtr)}'");
                }
                else
                {
                    Console.WriteLine("GetPersonaName -> unreadable/NULL");
                }
            }
        }

        // 4c) Call every versioned accessor (like Steamworks.NET's wrapper
        //     construction) and report NULL results: those are the candidates
        //     where the game init breaks.
        var apiBytes = File.ReadAllBytes(args[1]);
        var apiText = Encoding.ASCII.GetString(apiBytes);
        var accessorNames = new Regex(@"SteamAPI_[A-Za-z0-9]+_v\d{3}")
            .Matches(apiText)
            .Select(match => match.Value)
            .Where(name => name != "SteamAPI_SteamFriends_v017")
            .Distinct()
            .OrderBy(name => name)
            .ToList();
        var nullAccessors = new List<string>();
        foreach (var accessorName in accessorNames)
        {
            var accessorExport = GetProcAddress(steamApi, accessorName);
            if (accessorExport == 0)
            {
                continue;
            }

            var accessorFn = (delegate* unmanaged[Cdecl]<nint>)accessorExport;
            var interfacePointer = accessorFn();
            if (interfacePointer == 0)
            {
                nullAccessors.Add(accessorName);
            }
        }
        Console.WriteLine(
            $"Versioned accessors: {accessorNames.Count} checked, {nullAccessors.Count} NULL"
                + (nullAccessors.Count > 0 ? " -> " + string.Join(", ", nullAccessors) : "")
        );

        // 5) Replay the Facepunch layer in isolation: exactly like the game,
        //    call SteamClient.Init and observe where it breaks.
        if (args.Length >= 4)
        {
            var facepunchPath = args[3];
            if (!File.Exists(facepunchPath))
            {
                Console.WriteLine($"Facepunch DLL missing: {facepunchPath}");
                return 0;
            }

            Console.WriteLine($"--- Facepunch replay ({facepunchPath}) ---");
            var facepunch = Assembly.LoadFrom(facepunchPath);
            var steamClientType = facepunch.GetType("Steamworks.SteamClient");
            if (steamClientType == null)
            {
                Console.WriteLine("Steamworks.SteamClient not found.");
                return 0;
            }

            var initMethod = steamClientType.GetMethod(
                "Init",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(uint) },
                null
            );
            if (initMethod == null)
            {
                foreach (var candidate in steamClientType.GetMethods())
                {
                    if (candidate.Name != "Init")
                    {
                        continue;
                    }
                    Console.WriteLine(
                        $"  Init candidate: {candidate} ({string.Join(", ", candidate.GetParameters().Select(p => p.ParameterType.Name))})"
                    );
                }
                return 0;
            }

            var appId = uint.Parse(args.Length >= 5 ? args[4] : "5458210");
            try
            {
                var task = initMethod.Invoke(null, new object[] { appId });
                Console.WriteLine($"SteamClient.Init({appId}) -> {task}");
                var nameProperty = steamClientType.GetProperty(
                    "Name",
                    BindingFlags.Public | BindingFlags.Static
                );
                if (nameProperty != null)
                {
                    var name = nameProperty.GetValue(null);
                    Console.WriteLine($"SteamClient.Name -> '{name}'");
                }
            }
            catch (Exception error)
            {
                Console.WriteLine(
                    $"SteamClient.Init ERROR: {error.InnerException?.Message ?? error.Message}"
                );
                Console.WriteLine(error.InnerException?.StackTrace ?? error.StackTrace);
            }
        }

        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string name);

    [DllImport("kernel32.dll")]
    private static extern nint VirtualQuery(long address, ref MemoryBasicInformation info, nint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public long BaseAddress;
        public long AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    private static unsafe bool IsReadable(nint address, int bytes)
    {
        var info = new MemoryBasicInformation();
        if (VirtualQuery(address, ref info, (nint)sizeof(MemoryBasicInformation)) == 0)
        {
            return false;
        }

        return info.State == 0x1000; // MEM_COMMIT
    }

    private static unsafe long ReadQword(long address) => *(long*)address;

    private static string ReasonName(int code) =>
        code switch
        {
            0 => "OK",
            1 => "FailedGeneric",
            2 => "NoSteamClient?? VersionMismatch",
            3 => "VersionMismatch",
            _ => $"code {code}",
        };
}
