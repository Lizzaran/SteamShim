using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyGetQuotaUInt32(nint self, nint totalBytesPointer, nint availableBytesPointer)
    {
        if (totalBytesPointer != 0)
        {
            *(uint*)totalBytesPointer = (uint)LocalStorage.QuotaBytes;
        }

        if (availableBytesPointer != 0)
        {
            *(uint*)availableBytesPointer = (uint)Runtime.Storage.AvailableBytes();
        }

        return ToNativeBool(totalBytesPointer != 0 || availableBytesPointer != 0);
    }
}
