using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte CreateNativeHook(nint self, nint target, nint detour, nint original)
    {
        try
        {
            if (target == 0 || detour == 0)
            {
                return 0;
            }

            var status = MH_CreateHook(target, detour, (nint*)original);
            return ToNativeBool(status == 0 && MH_EnableHook(target) == 0);
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte RemoveNativeHook(nint self, nint target)
    {
        try
        {
            return ToNativeBool(target != 0 && MH_RemoveHook(target) == 0);
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }
}
