using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim;

unsafe partial class Program
{
    static void TestLegacyAndStorageInterfaces(string root, nint original)
    {
        TestLegacyAchievementIconCopies();
        var stats = Native.Wrap(original, "STEAMUSERSTATS_INTERFACE_VERSION001");
        var table = *(nint**)stats;
        var floatName = Utf8("legacy_float");
        var intName = Utf8("legacy_int");
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, float, byte>)table[10])(stats, 0, floatName, 2.5f)
                == 1,
            "Stats001 float setter with legacy game argument"
        );
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, int, byte>)table[11])(stats, 0, intName, 73) == 1,
            "Stats001 integer setter with legacy game argument"
        );
        float floatValue = 0;
        int intValue = 0;
        ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint, byte>)table[8])(
            stats,
            0,
            floatName,
            (nint)(&floatValue)
        );
        ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint, byte>)table[9])(
            stats,
            0,
            intName,
            (nint)(&intValue)
        );
        Check(floatValue == 2.5f && intValue == 73, "Stats001 overloads use the recovered MSVC order");
        stats = Native.Wrap(original, "STEAMUSERSTATS_INTERFACE_VERSION013");
        table = *(nint**)stats;
        byte achieved = 7;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint, byte>)table[8])(
                stats,
                Utf8("missing"),
                (nint)(&achieved),
                0
            ) == 0
                && achieved == 7,
            "achievement time getter requires both output pointers"
        );
        Check(
            ((delegate* unmanaged[Cdecl]<nint, byte>)table[9])(stats) == 1
                && File.Exists(Path.Combine(root, "native", "Stats", "Stats.ini")),
            "native stats are stored in the recovered Stats subdirectory"
        );
        var storage = Native.Wrap(original, "STEAMREMOTESTORAGE_INTERFACE_VERSION016");
        table = *(nint**)storage;
        var file = Utf8("async.bin");
        byte* bytes = stackalloc byte[] { 10, 20, 30, 40 };
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, int, byte>)table[0])(storage, file, (nint)bytes, 4)
                == 1,
            "native storage file write"
        );
        var handle = ((delegate* unmanaged[Cdecl]<nint, nint, uint, uint, ulong>)table[3])(
            storage,
            file,
            2,
            2
        );
        byte* payload = stackalloc byte[24];
        byte failed = 1;
        var getResult = (delegate* unmanaged[Cdecl]<int, ulong, nint, int, int, nint, byte>)
            &Native.GetCallResult;
        Check(
            getResult(1, handle, (nint)payload, 24, 1332, (nint)(&failed)) == 1
                && *(uint*)(payload + 12) == 2,
            "async read callback reports the requested offset"
        );
        byte* output = stackalloc byte[] { 0, 0, 99 };
        var complete = (delegate* unmanaged[Cdecl]<nint, ulong, nint, uint, byte>)table[4];
        Check(
            complete(storage, handle, (nint)output, 1) == 0
                && output[0] == 0
                && complete(storage, handle, (nint)output, 3) == 0,
            "a rejected async completion is terminal and releases the transfer"
        );
        handle = ((delegate* unmanaged[Cdecl]<nint, nint, uint, uint, ulong>)table[3])(storage, file, 2, 2);
        Check(
            complete(storage, handle, (nint)output, 3) == 1
                && output[0] == 30
                && output[1] == 40
                && output[2] == 99
                && complete(storage, handle, (nint)output, 2) == 0,
            "async completion applies the offset, respects request size and consumes the transfer"
        );
        var read = (delegate* unmanaged[Cdecl]<nint, nint, uint, uint, ulong>)table[3];
        handle = read(storage, file, 3, 5);
        Check(
            getResult(1, handle, (nint)payload, 24, 1332, (nint)(&failed)) == 1
                && *(uint*)(payload + 16) == 1,
            "read near EOF reports only available bytes"
        );
        var otherStorage = Native.Wrap(original, "STEAMREMOTESTORAGE_INTERFACE_VERSION016");
        var otherTable = *(nint**)otherStorage;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, ulong, nint, uint, byte>)otherTable[4])(
                otherStorage,
                handle,
                (nint)output,
                2
            ) == 0,
            "async filenames belong to their wrapper context"
        );
        Check(
            complete(storage, handle, (nint)output, 1) == 1
                && output[0] == 40
                && read(storage, file, 5, 1) == 0,
            "foreign completion cannot consume the transfer and invalid offsets are rejected"
        );
        ulong quota = 0;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)table[20])(storage, (nint)(&quota), 0) == 1
                && quota == LocalStorage.QuotaBytes,
            "64-bit quota accepts one output pointer"
        );
        ulong available = 0;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)table[20])(storage, 0, (nint)(&available))
                == 1
                && available == LocalStorage.QuotaBytes - 4,
            "available bytes reflect the file"
        );
        storage = Native.Wrap(original, "STEAMREMOTESTORAGE_INTERFACE_VERSION001");
        table = *(nint**)storage;
        ulong sentinel = 0x1234567800000000;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)table[7])(storage, (nint)(&sentinel), 0) == 1
                && sentinel == (0x1234567800000000 | LocalStorage.QuotaBytes),
            "legacy quota writes exactly 32 bits"
        );
    }

    static nint observedIconSelf;
    static nint observedIconGamePointer;
    static nint observedIconNamePointer;
    static ulong observedIconGameId;

    static int RecordLegacyAchievementIcon(nint self, nint gameIdPointer, nint namePointer, int icon)
    {
        observedIconSelf = self;
        observedIconGamePointer = gameIdPointer;
        observedIconNamePointer = namePointer;
        observedIconGameId = *(ulong*)gameIdPointer;
        *(ulong*)gameIdPointer = 0;
        return icon;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OriginalLegacyAchievementIcon15(nint self, nint gameIdPointer, nint namePointer) =>
        RecordLegacyAchievementIcon(self, gameIdPointer, namePointer, 1515);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OriginalLegacyAchievementIcon20(nint self, nint gameIdPointer, nint namePointer) =>
        RecordLegacyAchievementIcon(self, gameIdPointer, namePointer, 2020);

    static void TestLegacyAchievementIconCopies()
    {
        var originalTable = (nint*)NativeMemory.AllocZeroed(32, (nuint)sizeof(nint));
        originalTable[15] = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OriginalLegacyAchievementIcon15;
        originalTable[20] = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OriginalLegacyAchievementIcon20;
        var original = (nint*)NativeMemory.Alloc((nuint)sizeof(nint));
        *original = (nint)originalTable;
        var namePointer = Utf8("legacy_icon");
        foreach (
            var (version, slot, expectedIcon) in new[]
            {
                ("STEAMUSERSTATS_INTERFACE_VERSION001", 20, 2020),
                ("STEAMUSERSTATS_INTERFACE_VERSION002", 15, 1515),
            }
        )
        {
            var wrapper = Native.Wrap((nint)original, version);
            var table = *(nint**)wrapper;
            const ulong expectedGameId = 0x1122334455667788;
            ulong gameId = expectedGameId;
            var gameIdPointer = (nint)(&gameId);
            var icon = ((delegate* unmanaged[Cdecl]<nint, nint, nint, int>)table[slot])(
                wrapper,
                gameIdPointer,
                namePointer
            );
            Check(
                icon == expectedIcon && observedIconSelf == (nint)original,
                version + " icon forwards original this and slot"
            );
            Check(
                observedIconGameId == expectedGameId,
                version + " icon receives the complete CGameID value"
            );
            Check(
                observedIconGamePointer != gameIdPointer && gameId == expectedGameId,
                version + " icon isolates writes to the by-value CGameID copy"
            );
            Check(
                observedIconNamePointer == namePointer,
                version + " icon forwards the achievement name pointer"
            );
        }
    }
}
