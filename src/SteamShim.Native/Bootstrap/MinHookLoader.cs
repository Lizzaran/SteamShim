using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // MinHook is linked STATICALLY into SteamShim.dll ( the pinned v1.3.4
    // source compiled as MinHook.x64s.lib / MinHook.x86s.lib, see
    // dependencies/MinHook/dependency.json ). DirectPInclude redirects these
    // P/Invokes onto the linked symbols - no MinHook DLL ships anymore.
    // MinHook.h declares its API as WINAPI ( stdcall on x86: the static lib
    // exports _MH_*@n decorated symbols ).
    private const string MinHookLibrary = "MinHook";

    [DllImport(MinHookLibrary, CallingConvention = CallingConvention.Winapi, EntryPoint = "MH_Initialize")]
    private static extern int MH_Initialize();

    [DllImport(MinHookLibrary, CallingConvention = CallingConvention.Winapi, EntryPoint = "MH_CreateHook")]
    private static extern int MH_CreateHook(nint target, nint detour, nint* original);

    [DllImport(MinHookLibrary, CallingConvention = CallingConvention.Winapi, EntryPoint = "MH_EnableHook")]
    private static extern int MH_EnableHook(nint target);

    [DllImport(MinHookLibrary, CallingConvention = CallingConvention.Winapi, EntryPoint = "MH_DisableHook")]
    private static extern int MH_DisableHook(nint target);

    [DllImport(MinHookLibrary, CallingConvention = CallingConvention.Winapi, EntryPoint = "MH_RemoveHook")]
    private static extern int MH_RemoveHook(nint target);
}
