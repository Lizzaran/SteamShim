using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    private static byte GetLegacyFriendGamePlayed(
        nint self,
        ulong friendSteamId,
        nint gameInfoPointer,
        int originalSlot
    )
    {
        var result = (
#if STEAMSHIM_X86
            (delegate* unmanaged[Thiscall]<nint, ulong, nint, byte>)GetOriginalMethod(self, originalSlot)
#else
            (delegate* unmanaged[Cdecl]<nint, ulong, nint, byte>)GetOriginalMethod(self, originalSlot)
#endif
        )(GetOriginalInterface(self), friendSteamId, gameInfoPointer);
        if (result != 0 && gameInfoPointer != 0)
        {
            *(ulong*)gameInfoPointer = Runtime.Configuration.RewriteFriendGame(*(ulong*)gameInfoPointer);
        }

        return result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyGetFriendGamePlayedAtSlot8(
        nint self,
        ulong friendSteamId,
        nint gameInfoPointer
    ) => GetLegacyFriendGamePlayed(self, friendSteamId, gameInfoPointer, 8);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyGetFriendGamePlayedAtSlot9(
        nint self,
        ulong friendSteamId,
        nint gameInfoPointer
    ) => GetLegacyFriendGamePlayed(self, friendSteamId, gameInfoPointer, 9);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyGetFriendGamePlayedWithSeparateOutputs(
        nint self,
        ulong friendSteamId,
        nint gameInfoPointer,
        nint ip,
        nint port,
        nint queryPort
    )
    {
        var result = (
#if STEAMSHIM_X86
            (delegate* unmanaged[Thiscall]<nint, ulong, nint, nint, nint, nint, byte>)GetOriginalMethod(
                self,
                9
            )
#else
            (delegate* unmanaged[Cdecl]<nint, ulong, nint, nint, nint, nint, byte>)GetOriginalMethod(self, 9)
#endif
        )(GetOriginalInterface(self), friendSteamId, gameInfoPointer, ip, port, queryPort);
        if (result != 0 && gameInfoPointer != 0)
        {
            *(ulong*)gameInfoPointer = Runtime.Configuration.RewriteFriendGame(*(ulong*)gameInfoPointer);
        }

        return result;
    }
}
