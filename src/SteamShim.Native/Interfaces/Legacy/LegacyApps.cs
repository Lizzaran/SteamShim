using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static uint LegacyGetAppInstallDirectory(nint self, nint folderBuffer, uint bufferCapacity)
    {
        // Overflow-safe: a caller passing a capacity above int.MaxValue must
        // never crash the emulation ( checked casts throw in NativeAOT ).
        int safeCapacity = bufferCapacity > int.MaxValue ? int.MaxValue : unchecked((int)bufferCapacity);
        CopyUtf8String(Runtime.Configuration.InstallDir, folderBuffer, safeCapacity);
        return (uint)System.Text.Encoding.UTF8.GetByteCount(Runtime.Configuration.InstallDir);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static int LegacyGetAppData(
        nint self,
        uint appId,
        nint keyPointer,
        nint valueBuffer,
        int bufferCapacity
    )
    {
        if (valueBuffer != 0 && bufferCapacity > 0)
        {
            CopyUtf8String("steamshim", valueBuffer, bufferCapacity);
        }

        return bufferCapacity;
    }
}
