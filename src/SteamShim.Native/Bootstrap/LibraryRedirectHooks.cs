using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    private static nint originalLoadLibraryWide;
    private static nint originalLoadLibraryAnsi;
    private static nint originalLoadLibraryExWide;
    private static nint originalLoadLibraryExAnsi;
    private static nint moduleFilePathWide;

    private const uint LoadLibraryAsDataFile = 0x2;
    private const uint LoadLibraryAsImageResource = 0x20;

    /// <summary>
    /// Games that load 'steamclient.dll'/'steamclient64.dll' by bare name
    /// (without going through the registry) get our module instead of the
    /// original client. Bare names only: path arguments - including our own
    /// original load - remain untouched so no recursion can occur. The
    /// reference count still rises cleanly because the redirect itself
    /// performs a LoadLibraryExW on our own module path.
    /// </summary>
    private static void InstallLibraryRedirectHooks()
    {
        var kernelModule = NativeLibrary.Load("kernel32.dll");
        nint originalWide = 0;
        var hookStatus = MH_CreateHook(
            NativeLibrary.GetExport(kernelModule, "LoadLibraryW"),
            (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&LoadLibraryWideHook,
            &originalWide
        );
        if (hookStatus != 0)
        {
            throw new IOException($"MH_CreateHook LoadLibraryW: {hookStatus}");
        }

        originalLoadLibraryWide = originalWide;
        nint originalExWide = 0;
        hookStatus = MH_CreateHook(
            NativeLibrary.GetExport(kernelModule, "LoadLibraryExW"),
            (nint)(delegate* unmanaged[Stdcall]<nint, nint, uint, nint>)&LoadLibraryExWideHook,
            &originalExWide
        );
        if (hookStatus != 0)
        {
            throw new IOException($"MH_CreateHook LoadLibraryExW: {hookStatus}");
        }

        originalLoadLibraryExWide = originalExWide;
        nint originalAnsi = 0;
        hookStatus = MH_CreateHook(
            NativeLibrary.GetExport(kernelModule, "LoadLibraryA"),
            (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&LoadLibraryAnsiHook,
            &originalAnsi
        );
        if (hookStatus != 0)
        {
            throw new IOException($"MH_CreateHook LoadLibraryA: {hookStatus}");
        }

        originalLoadLibraryAnsi = originalAnsi;
        nint originalExAnsi = 0;
        hookStatus = MH_CreateHook(
            NativeLibrary.GetExport(kernelModule, "LoadLibraryExA"),
            (nint)(delegate* unmanaged[Stdcall]<nint, nint, uint, nint>)&LoadLibraryExAnsiHook,
            &originalExAnsi
        );
        if (hookStatus != 0)
        {
            throw new IOException($"MH_CreateHook LoadLibraryExA: {hookStatus}");
        }

        originalLoadLibraryExAnsi = originalExAnsi;
        DebugLog("LoadLibraryW/A/ExW/ExA hooked (steamclient name redirect).");
    }

    private static nint RedirectToSelf()
    {
        // Pin our own module path, wide and permanent (process lifetime).
        if (moduleFilePathWide == 0)
        {
            moduleFilePathWide = Marshal.StringToHGlobalUni(moduleFilePath);
        }

        return LoadLibraryExW(moduleFilePath, 0, LoadWithAlteredSearchPath);
    }

    private static bool IsBareSteamClientName(string? name) =>
        !string.IsNullOrEmpty(name)
        && name.IndexOfAny(['\\', '/', ':']) < 0
        && (
            name.Equals("steamclient.dll", StringComparison.OrdinalIgnoreCase)
            || name.Equals("steamclient64.dll", StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>
    /// Hot-path prefilter ( zero allocations ): every LoadLibrary in the
    /// whole process passes this hook, so the common case must not marshal a
    /// string. Matches the case-insensitive ASCII prefix "steamclient" - a
    /// superset of BOTH bare names ( steamclient.dll and steamclient64.dll );
    /// the exact-name check afterwards stays on the managed string, which is
    /// only built for the rare prefix hit.
    /// </summary>
    private static bool PrefiltersSteamClient(char* fileName)
    {
        const string Marker = "steamclient";
        for (var i = 0; i < Marker.Length; i++)
        {
            var c = fileName[i];
            if (c == '\0')
            {
                return false;
            }

            if ((c | 0x20) != Marker[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>ANSI flavor of the prefilter.</summary>
    private static bool PrefiltersSteamClient(byte* fileName)
    {
        const string Marker = "steamclient";
        for (var i = 0; i < Marker.Length; i++)
        {
            var c = fileName[i];
            if (c == 0)
            {
                return false;
            }

            if ((c | 0x20) != Marker[i])
            {
                return false;
            }
        }

        return true;
    }

    [UnmanagedCallersOnly(EntryPoint = "SHIM_LoadLibraryW", CallConvs = [typeof(CallConvStdcall)])]
    public static nint LoadLibraryWideHook(nint fileName)
    {
        var original = (delegate* unmanaged[Stdcall]<nint, nint>)originalLoadLibraryWide;
        if (bypassRegistryHooks || fileName == 0)
        {
            return original(fileName);
        }

        try
        {
            if (!PrefiltersSteamClient((char*)fileName))
            {
                return original(fileName);
            }

            if (!IsBareSteamClientName(Marshal.PtrToStringUni(fileName)))
            {
                return original(fileName);
            }

            var previous = bypassRegistryHooks;
            bypassRegistryHooks = true;
            try
            {
                var module = RedirectToSelf();
                DebugLog($"LoadLibraryW('steamclient...') -> own module (0x{module:X}).");
                return module;
            }
            finally
            {
                bypassRegistryHooks = previous;
            }
        }
        catch (Exception error)
        {
            RecordError(error);
            return original(fileName);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "SHIM_LoadLibraryExW", CallConvs = [typeof(CallConvStdcall)])]
    public static nint LoadLibraryExWideHook(nint fileName, nint file, uint flags)
    {
        var original = (delegate* unmanaged[Stdcall]<nint, nint, uint, nint>)originalLoadLibraryExWide;
        if (
            bypassRegistryHooks
            || fileName == 0
            || (flags & (LoadLibraryAsDataFile | LoadLibraryAsImageResource)) != 0
        )
        {
            return original(fileName, file, flags);
        }

        try
        {
            if (!PrefiltersSteamClient((char*)fileName))
            {
                return original(fileName, file, flags);
            }

            if (!IsBareSteamClientName(Marshal.PtrToStringUni(fileName)))
            {
                return original(fileName, file, flags);
            }

            var previous = bypassRegistryHooks;
            bypassRegistryHooks = true;
            try
            {
                var module = RedirectToSelf();
                DebugLog($"LoadLibraryExW('steamclient...') -> own module (0x{module:X}).");
                return module;
            }
            finally
            {
                bypassRegistryHooks = previous;
            }
        }
        catch (Exception error)
        {
            RecordError(error);
            return original(fileName, file, flags);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "SHIM_LoadLibraryA", CallConvs = [typeof(CallConvStdcall)])]
    public static nint LoadLibraryAnsiHook(nint fileName)
    {
        var original = (delegate* unmanaged[Stdcall]<nint, nint>)originalLoadLibraryAnsi;
        if (bypassRegistryHooks || fileName == 0)
        {
            return original(fileName);
        }

        try
        {
            if (!PrefiltersSteamClient((byte*)fileName))
            {
                return original(fileName);
            }

            if (!IsBareSteamClientName(ReadUtf8String(fileName)))
            {
                return original(fileName);
            }

            var previous = bypassRegistryHooks;
            bypassRegistryHooks = true;
            try
            {
                var module = RedirectToSelf();
                DebugLog($"LoadLibraryA('steamclient...') -> own module (0x{module:X}).");
                return module;
            }
            finally
            {
                bypassRegistryHooks = previous;
            }
        }
        catch (Exception error)
        {
            RecordError(error);
            return original(fileName);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "SHIM_LoadLibraryExA", CallConvs = [typeof(CallConvStdcall)])]
    public static nint LoadLibraryExAnsiHook(nint fileName, nint file, uint flags)
    {
        var original = (delegate* unmanaged[Stdcall]<nint, nint, uint, nint>)originalLoadLibraryExAnsi;
        if (
            bypassRegistryHooks
            || fileName == 0
            || (flags & (LoadLibraryAsDataFile | LoadLibraryAsImageResource)) != 0
        )
        {
            return original(fileName, file, flags);
        }

        try
        {
            if (!PrefiltersSteamClient((byte*)fileName))
            {
                return original(fileName, file, flags);
            }

            if (!IsBareSteamClientName(ReadUtf8String(fileName)))
            {
                return original(fileName, file, flags);
            }

            var previous = bypassRegistryHooks;
            bypassRegistryHooks = true;
            try
            {
                var module = RedirectToSelf();
                DebugLog($"LoadLibraryExA('steamclient...') -> own module (0x{module:X}).");
                return module;
            }
            finally
            {
                bypassRegistryHooks = previous;
            }
        }
        catch (Exception error)
        {
            RecordError(error);
            return original(fileName, file, flags);
        }
    }
}
