using System.Runtime.InteropServices;
using System.Text.Json;
using SteamShim;

unsafe partial class Program
{
    static void TestNativeInterfaces(string root, string iniPath, FixConfiguration config)
    {
        var init = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Native.Initialize;
        var hostIni = IniDocument.Load(iniPath);
        hostIni.Set("DLC", "110902", Utf8DlcName);
        hostIni.Save(iniPath);
        Check(init(Utf8(iniPath), Utf8(Path.Combine(root, "native")), 0) == 1, "native initialization");
        var table = (nint*)NativeMemory.AllocZeroed(64, (nuint)sizeof(nint));
        var original = (nint*)NativeMemory.AllocZeroed(2, (nuint)sizeof(nint));
        original[0] = (nint)table;
        expectedSelf = (nint)original;
        table[1] = (nint)(delegate* unmanaged[Cdecl]<nint, byte>)&OriginalBool;
        // Apps GetAppOwner: MSVC hidden return buffer follows this.
        table[20] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalSteamId;
        var apps = Native.Wrap((nint)original, "STEAMAPPS_INTERFACE_VERSION009");
        var v = *(nint**)apps;
        using (
            var tables = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "interface-tables.json"))
            )
        )
        using (
            var imported = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "imported-methods.json"))
            )
        )
        {
            var exactCatalogInterfaces = imported
                .RootElement.GetProperty("interfaces")
                .EnumerateObject()
                .Select(entry => entry.Name)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var entry in tables.RootElement.EnumerateObject())
            {
                // Header-derived tables take precedence over the hand-reconstructed
                // RVA tables. Only versions without such a table still exercise
                // the legacy fallback populated by this loop.
                if (exactCatalogInterfaces.Contains(entry.Name))
                {
                    continue;
                }
                var instance = Native.Wrap((nint)original, entry.Name);
                Check(instance != (nint)original, "reconstructed interface " + entry.Name);
                var functions = *(nint**)instance;
                var slots = entry.Value.GetProperty("functions").GetArrayLength();
                for (int i = 0; i < slots; i++)
                {
                    Check(functions[i] != 0, "assigned legacy slot");
                }
            }
        }

        Check(((delegate* unmanaged[Cdecl]<nint, byte>)v[1])(apps) == 1, "original this pointer restored");
        Check(((delegate* unmanaged[Cdecl]<nint, uint, byte>)v[6])(apps, 110902) == 1, "native DLC override");
        TestNativeUtf8DlcNames(apps);
        TestTrackAppUsageEventCopiesCGameId();
        ulong steamId = 0;
        ((delegate* unmanaged[Cdecl]<nint, nint, nint>)v[20])(apps, (nint)(&steamId));
        Check(steamId == 0x0110000100001234, "CSteamID hidden return ABI");
        Check(
            Native.Wrap((nint)original, "SteamClient999") == (nint)original,
            "unknown interface passes through"
        );
        Check(
            Native.ResolveInterfaceCategory("STEAMUSERSTATS_INTERFACE_VERSION014") == "UserStats"
                && Native.ResolveInterfaceCategory("SteamUser024") == "User"
                && Native.ResolveInterfaceCategory("STEAMUGC_INTERFACE_VERSION022") == "UGC"
                && Native.ResolveInterfaceCategory("STEAMREMOTESTORAGE_INTERFACE_VERSION017") == "Storage"
                && Native.ResolveInterfaceCategory("SteamUtils012") == "Utils"
                && Native.ResolveInterfaceCategory("SteamUnknown001") == null
                && Native.GetInterfaceCategory("STEAMUSERSTATS_INTERFACE_VERSION014") == null,
            "new interface versions inherit the category of their family"
        );
        var nativeStats = Native.Wrap((nint)original, "STEAMUSERSTATS_INTERFACE_VERSION013");
        v = *(nint**)nativeStats;
        var name = Utf8("native_float");
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, float, byte>)v[2])(nativeStats, name, 1.25f) == 1,
            "float setter in corrected MSVC slot 2"
        );
        float floatResult = 0;
        ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)v[0])(nativeStats, name, (nint)(&floatResult));
        Check(floatResult == 1.25f, "float getter in corrected MSVC slot 0");
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, int, byte>)v[3])(nativeStats, Utf8("native_int"), 42)
                == 1,
            "integer setter in corrected slot 3"
        );
        int intResult = 0;
        ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)v[1])(
            nativeStats,
            Utf8("native_int"),
            (nint)(&intResult)
        );
        Check(intResult == 42, "integer getter in corrected slot 1");
        var scoreHandle = ((delegate* unmanaged[Cdecl]<nint, ulong, int, int, nint, int, ulong>)v[30])(
            nativeStats,
            7,
            1,
            123,
            0,
            0
        );
        var get = (delegate* unmanaged[Cdecl]<int, ulong, nint, int, int, nint, byte>)&Native.GetCallResult;
        byte* score = stackalloc byte[32];
        byte failedByte = 1;
        Check(
            get(1, scoreHandle, (nint)score, 32, 1106, (nint)(&failedByte)) == 1
                && failedByte == 0
                && *(int*)(score + 16) == 123,
            "native leaderboard callback payload"
        );
        byte* message = stackalloc byte[24];
        var poll = (delegate* unmanaged[Cdecl]<int, nint, byte>)&Native.GetCallback;
        Check(
            poll(1, (nint)message) == 1 && *(int*)(message + 4) == 703 && *(int*)(message + 16) == 16,
            "native API-call-completed message layout"
        );
        ((delegate* unmanaged[Cdecl]<int, void>)&Native.FreeCallback)(1);
        table[7] = (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte>)&OriginalFriendGame;
        var friends = Native.Wrap((nint)original, "SteamFriends018");
        v = *(nint**)friends;
        byte* info = stackalloc byte[24];
        Check(
            ((delegate* unmanaged[Cdecl]<nint, ulong, nint, byte>)v[7])(friends, 1, (nint)info) == 1
                && *(ulong*)info == 70,
            "friend game ID rewrite after original call"
        );
        // Apps001 is now served by its header-derived static table rather than
        // the legacy fallback; its lone slot forwards to the real vtable[0].
        table[0] = (nint)(delegate* unmanaged[Cdecl]<nint, uint, nint, nint, int, int>)&OriginalAppData;
        var oldApps = Native.Wrap((nint)original, "STEAMAPPS_INTERFACE_VERSION001");
        v = *(nint**)oldApps;
        byte* appData = stackalloc byte[64];
        Check(
            ((delegate* unmanaged[Cdecl]<nint, uint, nint, nint, int, int>)v[0])(
                oldApps,
                1,
                Utf8("key"),
                (nint)appData,
                64
            ) == 64
                && Marshal.PtrToStringUTF8((nint)appData) == "steamshim",
            "Apps001 app data"
        );
        var inv = Native.Wrap((nint)original, "STEAMINVENTORY_INTERFACE_V003");
        v = *(nint**)inv;
        int resultHandle = 0;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, byte>)v[6])(inv, (nint)(&resultHandle)) == 1,
            "native inventory result creation"
        );
        var previousSteamId = Native.Runtime.SteamId;
        try
        {
            Native.Runtime.SteamId = 0x0110000100001234;
            Check(
                ((delegate* unmanaged[Cdecl]<nint, int, ulong, byte>)v[4])(
                    inv,
                    resultHandle,
                    Native.Runtime.SteamId
                ) == 1,
                "CheckResultSteamID accepts the current user"
            );
            Check(
                ((delegate* unmanaged[Cdecl]<nint, int, ulong, byte>)v[4])(
                    inv,
                    resultHandle,
                    0x0110000100005678
                ) == 0,
                "CheckResultSteamID rejects another user"
            );
            Check(
                ((delegate* unmanaged[Cdecl]<nint, int, ulong, byte>)v[4])(
                    inv,
                    resultHandle + 1,
                    Native.Runtime.SteamId
                ) == 0,
                "CheckResultSteamID rejects an unknown result"
            );
            Native.Runtime.SteamId = 0;
            Check(
                ((delegate* unmanaged[Cdecl]<nint, int, ulong, byte>)v[4])(
                    inv,
                    resultHandle,
                    0x0110000100005678
                ) == 0,
                "CheckResultSteamID rejects an unowned result when the current ID is unknown"
            );
        }
        finally
        {
            Native.Runtime.SteamId = previousSteamId;
        }
        uint itemCount = 0;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, int, nint, nint, byte>)v[1])(
                inv,
                resultHandle,
                0,
                (nint)(&itemCount)
            ) == 1
                && itemCount == 2,
            "native inventory size query"
        );
        byte* invItems = stackalloc byte[32];
        itemCount = 32;
        ((delegate* unmanaged[Cdecl]<nint, int, nint, nint, byte>)v[1])(
            inv,
            resultHandle,
            (nint)invItems,
            (nint)(&itemCount)
        );
        Check(
            *(ulong*)invItems == 100 && *(uint*)(invItems + 12) == 0x10001 && itemCount == 2,
            "native inventory item quantity/flags and used count"
        );
        var otherInv = Native.Wrap((nint)original, "STEAMINVENTORY_INTERFACE_V003");
        var otherV = *(nint**)otherInv;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, int, int>)otherV[0])(otherInv, resultHandle) == 8,
            "inventory wrapper isolation"
        );
        var updateHandle = ((delegate* unmanaged[Cdecl]<nint, ulong>)v[30])(inv);
        Check(updateHandle != 0, "StartUpdateProperties returns an update handle");
        Check(
            ((delegate* unmanaged[Cdecl]<nint, ulong, ulong, nint, nint, byte>)v[35])(
                inv,
                updateHandle,
                100,
                Utf8("rarity"),
                Utf8("gold")
            ) == 1,
            "SetProperty accepts the registered update handle"
        );
        int submitted = 0;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, ulong, nint, byte>)v[36])(
                inv,
                updateHandle,
                (nint)(&submitted)
            ) == 1
                && submitted == unchecked((int)updateHandle),
            "SubmitUpdateProperties completes the registered update handle"
        );
        uint propertySize = 64;
        byte* propertyBuffer = stackalloc byte[64];
        Check(
            ((delegate* unmanaged[Cdecl]<nint, int, uint, nint, nint, nint, byte>)v[2])(
                inv,
                resultHandle,
                0,
                Utf8("rarity"),
                (nint)propertyBuffer,
                (nint)(&propertySize)
            ) == 1
                && propertySize == 5
                && Marshal.PtrToStringUTF8((nint)propertyBuffer) == "gold",
            "GetResultItemProperty reports the bytes copied"
        );
        uint definitionPropertySize = 64;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, int, nint, nint, nint, byte>)v[22])(
                inv,
                100,
                Utf8("name"),
                (nint)propertyBuffer,
                (nint)(&definitionPropertySize)
            ) == 1
                && definitionPropertySize == 6
                && Marshal.PtrToStringUTF8((nint)propertyBuffer) == "Alpha",
            "GetItemDefinitionProperty reports the bytes copied"
        );
        uint definitionCount = 0;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)v[21])(inv, 0, (nint)(&definitionCount)) == 1
                && definitionCount == 2,
            "GetItemDefinitionIDs size query"
        );
        byte* definitionIds = stackalloc byte[(int)(definitionCount * 4)];
        uint definitionCapacity = definitionCount + 4;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)v[21])(
                inv,
                (nint)definitionIds,
                (nint)(&definitionCapacity)
            ) == 1
                && definitionCapacity == definitionCount,
            "GetItemDefinitionIDs reports the used count"
        );
        definitionCapacity = 1;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)v[21])(
                inv,
                (nint)definitionIds,
                (nint)(&definitionCapacity)
            ) == 0
                && definitionCapacity == definitionCount,
            "GetItemDefinitionIDs rejects a too-small array"
        );
        uint serializedSize = 0;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, int, nint, nint, byte>)v[8])(
                inv,
                resultHandle,
                0,
                (nint)(&serializedSize)
            ) == 1
                && serializedSize > 0,
            "SerializeResult size query"
        );
        uint serializedCapacity = serializedSize + 32;
        byte* serializedBuffer = stackalloc byte[(int)serializedCapacity];
        Check(
            ((delegate* unmanaged[Cdecl]<nint, int, nint, nint, byte>)v[8])(
                inv,
                resultHandle,
                (nint)serializedBuffer,
                (nint)(&serializedCapacity)
            ) == 1
                && serializedCapacity == serializedSize,
            "SerializeResult reports the bytes copied"
        );
        Check(
            ((delegate* unmanaged[Cdecl]<nint, int, int>)otherV[0])(otherInv, submitted) == 8,
            "the submitted update handle belongs to its wrapper context"
        );
        var boards = new LocalLeaderboards(new());
        var boardCall = boards.Create("example", 2, 3);
        Check(boardCall == CallbackDispatcher.FirstCallHandle, "leaderboard API handle allocation order");
        TestLegacyAndStorageInterfaces(root, (nint)original);

        // Older UGC interface versions must not receive the UGC021 layout
        // adapter ( SteamUGCDetails_t grew in SDK 1.60 ): they pass through.
        table[5] = (nint)(delegate* unmanaged[Cdecl]<nint, ulong, uint, nint, byte>)&OriginalUgcResult;
        var oldUgc = Native.Wrap((nint)original, "STEAMUGC_INTERFACE_VERSION016");
        byte* canary = stackalloc byte[0x2630];
        // The dynamic table path normally requires a loaded real client
        // module; mark that precondition ( the mock original vtable is all the
        // resolution reads for a version that must stay pass-through ).
        var clientField = typeof(Native).GetField(
            "steamClientHandle",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
        )!;
        var previousClient = (nint)clientField.GetValue(null)!;
        clientField.SetValue(null, (nint)1);
        try
        {
            oldUgc = Native.Wrap((nint)original, "STEAMUGC_INTERFACE_VERSION016");
        }
        finally
        {
            clientField.SetValue(null, previousClient);
        }
        Check(
            ((delegate* unmanaged[Cdecl]<nint, ulong, uint, nint, byte>)(*(nint**)oldUgc)[5])(
                oldUgc,
                0,
                0,
                (nint)canary
            ) == 42,
            "older UGC versions pass through instead of mounting the UGC021 layout adapter"
        );

        // Dynamic string returns use the reusable scratch buffer instead of
        // growing the process-lifetime intern table; errors are process-wide.
        int interned = Native.InternedStringCount;
        for (int i = 0; i < 1000; i++)
        {
            string expected = "scratch-" + i;
            Check(
                Marshal.PtrToStringUTF8(Native.GetScratchUtf8Pointer(expected)) == expected,
                "scratch utf8 buffer content"
            );
        }
        Check(Native.InternedStringCount == interned, "dynamic strings do not grow the intern table");
        var worker = new Thread(() => Native.RecordError(new InvalidOperationException("worker failure")));
        worker.Start();
        worker.Join();
        Check(
            Marshal.PtrToStringUTF8(((delegate* unmanaged[Cdecl]<nint>)&Native.LastError)())
                == "worker failure",
            "last error recorded on another thread is visible process-wide"
        );

        // Steam_Shutdown releases every registered wrapper and resets the
        // session context: the contract afterwards is DEFINED failure, never
        // freed memory - flat calls return 0, and wrapping registers fresh
        // instances again. ( Steam usage after shutdown is not supported;
        // this pins that it fails cleanly instead of corrupting. )
        // Prime the session-context fields consumed by the CreateInterface
        // fallback and the anchor resolution: without priming, the zero checks
        // below would be trivially true even when shutdown forgot to clear them.
        Native.LastWrappedClient = (nint)original;
        Native.LastSteamPipe = 1;
        Native.LastSteamUser = 1;
        var heldApps = Native.Wrap((nint)original, "STEAMAPPS_INTERFACE_VERSION009");
        var shutdown = (delegate* unmanaged[Cdecl]<void>)&Native.LegacyShutdown;
        shutdown();
        Check(
            ((delegate* unmanaged[Cdecl]<int>)&Native.LegacyCreateSteamPipe)() == 0,
            "flat call after Steam_Shutdown fails cleanly"
        );
        Check(
            Native.Wrap((nint)original, "STEAMAPPS_INTERFACE_VERSION009") != 0,
            "wrapping after Steam_Shutdown allocates and registers a new wrapper"
        );
        Check(
            Native.LastWrappedClient == 0 && Native.LastSteamPipe == 0 && Native.LastSteamUser == 0,
            "Steam_Shutdown clears the wrapped-client session context"
        );
        Check(
            ((delegate* unmanaged[Cdecl]<nint, byte>)(*(nint**)heldApps)[1])(heldApps) == 1,
            "wrappers held by the game stay valid after Steam_Shutdown"
        );
        var gsGetSteamId = (delegate* unmanaged[Cdecl]<int, int, ulong>)&Native.LegacyGSGetSteamID;
        Check(gsGetSteamId(0, 0) == 0, "forwarded flat call after Steam_Shutdown fails cleanly");

        // A flood of unique interned strings must stop growing at the cap;
        // overflow values still decode correctly through the per-thread
        // scratch buffer instead of becoming process-lifetime allocations.
        for (int i = 0; i < Native.MaximumInternedStrings + 128; i++)
        {
            string expected = "interned-" + i;
            Check(
                Marshal.PtrToStringUTF8(Native.GetUtf8Pointer(expected)) == expected,
                "interned utf8 buffer content"
            );
        }
        Check(
            Native.InternedStringCount <= Native.MaximumInternedStrings,
            "interned string table is bounded"
        );
    }

    static void TestTrackAppUsageEventCopiesCGameId()
    {
        var originalTable = (nint*)NativeMemory.AllocZeroed(64, (nuint)sizeof(nint));
        var original = (nint*)NativeMemory.AllocZeroed(2, (nuint)sizeof(nint));
        original[0] = (nint)originalTable;
        originalTable[5] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, int, nint, void>)&OriginalTrackUsage;
        expectedTrackSelf = (nint)original;
        observedTrackSelf = 0;
        observedTrackGameIdPointer = 0;
        observedTrackGameIdValue = 0;
        observedTrackEventCode = 0;

        var wrappedUser = Native.Wrap((nint)original, "SteamUser023");
        Check(wrappedUser != 0 && wrappedUser != (nint)original, "TrackAppUsageEvent x64 wrapper is emitted");
        var wrappedTable = *(nint**)wrappedUser;
        const ulong gameIdValue = 0x00000123456789ABUL;
        ulong gameId = gameIdValue;
        ((delegate* unmanaged[Cdecl]<nint, nint, int, nint, void>)wrappedTable[5])(
            wrappedUser,
            (nint)(&gameId),
            7,
            (nint)0
        );
        Check(
            observedTrackSelf == expectedTrackSelf
                && observedTrackEventCode == 7
                && observedTrackGameIdValue == gameIdValue,
            "TrackAppUsageEvent passes this pointer, CGameID value and event code"
        );
        Check(
            observedTrackGameIdPointer != 0 && observedTrackGameIdPointer != (nint)(&gameId),
            "TrackAppUsageEvent passes an independent CGameID copy on x64"
        );
        Check(
            gameId == gameIdValue,
            "TrackAppUsageEvent original mutation does not reach the caller CGameID"
        );
    }
}
