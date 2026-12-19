using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, StringBuilder longPath, uint bufferLength);

    /// <summary>
    /// Games that load 'steamclient.dll'/'steamclient64.dll' by bare name
    /// (without going through the registry), or that load the resolved real
    /// original-client path ( normalized, including 8.3 and \\?\ spellings ),
    /// get our module instead of the original client. Unrelated path arguments
    /// remain untouched. The thread-static bypass keeps the internal load of
    /// the original client ( and its renderer preload ) from being redirected;
    /// the redirect itself performs a LoadLibraryExW on our own module path.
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
        // A cloaked module is no longer in the loader lists, so a path-based
        // LoadLibraryExW would load a second copy. The module is pinned before
        // cloaking and every path that hands out the existing handle also adds
        // a loader reference: the game's later FreeLibrary balances it and the
        // pin is an additional process-lifetime guard, not a substitute.
        if (moduleHandle == 0)
        {
            try
            {
                EnsureModule();
            }
            catch (Exception error)
            {
                DebugLog($"LoadLibrary redirect: module handle unavailable: {error.Message}");
            }
        }

        if (moduleHandle != 0)
        {
            var referenced = ReferenceLoadedSelfModule();
            if (referenced != 0)
            {
                DebugLog(
                    "LoadLibrary('steamclient...') -> own module (already loaded handle, loader reference added)."
                );
                return referenced;
            }

            DebugLog(
                "LoadLibrary('steamclient...') -> own module handle could not be referenced; failing the load."
            );
            return 0;
        }

        // Pin our own module path, wide and permanent (process lifetime).
        if (moduleFilePathWide == 0)
        {
            if (moduleFilePath.Length == 0)
            {
                return 0;
            }

            moduleFilePathWide = Marshal.StringToHGlobalUni(moduleFilePath);
        }

        return LoadLibraryExW(moduleFilePath, 0, LoadWithAlteredSearchPath);
    }

    /// <summary>
    /// Adds one loader reference for the already loaded shim module and
    /// returns its handle. Every redirect path that hands out our handle must
    /// use this so the caller's FreeLibrary balances; this works for a module
    /// that was unlinked from the PEB lists (address lookup is loader-index
    /// based, not list based).
    /// </summary>
    private static nint ReferenceLoadedSelfModule()
    {
        if (moduleHandle == 0)
        {
            return 0;
        }

        if (
            GetModuleHandleExW(ModuleHandleFromAddress, moduleHandle, out var referenced)
            && referenced == moduleHandle
        )
        {
            return referenced;
        }

        DebugLog(
            $"LoadLibrary redirect: could not add a loader reference to the shim module (Win32 {Marshal.GetLastWin32Error()})."
        );
        return 0;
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

    /// <summary>
    /// Zero-allocation prefilter for the loader's own file name. The registry
    /// redirect hands the game OUR module path; after cloaking that path is no
    /// longer in the loader lists, so an unredirected LoadLibrary would map a
    /// second copy of the shim. The full path is compared only on a hit.
    /// </summary>
    private static bool MentionsOwnFile(char* path)
    {
        const string Marker = "steamshim";
        for (int i = 0; path[i] != '\0'; i++)
        {
            if ((path[i] | 0x20) != Marker[0])
            {
                continue;
            }

            int j = 0;
            while (j < Marker.Length && path[i + j] != '\0' && (path[i + j] | 0x20) == Marker[j])
            {
                j++;
            }
            if (j == Marker.Length)
            {
                return true;
            }
        }
        return false;
    }

    private static bool MentionsOwnFile(byte* path)
    {
        const string Marker = "steamshim";
        for (int i = 0; path[i] != 0; i++)
        {
            if ((path[i] | 0x20) != Marker[0])
            {
                continue;
            }

            int j = 0;
            while (j < Marker.Length && path[i + j] != 0 && (path[i + j] | 0x20) == Marker[j])
            {
                j++;
            }
            if (j == Marker.Length)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsOwnModulePath(string? path) =>
        !string.IsNullOrEmpty(path)
        && moduleFilePath.Length != 0
        && (
            path.Equals(moduleFilePath, StringComparison.OrdinalIgnoreCase)
            || path.Equals("\\\\?\\" + moduleFilePath, StringComparison.OrdinalIgnoreCase)
        );

    private static string StripExtendedPathPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }
        if (
            path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal)
        )
        {
            return path[4..];
        }
        return path;
    }

    private static string? NormalizePathForComparison(string path)
    {
        try
        {
            var full = StripExtendedPathPrefix(Path.GetFullPath(path));
            try
            {
                var buffer = new StringBuilder(ModulePathCapacity);
                var length = GetLongPathNameW(full, buffer, (uint)buffer.Capacity);
                if (length > 0 && length < buffer.Capacity)
                {
                    full = StripExtendedPathPrefix(buffer.ToString(0, (int)length));
                }
            }
            catch
            {
                // A path without a resolvable long name can still match verbatim.
            }
            return full;
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsResolvedSteamClientPath(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        var published = PublishedSteamClientPath;
        if (published.Length == 0)
        {
            return false;
        }

        var candidate = NormalizePathForComparison(fileName);
        var client = NormalizePathForComparison(published);
        return candidate is not null
            && client is not null
            && string.Equals(candidate, client, StringComparison.OrdinalIgnoreCase);
    }

    // The resolved client path normally contains "steamclient"; an 8.3 short
    // alias may not, so any short-name component ( "~" ) also passes this
    // allocation-free prefilter. Only candidates are normalized/decoded.
    private static bool MentionsSteamClientOrShortPath(char* fileName)
    {
        for (int i = 0; fileName[i] != '\0'; i++)
        {
            var c = fileName[i];
            if (c == '~')
            {
                return true;
            }
            if ((c | 0x20) == 's' && PrefiltersSteamClient(fileName + i))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MentionsSteamClientOrShortPath(byte* fileName)
    {
        for (int i = 0; fileName[i] != 0; i++)
        {
            var c = fileName[i];
            if (c == (byte)'~')
            {
                return true;
            }
            if ((c | 0x20) == (byte)'s' && PrefiltersSteamClient(fileName + i))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ReadAnsiLoadPath(nint fileName)
    {
        if (fileName == 0)
        {
            return null;
        }

        try
        {
            var bytes = (byte*)fileName;
            int length = 0;
            while (length < ModulePathCapacity && bytes[length] != 0)
            {
                length++;
            }
            if (length == 0 || length >= ModulePathCapacity)
            {
                return null;
            }
            return AnsiEncoding().GetString(bytes, length);
        }
        catch
        {
            return null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    public static nint LoadLibraryWideHook(nint fileName)
    {
        var original = (delegate* unmanaged[Stdcall]<nint, nint>)originalLoadLibraryWide;
        if (bypassRegistryHooks || fileName == 0)
        {
            return original(fileName);
        }

        try
        {
            if (MentionsOwnFile((char*)fileName) && IsOwnModulePath(Marshal.PtrToStringUni(fileName)))
            {
                DebugLog("LoadLibraryW(own module path) -> existing cloaked module.");
                if (moduleHandle != 0)
                {
                    var referenced = ReferenceLoadedSelfModule();
                    if (referenced != 0)
                    {
                        return referenced;
                    }

                    DebugLog(
                        "LoadLibraryW(own module path) -> own module could not be referenced; failing the load."
                    );
                    return 0;
                }

                return original(fileName);
            }

            string? fileNameText = null;
            bool resolvedClientPath = false;
            if (MentionsSteamClientOrShortPath((char*)fileName))
            {
                fileNameText = Marshal.PtrToStringUni(fileName);
                resolvedClientPath = IsResolvedSteamClientPath(fileNameText);
            }

            if (!resolvedClientPath)
            {
                if (!PrefiltersSteamClient((char*)fileName))
                {
                    return original(fileName);
                }

                fileNameText ??= Marshal.PtrToStringUni(fileName);
                if (!IsBareSteamClientName(fileNameText))
                {
                    return original(fileName);
                }
            }

            var previous = bypassRegistryHooks;
            bypassRegistryHooks = true;
            try
            {
                var module = RedirectToSelf();
                DebugLog(
                    resolvedClientPath
                        ? $"LoadLibraryW(resolved steamclient path) -> own module (0x{module:X})."
                        : $"LoadLibraryW('steamclient...') -> own module (0x{module:X})."
                );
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

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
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
            if (MentionsOwnFile((char*)fileName) && IsOwnModulePath(Marshal.PtrToStringUni(fileName)))
            {
                DebugLog("LoadLibraryExW(own module path) -> existing cloaked module.");
                if (moduleHandle != 0)
                {
                    var referenced = ReferenceLoadedSelfModule();
                    if (referenced != 0)
                    {
                        return referenced;
                    }

                    DebugLog(
                        "LoadLibraryExW(own module path) -> own module could not be referenced; failing the load."
                    );
                    return 0;
                }

                return original(fileName, file, flags);
            }

            string? fileNameText = null;
            bool resolvedClientPath = false;
            if (MentionsSteamClientOrShortPath((char*)fileName))
            {
                fileNameText = Marshal.PtrToStringUni(fileName);
                resolvedClientPath = IsResolvedSteamClientPath(fileNameText);
            }

            if (!resolvedClientPath)
            {
                if (!PrefiltersSteamClient((char*)fileName))
                {
                    return original(fileName, file, flags);
                }

                fileNameText ??= Marshal.PtrToStringUni(fileName);
                if (!IsBareSteamClientName(fileNameText))
                {
                    return original(fileName, file, flags);
                }
            }

            var previous = bypassRegistryHooks;
            bypassRegistryHooks = true;
            try
            {
                var module = RedirectToSelf();
                DebugLog(
                    resolvedClientPath
                        ? $"LoadLibraryExW(resolved steamclient path) -> own module (0x{module:X})."
                        : $"LoadLibraryExW('steamclient...') -> own module (0x{module:X})."
                );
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

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    public static nint LoadLibraryAnsiHook(nint fileName)
    {
        var original = (delegate* unmanaged[Stdcall]<nint, nint>)originalLoadLibraryAnsi;
        if (bypassRegistryHooks || fileName == 0)
        {
            return original(fileName);
        }

        try
        {
            if (MentionsOwnFile((byte*)fileName) && IsOwnModulePath(ReadUtf8String(fileName)))
            {
                DebugLog("LoadLibraryA(own module path) -> existing cloaked module.");
                if (moduleHandle != 0)
                {
                    var referenced = ReferenceLoadedSelfModule();
                    if (referenced != 0)
                    {
                        return referenced;
                    }

                    DebugLog(
                        "LoadLibraryA(own module path) -> own module could not be referenced; failing the load."
                    );
                    return 0;
                }

                return original(fileName);
            }

            string? fileNameText = null;
            bool resolvedClientPath = false;
            if (MentionsSteamClientOrShortPath((byte*)fileName))
            {
                fileNameText = ReadAnsiLoadPath(fileName);
                resolvedClientPath = IsResolvedSteamClientPath(fileNameText);
            }

            if (!resolvedClientPath)
            {
                if (!PrefiltersSteamClient((byte*)fileName))
                {
                    return original(fileName);
                }

                fileNameText ??= ReadAnsiLoadPath(fileName);
                if (!IsBareSteamClientName(fileNameText ?? ReadUtf8String(fileName)))
                {
                    return original(fileName);
                }
            }

            var previous = bypassRegistryHooks;
            bypassRegistryHooks = true;
            try
            {
                var module = RedirectToSelf();
                DebugLog(
                    resolvedClientPath
                        ? $"LoadLibraryA(resolved steamclient path) -> own module (0x{module:X})."
                        : $"LoadLibraryA('steamclient...') -> own module (0x{module:X})."
                );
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

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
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
            if (MentionsOwnFile((byte*)fileName) && IsOwnModulePath(ReadUtf8String(fileName)))
            {
                DebugLog("LoadLibraryExA(own module path) -> existing cloaked module.");
                if (moduleHandle != 0)
                {
                    var referenced = ReferenceLoadedSelfModule();
                    if (referenced != 0)
                    {
                        return referenced;
                    }

                    DebugLog(
                        "LoadLibraryExA(own module path) -> own module could not be referenced; failing the load."
                    );
                    return 0;
                }

                return original(fileName, file, flags);
            }

            string? fileNameText = null;
            bool resolvedClientPath = false;
            if (MentionsSteamClientOrShortPath((byte*)fileName))
            {
                fileNameText = ReadAnsiLoadPath(fileName);
                resolvedClientPath = IsResolvedSteamClientPath(fileNameText);
            }

            if (!resolvedClientPath)
            {
                if (!PrefiltersSteamClient((byte*)fileName))
                {
                    return original(fileName, file, flags);
                }

                fileNameText ??= ReadAnsiLoadPath(fileName);
                if (!IsBareSteamClientName(fileNameText ?? ReadUtf8String(fileName)))
                {
                    return original(fileName, file, flags);
                }
            }

            var previous = bypassRegistryHooks;
            bypassRegistryHooks = true;
            try
            {
                var module = RedirectToSelf();
                DebugLog(
                    resolvedClientPath
                        ? $"LoadLibraryExA(resolved steamclient path) -> own module (0x{module:X})."
                        : $"LoadLibraryExA('steamclient...') -> own module (0x{module:X})."
                );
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
