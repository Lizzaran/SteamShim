using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim;

public static unsafe partial class Native
{
    // Export SteamShim, original vftable RVA 0x22bee0, 15 slots plus the
    // additive length-bounded pattern-scan slot at index 15.
    // These functions return independent CRT allocations, owned by the caller.
    private static nint fixApiInstance;

    private static nint AllocateString(string value, bool wide = false)
    {
        var bytes = (wide ? Encoding.Unicode : Encoding.UTF8).GetBytes(value + "\0");
        var buffer = CrtAllocate((nuint)bytes.Length);
        if (buffer == 0)
        {
            throw new OutOfMemoryException();
        }

        Marshal.Copy(bytes, 0, buffer, bytes.Length);
        return buffer;
    }

    private static nint GetFixApiInstance()
    {
        lock (SynchronizationRoot)
        {
            if (fixApiInstance != 0)
            {
                return fixApiInstance;
            }

            var table = (nint*)NativeMemory.Alloc((nuint)(16 * sizeof(nint)));
            table[0] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint>)&ConvertUtf8ToUtf16;
            table[1] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&ReadConfigurationString;
            table[2] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&ReadConfigurationFlag;
            table[3] = (nint)(delegate* unmanaged[Cdecl]<nint, ulong>)&GetCurrentSteamId;
            table[4] = (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetCurrentSteamIdString;
            table[5] = (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetCurrentPersonaName;
            table[6] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, byte>)&HideModule;
            table[7] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint>)&GetModuleRange;
            table[8] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint>)&FindBytePattern;
            table[9] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, byte, nuint, byte>)&FillMemory;
            table[10] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nuint, byte>)&CopyMemory;
            table[11] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, byte>)&CreateNativeHook;
            table[12] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, byte>)&RemoveNativeHook;
            table[13] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, byte, nint>)&GetGenericSteamInterface;
            table[14] = (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetDataDirectory;
            table[15] = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint>)&FindBytePatternBounded;
            var instance = (nint*)NativeMemory.AllocZeroed(2, (nuint)sizeof(nint));
            instance[0] = (nint)table;
            fixApiInstance = (nint)instance;
            return fixApiInstance;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ConvertUtf8ToUtf16(nint self, nint text)
    {
        try
        {
            return text == 0 ? 0 : AllocateString(ReadUtf8String(text), true);
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint GetGenericSteamInterface(nint self, nint version, byte original)
    {
        try
        {
            EnsureSteamClient();
            var create = (delegate* unmanaged[Cdecl]<nint, nint, nint>)
                NativeLibrary.GetExport(steamClientHandle, "CreateInterface");
            var client = create(GetUtf8Pointer("SteamClient021"), 0);
            if (client == 0)
            {
                return 0;
            }

            if (original == 0)
            {
                client = Wrap(client, "SteamClient021");
                // R5-N-02: Wrap returns 0 when a loader-lock caller cannot
                // wait for an in-flight live-registry scan. Never dereference
                // a deferred result.
                if (client == 0)
                {
                    return 0;
                }
            }

#if STEAMSHIM_X86
            return ((delegate* unmanaged[Thiscall]<nint, int, int, nint, nint>)(*(nint**)client)[12])(
#else
            return ((delegate* unmanaged[Cdecl]<nint, int, int, nint, nint>)(*(nint**)client)[12])(
#endif
                client,
                1,
                1,
                version
            );
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint GetDataDirectory(nint self)
    {
        try
        {
            return AllocateString(Runtime.DataDirectory);
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "SteamShim", CallConvs = [typeof(CallConvCdecl)])]
    public static nint SteamShimExport()
    {
        try
        {
            EnsureModule();
            var attach = EnsureAttachedInternal(!IsLoaderLockHeldByCurrentThread());
            if (attach != AttachResult.Completed)
            {
                throw new IOException(
                    attach == AttachResult.Deferred
                        ? "SteamShim attach is still in progress on another thread."
                        : ReadLastError()
                );
            }

            return GetFixApiInstance();
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }
}
