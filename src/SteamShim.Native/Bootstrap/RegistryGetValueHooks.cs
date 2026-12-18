using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    private static nint originalGetValueWide;
    private static nint originalGetValueAnsi;

    /// <summary>
    /// Newer Steamworks SDKs read SteamClientDll64 via RegGetValueW/A instead of
    /// RegQueryValueEx. Both variants trigger the same original-client load as
    /// a side effect; the registry answer stays untouched.
    /// </summary>
    private static void InstallRegistryGetValueHooks()
    {
        var registryModule = NativeLibrary.Load("advapi32.dll");
        nint originalWide = 0;
        var hookStatus = MH_CreateHook(
            NativeLibrary.GetExport(registryModule, "RegGetValueW"),
            (nint)
                (delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint, nint, nint, int>)&RegGetValueWide,
            &originalWide
        );
        if (hookStatus != 0)
        {
            throw new IOException($"MH_CreateHook RegGetValueW: {hookStatus}");
        }

        originalGetValueWide = originalWide;
        nint originalAnsi = 0;
        hookStatus = MH_CreateHook(
            NativeLibrary.GetExport(registryModule, "RegGetValueA"),
            (nint)
                (delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint, nint, nint, int>)&RegGetValueAnsi,
            &originalAnsi
        );
        if (hookStatus != 0)
        {
            throw new IOException($"MH_CreateHook RegGetValueA: {hookStatus}");
        }

        originalGetValueAnsi = originalAnsi;
        DebugLog("RegGetValueW/A hooked (SteamClientDll64 load side effect).");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    public static int RegGetValueWide(
        nint key,
        nint subKey,
        nint value,
        uint flags,
        nint type,
        nint data,
        nint size
    )
    {
        var capacity = size == 0 ? 0 : *(uint*)size;
        var result = (
            (delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint, nint, nint, int>)originalGetValueWide
        )(key, subKey, value, flags, type, data, size);
        try
        {
            const uint typeMask = 0x0000FFFF;
            const uint regSz = 0x00000002;
            if ((flags & typeMask) != 0 && (flags & regSz) == 0)
            {
                // The caller explicitly restricts the allowed registry type
                // and does not want a string: leave the original answer intact.
                return result;
            }
            if (ShouldBypassWide(value, size))
            {
                return result;
            }

            if (data == 0)
            {
                // Size query: return the real registry data size/code.
                return result;
            }

            var path = result == 0 && capacity > 0 ? ReadBoundedRegistryUnicode(data, capacity) : null;
            if (result == 234)
            {
                // ERROR_MORE_DATA: a retry with a bigger buffer follows - see
                // the wide variant in RegistryHooks for the full rationale.
                DebugLog("RegGetValueW: buffer too small - deferring client load to the retry.");
            }
            else if (!ValueNameMatchesProcessBitness(Marshal.PtrToStringUni(value) ?? ""))
            {
                DebugLog("RegGetValueW: wrong-bitness client value - original answer only.");
            }
            else
            {
                FixConfiguration.ApplyEnvironment(Runtime.Configuration.ConnectedEnvironment());
                LoadSteamClient(ResolveSteamClientPath(path));
            }
            return result;
        }
        catch (Exception error)
        {
            RecordError(error);
            return result;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    public static int RegGetValueAnsi(
        nint key,
        nint subKey,
        nint value,
        uint flags,
        nint type,
        nint data,
        nint size
    )
    {
        var capacity = size == 0 ? 0 : *(uint*)size;
        var result = (
            (delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint, nint, nint, int>)originalGetValueAnsi
        )(key, subKey, value, flags, type, data, size);
        try
        {
            const uint typeMask = 0x0000FFFF;
            const uint regSz = 0x00000002;
            if ((flags & typeMask) != 0 && (flags & regSz) == 0)
            {
                return result;
            }
            if (ShouldBypassAnsi(value, size))
            {
                return result;
            }

            if (data == 0)
            {
                // Size query: return the real registry data size/code.
                return result;
            }

            var path = result == 0 && capacity > 0 ? ReadBoundedRegistryAnsi(data, capacity) : null;
            if (result == 234)
            {
                DebugLog("RegGetValueA: buffer too small - deferring client load to the retry.");
            }
            else if (!ValueNameMatchesProcessBitness(ReadUtf8String(value)))
            {
                DebugLog("RegGetValueA: wrong-bitness client value - original answer only.");
            }
            else
            {
                FixConfiguration.ApplyEnvironment(Runtime.Configuration.ConnectedEnvironment());
                LoadSteamClient(ResolveSteamClientPath(path));
            }
            return result;
        }
        catch (Exception error)
        {
            RecordError(error);
            return result;
        }
    }
}
