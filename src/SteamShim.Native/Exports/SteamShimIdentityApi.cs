using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    private static ulong GetValidatedSteamId()
    {
        var steamId = Runtime.SteamId;
        var highBits = (uint)(steamId >> 32);
        var accountType = highBits & SteamIdLayout.AccountTypeMask;
        var accountId = (uint)steamId;
        if (
            accountType == 0
            || accountType >= SteamIdLayout.AccountTypeLimit
            || highBits >> SteamIdLayout.UniverseShift
                is < SteamIdLayout.MinimumUniverse
                    or > SteamIdLayout.MaximumUniverse
        )
        {
            return 0;
        }

        if (
            accountType == SteamIdLayout.IndividualAccountType
            && (accountId == 0 || (highBits & SteamIdLayout.InstanceMask) != 1)
        )
        {
            return 0;
        }

        if (
            accountType == SteamIdLayout.ClanAccountType
            && (accountId == 0 || (highBits & SteamIdLayout.InstanceMask) != 0)
        )
        {
            return 0;
        }

        if (accountType == SteamIdLayout.GameServerAccountType && accountId == 0)
        {
            return 0;
        }

        return steamId;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong GetCurrentSteamId(nint self) => GetValidatedSteamId();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint GetCurrentSteamIdString(nint self)
    {
        try
        {
            var steamId = GetValidatedSteamId();
            return steamId == 0
                ? 0
                : AllocateString(steamId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint GetCurrentPersonaName(nint self)
    {
        try
        {
            return Runtime.PersonaName == null ? 0 : AllocateString(Runtime.PersonaName);
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }
}
