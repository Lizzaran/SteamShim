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

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, EntryPoint = "GetProcAddress")]
    private static extern nint GetProcAddressOrdinal(nint module, nint ordinal);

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
            // The final x64 shim hides the contract names; pinned ordinal 50.
            attach = GetProcAddressOrdinal(ours, (nint)50);
        }
        if (attach == 0)
        {
            Console.WriteLine("ERROR: SteamShim_Attach is not exported ( nor pinned ordinal 50 ).");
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

        // 4b) Inspect steam_api internals: does the client cache hold our
        //     wrapper or the raw original? BEFORE the persona test, since
        //     AVs are fatal. The offsets were derived from ONE build
        //     ( Pyramids' steam_api64.dll ) and are NOT a stable contract:
        //     the mapped module is validated first and a mismatching build
        //     gets a clear message instead of a blind dereference of
        //     whatever bytes happen to sit there.
        const long OffFactory = 0x49828;
        const long OffClientCache = 0x49820;
        const long OffPipe = 0x49830;
        const long OffUser = 0x49834;
        try
        {
            var imageSize = ReadImageSize(steamApi, out var headerReason);
            if (imageSize == 0)
            {
                Console.WriteLine(
                    $"steam_api internals skipped - module header unreadable ({headerReason})."
                );
            }
            else if (OffUser + 8 > imageSize)
            {
                Console.WriteLine(
                    "steam_api internals skipped - this steam_api64.dll is too small for the "
                        + $"derived offsets ( image 0x{imageSize:X} < 0x{OffUser + 8:X} ); re-derive "
                        + "them for this build before inspecting it."
                );
            }
            else
            {
                var factory = ReadQwordChecked(steamApi + OffFactory, "factory pointer");
                var cachedClient = ReadQwordChecked(steamApi + OffClientCache, "client cache");
                var pipe = (int)ReadQwordChecked(steamApi + OffPipe, "pipe handle");
                var user = (int)ReadQwordChecked(steamApi + OffUser, "user handle");
                Console.WriteLine($"steam_api internals: pipe={pipe} user={user} factory=0x{factory:X}");
                Console.WriteLine($"  cachedClient=0x{cachedClient:X}");
                if (factory < (long)steamApi || factory >= (long)steamApi + imageSize)
                {
                    Console.WriteLine(
                        "  NOTE: the factory pointer lies outside the module - these offsets "
                            + "do not match this build, treat the values above as unreliable."
                    );
                }

                if (cachedClient != 0)
                {
                    var vtable = ReadQwordChecked(cachedClient, "cached client vtable");
                    var slot12 = ReadQwordChecked(vtable + 12 * 8, "cached client vtable slot 12");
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
                var vtable = ReadQwordChecked(instance, "interface vtable");
                var slot0 = ReadQwordChecked(vtable, "interface vtable slot 0");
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

        if (info.State != 0x1000) // MEM_COMMIT
        {
            return false;
        }

        // The whole span must stay inside the one committed region.
        return (ulong)(address.ToInt64() - info.BaseAddress) + (ulong)bytes <= info.RegionSize;
    }

    /// <summary>
    /// Single guarded dereference: unreadable targets throw a named error
    /// instead of taking the process down - foreign-build pointers are an
    /// expected diagnostic outcome here, never an access violation.
    /// </summary>
    private static unsafe long ReadQwordChecked(long address, string what)
    {
        if (!IsReadable((nint)address, 8))
        {
            throw new InvalidOperationException($"unreadable {what} at 0x{address:X}");
        }

        return *(long*)address;
    }

    /// <summary>SizeOfImage straight from the mapped PE headers ( build check for the derived offsets ).</summary>
    private static unsafe long ReadImageSize(nint module, out string reason)
    {
        reason = "";
        if (!IsReadable(module, 0x40))
        {
            reason = "DOS header";
            return 0;
        }

        var peOffset = *(int*)((long)module + 0x3C);
        if (peOffset <= 0 || !IsReadable((nint)((long)module + peOffset), 24 + 56 + 8))
        {
            reason = "PE header";
            return 0;
        }

        var pe = (long)module + peOffset;
        if (*(int*)pe != 0x00004550)
        {
            reason = "PE signature";
            return 0;
        }

        // Optional header ( PE32+ ): SizeOfImage sits at offset 56.
        var size = *(int*)(pe + 24 + 56);
        if (size <= 0)
        {
            reason = "SizeOfImage";
            return 0;
        }

        return size;
    }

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
