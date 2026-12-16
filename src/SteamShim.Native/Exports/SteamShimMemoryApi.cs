using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte HideModule(nint self, nint module)
    {
        try
        {
            if (module == 0)
            {
                return 0;
            }

            // The old API slot forwards arbitrary modules without the
            // CloakModule guard: the PEB walk behind HideModuleFromPeb is
            // verified for x64 only ( PEB.Ldr at +0x18; on x86 that offset
            // is ProcessHeap ). Refuse on x86 instead of corrupting memory.
            if (!Environment.Is64BitProcess)
            {
                DebugLog("SteamShim API HideModule: PEB cloaking is x64-only - refused on x86.");
                return 0;
            }

            HideModuleFromPeb(module);
            return 1;
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint GetModuleRange(nint self, nint name)
    {
        try
        {
            var module = GetModuleHandleA(name == 0 ? null : Marshal.PtrToStringAnsi(name));
            if (
                module == 0
                || !K32GetModuleInformation(-1, module, out var info, (uint)sizeof(ModuleInformation))
            )
            {
                return 0;
            }

            var range = (NativeModuleRange*)CrtAllocate((nuint)sizeof(NativeModuleRange));
            if (range == null)
            {
                throw new OutOfMemoryException();
            }

            range->Start = info.Base;
            range->End = info.Base + checked((nint)info.Size);
            range->Protection = 0;
            range->Reserved = 0;
            return (nint)range;
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint FindBytePattern(nint self, nint range, nint bytes, nint mask)
    {
        try
        {
            if (range == 0 || bytes == 0 || mask == 0)
            {
                return 0;
            }

            var pattern = ReadUtf8String(mask);
            var limits = (NativeModuleRange*)range;
            // Preserve the recovered loop's exclusive final start position and
            // requirement that the final byte matches even for a '?' mask.
            for (var candidate = limits->Start; candidate < limits->End - pattern.Length; candidate++)
            {
                var match = pattern.Length > 0;
                for (int index = 0; index < pattern.Length; index++)
                {
                    if (
                        (pattern[index] != '?' || index == pattern.Length - 1)
                        && ((byte*)candidate)[index] != ((byte*)bytes)[index]
                    )
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return candidate;
                }
            }

            return 0;
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    private static bool ProtectWrite(nint range, nint destination, nuint length, Action write)
    {
        if (range == 0 || destination == 0 || length == 0)
        {
            return false;
        }

        // Protect the whole write range: a cross-page write would otherwise
        // hit unprotected memory at the first page boundary.
        if (!VirtualProtect(destination, length, PageExecuteReadWrite, out var previousProtection))
        {
            return false;
        }

        ((NativeModuleRange*)range)->Protection = previousProtection;
        try
        {
            write();
        }
        finally
        {
            VirtualProtect(destination, length, previousProtection, out var replacedProtection);
            ((NativeModuleRange*)range)->Protection = replacedProtection;
        }

        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FillMemory(nint self, nint range, nint destination, byte value, nuint length)
    {
        try
        {
            return ToNativeBool(
                ProtectWrite(range, destination, length, () =>
                    new Span<byte>((void*)destination, checked((int)length)).Fill(value)
                )
            );
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte CopyMemory(nint self, nint range, nint destination, nint source, nuint length)
    {
        try
        {
            return ToNativeBool(
                source != 0
                    && ProtectWrite(range, destination, length, () =>
                        new ReadOnlySpan<byte>((void*)source, checked((int)length)).CopyTo(
                            new Span<byte>((void*)destination, checked((int)length))
                        )
                    )
            );
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }
}
