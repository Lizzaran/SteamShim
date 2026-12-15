using System.Buffers.Binary;

namespace SteamShim;

public static unsafe partial class Native
{
    internal static void StatsStored()
    {
        Runtime.Stats.Store();
        Span<byte> payload = stackalloc byte[16];
        payload.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(payload, Runtime.Configuration.RealAppId);
        BinaryPrimitives.WriteInt32LittleEndian(payload[8..], 1);
        Runtime.Callbacks.AddEvent(SteamCallbackIds.UserStatsStored, payload);
        Span<byte> achievement = stackalloc byte[152];
        achievement.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(achievement, Runtime.Configuration.RealAppId);
        Runtime.Callbacks.AddEvent(SteamCallbackIds.UserAchievementStored, achievement);
    }

    internal static ulong UploadScore(ulong leaderboard, int score)
    {
        var payload = new byte[32];
        payload[0] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(8), leaderboard);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(16), score);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(24), 1);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(28), 1);
        return Runtime.Callbacks.Complete(SteamCallbackIds.LeaderboardScoreUploaded, payload);
    }

    internal static ulong ResultWithId(int callbackId, ulong id)
    {
        var payload = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, id);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), 1);
        return Runtime.Callbacks.Complete(callbackId, payload);
    }

    internal static ulong AttachUgc(ulong leaderboard)
    {
        var payload = new byte[16];
        payload[0] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(8), leaderboard);
        return Runtime.Callbacks.Complete(SteamCallbackIds.LeaderboardUgcSet, payload);
    }

    internal static ulong RequestUserStats(ulong steamId)
    {
        var highBits = (uint)(steamId >> 32);
        var accountType = highBits & SteamIdLayout.AccountTypeMask;
        var universe = highBits >> SteamIdLayout.UniverseShift;
        if (
            accountType == 0
            || accountType >= SteamIdLayout.AccountTypeLimit
            || universe < SteamIdLayout.MinimumUniverse
            || universe > SteamIdLayout.MaximumUniverse
        )
        {
            return 0;
        }

        if (
            accountType != SteamIdLayout.ConsoleUserAccountType
            && (
                accountType != SteamIdLayout.IndividualAccountType
                || (uint)steamId == 0
                || (highBits & SteamIdLayout.InstanceMask) != 1
            )
        )
        {
            return 0;
        }

        var payload = new byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, Runtime.Configuration.RealAppId);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(12), steamId);
        return Runtime.Callbacks.Complete(SteamCallbackIds.UserStatsReceived, payload);
    }
}
