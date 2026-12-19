using System.Globalization;

namespace SteamShim.Demo;

// Structural checks on individual CSteamIDs. Only Steam can confirm ownership.
internal static class SteamAccount
{
    internal static bool IsPlayer(string value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
        && value[0] != '0'
        && IsPlayer(id);

    private static bool IsPlayer(ulong id)
    {
        ulong universe = id >> 56;
        ulong type = (id >> 52) & 0xF;
        ulong instance = (id >> 32) & 0xFFFFF;
        return universe is >= 1 and <= 4 && type == 1 && instance <= 1 && (id & uint.MaxValue) != 0;
    }

    internal static bool? IsOwner(ulong player, ulong owner) =>
        IsPlayer(player) && IsPlayer(owner) && (player >> 56) == (owner >> 56) ? player == owner : null;
}
