using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim;

public static unsafe partial class Native
{
    private static void InstallRegistryHooks()
    {
        if (originalQueryValueWide != 0 && originalQueryValueAnsi != 0)
        {
            return;
        }

        // MinHook is linked statically - the MH_* P/Invokes resolve onto the
        // linked symbols at build time. NativeLibrary.Load below takes the
        // Windows loader lock: installers must never run under
        // SynchronizationRoot ( R3-N-02 ).
        LoaderLockProbe?.Invoke("registry-hooks");
        var hookStatus = MH_Initialize();
        if (hookStatus is not (0 or 1))
        {
            throw new IOException($"MH_Initialize: {hookStatus}");
        }

        var registryModule = NativeLibrary.Load("advapi32.dll");
        nint originalWideQuery = 0;
        nint originalAnsiQuery = 0;
        hookStatus = MH_CreateHook(
            NativeLibrary.GetExport(registryModule, "RegQueryValueExW"),
            (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, nint, int>)&RegQueryWide,
            &originalWideQuery
        );
        if (hookStatus != 0)
        {
            throw new IOException($"MH_CreateHook W: {hookStatus}");
        }

        originalQueryValueWide = originalWideQuery;
        hookStatus = MH_CreateHook(
            NativeLibrary.GetExport(registryModule, "RegQueryValueExA"),
            (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, nint, int>)&RegQueryAnsi,
            &originalAnsiQuery
        );
        if (hookStatus != 0)
        {
            throw new IOException($"MH_CreateHook A: {hookStatus}");
        }

        originalQueryValueAnsi = originalAnsiQuery;
        InstallRegistryGetValueHooks();
        InstallLibraryRedirectHooks();
        hookStatus = MH_EnableHook(0);
        if (hookStatus != 0)
        {
            throw new IOException($"MH_EnableHook: {hookStatus}");
        }
    }

    // Shared hook guards: the redirect only applies to SteamClientDll value
    // queries from the game's steam_api. The raw-byte prefix check keeps the
    // filter allocation-free - the string is only marshalled when the prefix
    // actually matched ( the rare Steam case ).
    private static bool ShouldBypassWide(nint name, nint size) =>
        bypassRegistryHooks
        || name == 0
        || size == 0
        || !RawStartsWithSteamClient((char*)name)
        || !IsSteamClientValueName(Marshal.PtrToStringUni(name));

    private static bool ShouldBypassAnsi(nint name, nint size) =>
        bypassRegistryHooks
        || name == 0
        || size == 0
        || !RawStartsWithSteamClient((byte*)name)
        || !IsSteamClientValueName(ReadUtf8String(name));

    // Only the two exact value names the commercial client queries are
    // redirected; unrelated values that merely contain the prefix stay intact.
    private static bool IsSteamClientValueName(string? name) =>
        name is "SteamClientDll" or "SteamClientDll64";

    /// <summary>
    /// A 64-bit process can never load the 32-bit steamclient and vice versa.
    /// The game's steam_api typically probes BOTH value names; only the one
    /// matching the process bitness can become the wrapped original client.
    /// The wrong-bitness query is still answered with our redirect, but it
    /// never triggers a client load - attempting it would only produce a
    /// caught ERROR_BAD_EXE_FORMAT exception and error-log noise.
    /// </summary>
    private static bool ValueNameMatchesProcessBitness(string valueName) =>
        Environment.Is64BitProcess
            ? valueName.EndsWith("64", StringComparison.Ordinal)
            : !valueName.EndsWith("64", StringComparison.Ordinal);

    /// <summary>
    /// Bounded REG_SZ readers for the hook answers: a registry string is
    /// only valid up to the caller-supplied capacity, and
    /// Marshal.PtrToStringUni/Ansi would scan past the buffer whenever a
    /// value is not NUL-terminated inside it.
    /// </summary>
    private static string? ReadBoundedRegistryUnicode(nint data, uint capacity)
    {
        if (data == 0 || capacity < sizeof(char))
        {
            return null;
        }

        var characters = (char*)data;
        var limit = (int)Math.Min(capacity / sizeof(char), 4096);
        var length = 0;
        while (length < limit && characters[length] != '\0')
        {
            length++;
        }

        return new string(characters, 0, length);
    }

    private static string? ReadBoundedRegistryAnsi(nint data, uint capacity)
    {
        if (data == 0 || capacity == 0)
        {
            return null;
        }

        var bytes = (byte*)data;
        var limit = (int)Math.Min(capacity, 4096);
        var length = 0;
        while (length < limit && bytes[length] != 0)
        {
            length++;
        }

        return AnsiEncoding().GetString(bytes, length);
    }

    /// <summary>
    /// Hot-path prefix check on RAW bytes ( zero allocations ): every
    /// RegQueryValueExW / RegGetValueW in the whole process passes this
    /// filter, so the common case ( unrelated name ) must not marshal a
    /// string. Case-insensitive ASCII compare of the 14 reference chars.
    /// </summary>
    private static bool RawStartsWithSteamClient(char* name)
    {
        const string Marker = "SteamClientDll";
        for (var i = 0; i < Marker.Length; i++)
        {
            var c = name[i];
            if (c == '\0')
            {
                return false;
            }

            var m = Marker[i];
            if (c != m && (c | 0x20) != (m | 0x20))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>ANSI flavor of the raw prefix check.</summary>
    private static bool RawStartsWithSteamClient(byte* name)
    {
        const string Marker = "SteamClientDll";
        for (var i = 0; i < Marker.Length; i++)
        {
            var c = name[i];
            if (c == 0)
            {
                return false;
            }

            var m = (byte)Marker[i];
            if (c != m && (c | 0x20) != (m | 0x20))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Shared answer writer for all four registry hooks: reports our own module
    /// path in the queried encoding and returns the Win32 result code
    /// ( 0 = success, 234 = ERROR_MORE_DATA ). The log prefix keeps the
    /// per-hook debug output byte-identical where it existed.
    /// </summary>
    private static int WriteModulePathAnswer(
        nint data,
        uint capacity,
        nint size,
        nint type,
        byte[] bytes,
        string? logPrefix
    )
    {
        // The synthesized answer is a REG_SZ string ( type out parameter of
        // RegQueryValueEx / pvType of RegGetValue ).
        if (type != 0)
            *(uint*)type = 1;
        *(uint*)size = (uint)bytes.Length;
        if (capacity < bytes.Length)
        {
            if (logPrefix != null)
            {
                DebugLog($"{logPrefix}: buffer too small -> ERROR_MORE_DATA (234)");
            }

            return 234;
        }

        bytes.CopyTo(new Span<byte>((void*)data, bytes.Length));
        if (logPrefix != null)
        {
            DebugLog($"{logPrefix}: redirecting to '{moduleFilePath}'");
        }

        return 0;
    }

    // Responses for SteamClientDll64 are always synthesized with our own module
    // path - even when the registry value is missing ( result != 0 ) or empty.
    // Without this synthesis the game's steam_api would load the original
    // steamclient and the emulation would never take effect.
    [UnmanagedCallersOnly(EntryPoint = "SHIM_RegQueryValueExW", CallConvs = [typeof(CallConvStdcall)])]
    public static int RegQueryWide(nint key, nint name, nint reserved, nint type, nint data, nint size)
    {
        var capacity = size == 0 ? 0 : *(uint*)size;
        var result = (
            (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, nint, int>)originalQueryValueWide
        )(key, name, reserved, type, data, size);
        try
        {
            if (ShouldBypassWide(name, size))
            {
                return result;
            }

            if (data == 0)
            {
                // Size query: answer with our own module path.
                DebugLog($"RegQueryW SteamClientDll64 (size query): result={result}");
                if (type != 0)
                    *(uint*)type = 1;
                *(uint*)size = (uint)((moduleFilePath.Length + 1) * 2);
                return 0;
            }

            // The queried original path is only valid when the original call
            // succeeded; otherwise it is resolved through the SteamPath
            // fallback.
            var path = result == 0 && capacity > 0 ? ReadBoundedRegistryUnicode(data, capacity) : null;
            DebugLog($"RegQueryW SteamClientDll64: result={result} capacity={capacity} path='{path}'");
            if (result == 234)
            {
                // ERROR_MORE_DATA: the caller's buffer was too small and a
                // retry with a bigger buffer follows. The original path from
                // THIS call is invalid - resolving the SteamPath fallback now
                // would lock in the WRONG original client before the retry
                // delivers the real one.
                DebugLog("RegQueryW: buffer too small - deferring client load to the retry.");
            }
            else if (!ValueNameMatchesProcessBitness(Marshal.PtrToStringUni(name) ?? ""))
            {
                // The queried value belongs to the OTHER bitness' client
                // ( e.g. SteamClientDll in an x64 process ): answer with our
                // redirect, but let the matching-bitness query load the
                // original client - it always follows.
                DebugLog("RegQueryW: wrong-bitness client value - redirect only.");
            }
            else
            {
                FixConfiguration.ApplyEnvironment(Runtime.Configuration.ConnectedEnvironment());
                var resolved = ResolveSteamClientPath(path);
                DebugLog($"RegQueryW: resolved original steamclient: '{resolved}'");
                LoadSteamClient(resolved);
            }
            return WriteModulePathAnswer(
                data,
                capacity,
                size,
                type,
                Encoding.Unicode.GetBytes(moduleFilePath + "\0"),
                "RegQueryW"
            );
        }
        catch (Exception error)
        {
            RecordError(error);
            return result;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "SHIM_RegQueryValueExA", CallConvs = [typeof(CallConvStdcall)])]
    public static int RegQueryAnsi(nint key, nint name, nint reserved, nint type, nint data, nint size)
    {
        var capacity = size == 0 ? 0 : *(uint*)size;
        var result = (
            (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, nint, int>)originalQueryValueAnsi
        )(key, name, reserved, type, data, size);
        try
        {
            if (ShouldBypassAnsi(name, size))
            {
                return result;
            }

            if (data == 0)
            {
                DebugLog($"RegQueryA SteamClientDll64 (size query): result={result}");
                if (type != 0)
                    *(uint*)type = 1;
                *(uint*)size = (uint)(AnsiEncoding().GetByteCount(moduleFilePath) + 1);
                return 0;
            }

            var path = result == 0 && capacity > 0 ? ReadBoundedRegistryAnsi(data, capacity) : null;
            DebugLog($"RegQueryA SteamClientDll64: result={result} capacity={capacity} path='{path}'");
            if (result == 234)
            {
                // ERROR_MORE_DATA: retry with a bigger buffer follows - see
                // the wide variant above.
                DebugLog("RegQueryA: buffer too small - deferring client load to the retry.");
            }
            else if (!ValueNameMatchesProcessBitness(ReadUtf8String(name)))
            {
                DebugLog("RegQueryA: wrong-bitness client value - redirect only.");
            }
            else
            {
                FixConfiguration.ApplyEnvironment(Runtime.Configuration.ConnectedEnvironment());
                var resolved = ResolveSteamClientPath(path);
                DebugLog($"RegQueryA: resolved original steamclient: '{resolved}'");
                LoadSteamClient(resolved);
            }
            return WriteModulePathAnswer(
                data,
                capacity,
                size,
                type,
                AnsiEncoding().GetBytes(moduleFilePath + "\0"),
                null
            );
        }
        catch (Exception error)
        {
            RecordError(error);
            return result;
        }
    }
}
