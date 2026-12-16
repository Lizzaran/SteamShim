using System.Runtime.InteropServices;
using System.Text.Json;
using SteamShim;

unsafe partial class Program
{
    static void TestNativeInterfaces(string root, string iniPath, FixConfiguration config)
    {
        var init = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Native.Initialize;
        var hostIni = IniDocument.Load(iniPath);
        hostIni.Set("DLC", "5473560", Utf8DlcName);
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
        {
            foreach (var entry in tables.RootElement.EnumerateObject())
            {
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
        Check(
            ((delegate* unmanaged[Cdecl]<nint, uint, byte>)v[6])(apps, 5473560) == 1,
            "native DLC override"
        );
        TestNativeUtf8DlcNames(apps);
        ulong steamId = 0;
        ((delegate* unmanaged[Cdecl]<nint, nint, nint>)v[20])(apps, (nint)(&steamId));
        Check(steamId == 0x0110000100001234, "CSteamID hidden return ABI");
        Check(
            Native.Wrap((nint)original, "SteamClient999") == (nint)original,
            "unknown interface passes through"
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
                && *(ulong*)info == 5472080,
            "friend game ID rewrite after original call"
        );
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
        ((delegate* unmanaged[Cdecl]<nint, int, nint, nint, byte>)v[1])(
            inv,
            resultHandle,
            (nint)invItems,
            (nint)(&itemCount)
        );
        Check(
            *(ulong*)invItems == 100 && *(uint*)(invItems + 12) == 0x10001,
            "native inventory item quantity/flags"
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
        Check(
            ((delegate* unmanaged[Cdecl]<nint, int, int>)otherV[0])(otherInv, submitted) == 8,
            "the submitted update handle belongs to its wrapper context"
        );
        var boards = new LocalLeaderboards(new());
        var boardCall = boards.Create("example", 2, 3);
        Check(boardCall == 1337, "leaderboard API handle allocation order");
        TestLegacyAndStorageInterfaces(root, (nint)original);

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
        var gsGetSteamId = (delegate* unmanaged[Cdecl]<int, int, ulong>)&Native.LegacyGSGetSteamID;
        Check(gsGetSteamId(0, 0) == 0, "forwarded flat call after Steam_Shutdown fails cleanly");
    }
}
