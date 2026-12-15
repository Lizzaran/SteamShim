using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    private static nint GetWrappedLegacyInterface(
        nint self,
        int userHandle,
        int pipeHandle,
        nint versionPointer,
        int originalSlot
    )
    {
        return Wrap(
#if STEAMSHIM_X86
            (
                (delegate* unmanaged[Thiscall]<nint, int, int, nint, nint>)GetOriginalMethod(
                    self,
                    originalSlot
                )
            )(
#else
            ((delegate* unmanaged[Cdecl]<nint, int, int, nint, nint>)GetOriginalMethod(self, originalSlot))(
#endif
                GetOriginalInterface(self),
                userHandle,
                pipeHandle,
                versionPointer
            ),
            ReadUtf8String(versionPointer)
        );
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetSteamInterfaceAtSlot14(
        nint self,
        int userHandle,
        int pipeHandle,
        nint versionPointer
    ) => GetWrappedLegacyInterface(self, userHandle, pipeHandle, versionPointer, 14);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetSteamInterfaceAtSlot18(
        nint self,
        int userHandle,
        int pipeHandle,
        nint versionPointer
    ) => GetWrappedLegacyInterface(self, userHandle, pipeHandle, versionPointer, 18);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetSteamInterfaceAtSlot16(
        nint self,
        int userHandle,
        int pipeHandle,
        nint versionPointer
    ) => GetWrappedLegacyInterface(self, userHandle, pipeHandle, versionPointer, 16);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetSteamInterfaceAtSlot26(
        nint self,
        int userHandle,
        int pipeHandle,
        nint versionPointer
    ) => GetWrappedLegacyInterface(self, userHandle, pipeHandle, versionPointer, 26);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetSteamInterfaceAtSlot34(
        nint self,
        int userHandle,
        int pipeHandle,
        nint versionPointer
    ) => GetWrappedLegacyInterface(self, userHandle, pipeHandle, versionPointer, 34);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetSteamInterfaceAtSlot27(
        nint self,
        int userHandle,
        int pipeHandle,
        nint versionPointer
    ) => GetWrappedLegacyInterface(self, userHandle, pipeHandle, versionPointer, 27);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetSteamInterfaceAtSlot35(
        nint self,
        int userHandle,
        int pipeHandle,
        nint versionPointer
    ) => GetWrappedLegacyInterface(self, userHandle, pipeHandle, versionPointer, 35);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static nint LegacyGetSteamInterfaceAtSlot33(
        nint self,
        int userHandle,
        int pipeHandle,
        nint versionPointer
    ) => GetWrappedLegacyInterface(self, userHandle, pipeHandle, versionPointer, 33);
}
