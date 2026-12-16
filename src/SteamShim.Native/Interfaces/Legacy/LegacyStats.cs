using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static uint LegacyGetStatCount(nint self, nint gameIdPointer) =>
        checked((uint)Runtime.Schema.Stats.Count);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetStatName(nint self, nint gameIdPointer, uint index) =>
        GetUtf8Pointer(index < Runtime.Schema.Stats.Count ? Runtime.Schema.Stats[(int)index] : "");

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetAchievementName(nint self, nint gameIdPointer, uint index) =>
        GetUtf8Pointer(
            index < Runtime.Schema.Achievements.Count ? Runtime.Schema.Achievements[(int)index].Name : ""
        );

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyRequestCurrentStats(nint self)
    {
        var payload = new byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, Runtime.Configuration.RealAppId);
        payload[8] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(12), Runtime.SteamId);
        Runtime.Callbacks.AddEvent(SteamCallbackIds.UserStatsReceived, payload);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacySetStatInt32(nint self, nint gameIdPointer, nint namePointer, int value)
    {
        Runtime.Stats.SetInt(ReadUtf8String(namePointer), value);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacySetStatFloat(nint self, nint gameIdPointer, nint namePointer, float value)
    {
        Runtime.Stats.SetFloat(ReadUtf8String(namePointer), value);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacySetAchievement(nint self, nint gameIdPointer, nint namePointer)
    {
        Runtime.Stats.SetAchievement(ReadUtf8String(namePointer), true);
        StatsStored();
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyClearAchievement(nint self, nint gameIdPointer, nint namePointer)
    {
        Runtime.Stats.SetAchievement(ReadUtf8String(namePointer), false);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetAchievementDisplayAttribute(
        nint self,
        nint gameIdPointer,
        nint namePointer,
        nint attributeKeyPointer
    ) =>
        GetUtf8Pointer(
            Runtime.Schema.Attribute(ReadUtf8String(namePointer), ReadUtf8String(attributeKeyPointer))
        );

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static ulong LegacyUploadLeaderboardScore(
        nint self,
        ulong leaderboardHandle,
        int score,
        nint detailsPointer,
        int detailCount
    ) => UploadScore(leaderboardHandle, score);

    private static ulong RequestLegacyUserStats(nint self, ulong steamId, int originalSlot)
    {
        var localCallHandle = RequestUserStats(steamId);
        return localCallHandle != 0
            ? localCallHandle
#if STEAMSHIM_X86
            : ((delegate* unmanaged[Thiscall]<nint, ulong, ulong>)GetOriginalMethod(self, originalSlot))(
#else
            : ((delegate* unmanaged[Cdecl]<nint, ulong, ulong>)GetOriginalMethod(self, originalSlot))(
#endif
                GetOriginalInterface(self),
                steamId
            );
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static ulong LegacyRequestUserStatsAtSlot13(nint self, ulong steamId) =>
        RequestLegacyUserStats(self, steamId, 13);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static ulong LegacyRequestUserStatsAtSlot14(nint self, ulong steamId) =>
        RequestLegacyUserStats(self, steamId, 14);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static ulong LegacyRequestUserStatsAtSlot16(nint self, ulong steamId) =>
        RequestLegacyUserStats(self, steamId, 16);

    private static int GetLegacyAchievementIcon(
        nint self,
        nint gameIdPointer,
        nint namePointer,
        int originalSlot
    )
    {
        if (gameIdPointer == 0)
        {
            return 0;
        }

        var gameIdCopy = *(ulong*)gameIdPointer;
#if STEAMSHIM_X86
        return ((delegate* unmanaged[Thiscall]<nint, nint, nint, int>)GetOriginalMethod(self, originalSlot))(
#else
        return ((delegate* unmanaged[Cdecl]<nint, nint, nint, int>)GetOriginalMethod(self, originalSlot))(
#endif
            GetOriginalInterface(self),
            (nint)(&gameIdCopy),
            namePointer
        );
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static int LegacyGetAchievementIconAtSlot20(nint self, nint gameIdPointer, nint namePointer) =>
        GetLegacyAchievementIcon(self, gameIdPointer, namePointer, 20);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static int LegacyGetAchievementIconAtSlot15(nint self, nint gameIdPointer, nint namePointer) =>
        GetLegacyAchievementIcon(self, gameIdPointer, namePointer, 15);
}
