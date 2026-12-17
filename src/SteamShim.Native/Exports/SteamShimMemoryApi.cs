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
    private static nint FindBytePattern(nint self, nint range, nint bytes, nint mask) =>
        FindBytePatternCore(range, bytes, mask, -1);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint FindBytePatternBounded(nint self, nint range, nint bytes, nint bytesLength, nint mask)
    {
        try
        {
            if (bytesLength < 0 || bytesLength > int.MaxValue)
            {
                return 0;
            }
            return FindBytePatternCore(range, bytes, mask, (int)bytesLength);
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    private static bool IsReadableProtection(uint protect) =>
        protect != 0 && (protect & (PageGuard | PageNoAccess)) == 0 && (protect & 0xFF) != PageExecute;

    // ProtectWrite must keep execute permission on code pages while the write
    // happens: another thread may be executing instructions on the same page.
    // Executable protections are 0x10/0x20/0x40/0x80; everything else only
    // needs write access.
    private static bool IsExecutableProtection(uint protect) =>
        (protect & 0xFF) is PageExecute or PageExecuteRead or PageExecuteReadWrite or PageExecuteWriteCopy;

    private static bool IsReadableRange(nint address, nuint length)
    {
        if (address == 0 || length == 0)
        {
            return false;
        }
        nint cursor = address;
        nint end = address + (nint)length;
        if (end < address)
        {
            return false;
        }
        while (cursor < end)
        {
            if (VirtualQuery(cursor, out var info, (nuint)sizeof(MemoryBasicInformation)) == 0)
            {
                return false;
            }
            if (info.State != MemCommit || !IsReadableProtection(info.Protect))
            {
                return false;
            }
            nint regionEnd = info.BaseAddress + (nint)info.RegionSize;
            if (regionEnd <= cursor)
            {
                return false;
            }
            if (regionEnd >= end)
            {
                return true;
            }
            cursor = regionEnd;
        }
        return true;
    }

    private static nint FindBytePatternCore(nint range, nint bytes, nint mask, int declaredBytesLength)
    {
        try
        {
            if (range == 0 || bytes == 0 || mask == 0)
            {
                return 0;
            }

            var pattern = ReadUtf8String(mask);
            if (pattern.Length == 0)
            {
                return 0;
            }
            if (declaredBytesLength >= 0 && declaredBytesLength < pattern.Length)
            {
                return 0;
            }
            var limits = (NativeModuleRange*)range;
            if (limits->End <= limits->Start)
            {
                return 0;
            }
            if (!IsReadableRange(bytes, (nuint)pattern.Length))
            {
                return 0;
            }
            // Scan only committed-readable spans within the module range. Each
            // span may merge adjacent readable regions, so a pattern crossing
            // a page boundary is still found; unreadable gaps are skipped
            // instead of dereferenced.
            nint scan = limits->Start;
            nint end = limits->End;
            while (scan < end)
            {
                if (VirtualQuery(scan, out var info, (nuint)sizeof(MemoryBasicInformation)) == 0)
                {
                    break;
                }
                nint regionEnd = info.BaseAddress + (nint)info.RegionSize;
                if (regionEnd <= scan)
                {
                    break;
                }
                if (
                    info.State != MemCommit
                    || !IsReadableProtection(info.Protect)
                    || info.BaseAddress != scan
                )
                {
                    scan = regionEnd < end ? regionEnd : end;
                    continue;
                }
                nint spanEnd = regionEnd < end ? regionEnd : end;
                while (spanEnd < end)
                {
                    if (VirtualQuery(spanEnd, out var next, (nuint)sizeof(MemoryBasicInformation)) == 0)
                    {
                        break;
                    }
                    if (
                        next.State != MemCommit
                        || !IsReadableProtection(next.Protect)
                        || next.BaseAddress != spanEnd
                    )
                    {
                        break;
                    }
                    nint nextEnd = next.BaseAddress + (nint)next.RegionSize;
                    if (nextEnd <= spanEnd)
                    {
                        break;
                    }
                    spanEnd = nextEnd < end ? nextEnd : end;
                }

                // Include the last valid start position ( <= ) and require the
                // final byte to match even for a '?' mask.
                nint lastCandidate = spanEnd - pattern.Length;
                for (var candidate = scan; candidate <= lastCandidate; candidate++)
                {
                    var match = true;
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
                scan = spanEnd;
            }

            return 0;
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    internal static bool ProtectWrite(nint range, nint destination, nuint length, Action write)
    {
        if (range == 0 || destination == 0 || length == 0)
        {
            return false;
        }

        var limits = (NativeModuleRange*)range;
        var start = limits->Start;
        var end = limits->End;
        if (end <= start || destination < start || destination > end || (nuint)(end - destination) < length)
        {
            return false;
        }

        // Walk the affected pages, remember each page's original protection and
        // make the range writable. Executable pages get PAGE_EXECUTE_READWRITE
        // for the duration of the write ( never dropping execute while another
        // thread may run the code ); non-executable pages stay non-executable
        // ( no RWX ). The write is only performed when the whole range was
        // successfully prepared.
        var segments = new List<(nint Address, nuint Size, uint Protection)>();
        try
        {
            var cursor = destination;
            var remaining = length;
            while (remaining > 0)
            {
                if (VirtualQuery(cursor, out var info, (nuint)sizeof(MemoryBasicInformation)) == 0)
                {
                    return false;
                }
                if (info.State != MemCommit || (info.Protect & (PageGuard | PageNoAccess)) != 0)
                {
                    return false;
                }

                var regionEnd = info.BaseAddress + (nint)info.RegionSize;
                var segmentEnd = cursor + (nint)remaining < regionEnd ? cursor + (nint)remaining : regionEnd;
                if (segmentEnd <= cursor)
                {
                    return false;
                }
                var segmentSize = (nuint)(segmentEnd - cursor);
                var writeProtection = IsExecutableProtection(info.Protect)
                    ? PageExecuteReadWrite
                    : PageReadWrite;
                if (!VirtualProtect(cursor, segmentSize, writeProtection, out var previous))
                {
                    return false;
                }
                segments.Add((cursor, segmentSize, previous));
                remaining -= segmentSize;
                cursor = segmentEnd;
            }
            if (segments.Count > 0)
                limits->Protection = segments[0].Protection;
            write();
            return true;
        }
        finally
        {
            for (int index = segments.Count - 1; index >= 0; index--)
            {
                var segment = segments[index];
                VirtualProtect(segment.Address, segment.Size, segment.Protection, out _);
            }
            if (segments.Count > 0)
                limits->Protection = segments[0].Protection;
        }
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
