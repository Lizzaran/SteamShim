using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SteamShim.Demo;

/// <summary>
/// Resolves the owner of an inline hook on an audited LoadLibrary/registry
/// export. Steam's own overlay and client also hook some of these exports; a
/// prologue mismatch is ignored only when the jump transfers control into a
/// loaded, Valve-signed gameoverlayrenderer or steamclient module. The shim's
/// own hooks, private trampolines, other detours and unbacked targets remain
/// findings.
///
/// Every read of hook bytes, jump slots and jump targets goes through bounded
/// ReadProcessMemory calls. A jump instruction is decoded only when its full
/// prologue is readable; unmapped, no-access or execute-only pages, partially
/// readable page crossings and malformed prologues therefore end the chain
/// instead of dereferencing an invalid address in the audit process. Relay
/// stubs may live in readable unbacked memory: Steam's x64 overlay uses
/// FF 25 00 00 00 00 there with the pointer immediately after the stub.
/// </summary>
internal static class HookAudit
{
    private const int MaxJumpHops = 8;
    private const int MemCommit = 0x1000;
    private const uint PageGuard = 0x100;
    private const uint PageNoAccess = 0x01;
    private const uint ReadableProtections = 0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80;

    internal static bool IsValveOverlayHook(
        nint address,
        LoadedModule[] modules,
        Func<string, bool> isValveSigned,
        out string? owner
    ) => IsValveOverlayHook(address, modules, isValveSigned, is64Bit: IntPtr.Size == 8, out owner);

    internal static bool IsValveOverlayHook(
        nint address,
        LoadedModule[] modules,
        Func<string, bool> isValveSigned,
        bool is64Bit,
        out string? owner
    )
    {
        owner = null;
        if (address == 0)
            return false;
        nint current = address;
        for (int hop = 0; hop < MaxJumpHops; hop++)
        {
            if (!TryReadJumpTarget(current, is64Bit, out nint target))
                return false;
            LoadedModule? module = FindModule(modules, target);
            if (module is not { } targetModule)
            {
                // Overlay hooks relay through a small unbacked stub before
                // reaching gameoverlayrenderer; follow it within a bound.
                current = target;
                continue;
            }
            string path = ModuleAudit.Normalize(targetModule.Path);
            if (path.Length == 0 || !IsOverlayOrClientName(Path.GetFileName(path)))
                return false;
            if (!isValveSigned(path))
                return false;
            owner = path;
            return true;
        }
        return false;
    }

    internal static bool IsOverlayOrClientName(string fileName) =>
        fileName.StartsWith("gameoverlayrenderer", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("steamclient", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads exactly <paramref name="buffer"/>.Length bytes from the current
    /// process. The range must be committed and carry an explicit read
    /// protection according to VirtualQuery (no-access, guard and execute-only
    /// pages are rejected), and ReadProcessMemory must return the full length.
    /// The hook audit performs no raw pointer dereferences.
    /// </summary>
    internal static bool TryReadBytes(nint address, Span<byte> buffer)
    {
        if (address == 0 || buffer.IsEmpty)
            return false;
        if (!IsReadableRange(address, buffer.Length))
            return false;
        byte[] data = new byte[buffer.Length];
        if (
            !ReadProcessMemory(GetCurrentProcess(), address, data, (nuint)data.Length, out nuint read)
            || read != (nuint)data.Length
        )
            return false;
        data.CopyTo(buffer);
        return true;
    }

    private static bool IsReadableRange(nint address, int length)
    {
        ulong start = unchecked((ulong)address);
        ulong end = start + (ulong)length;
        if (end < start)
            return false;
        ulong cursor = start;
        while (cursor < end)
        {
            if (
                VirtualQuery(
                    unchecked((nint)cursor),
                    out MemoryBasicInformation info,
                    (nuint)Marshal.SizeOf<MemoryBasicInformation>()
                ) == 0
            )
                return false;
            if (info.State != MemCommit)
                return false;
            uint protection = info.Protect;
            if ((protection & PageGuard) != 0 || (protection & PageNoAccess) != 0)
                return false;
            // PAGE_EXECUTE alone is not a readable range; only protections with
            // an explicit read component are dereferenced.
            if ((protection & ReadableProtections) == 0)
                return false;
            ulong regionEnd = unchecked((ulong)info.BaseAddress + (ulong)info.RegionSize);
            if (regionEnd <= cursor)
                return false;
            cursor = Math.Min(regionEnd, end);
        }
        return true;
    }

    private static bool TryReadJumpTarget(nint address, bool is64Bit, out nint target)
    {
        target = 0;
        if (!TryReadByte(address, out byte first))
            return false;

        if (first == 0xE9)
        {
            if (!TryReadInt32(address + 1, out int relative))
                return false;
            target = unchecked(address + 5 + relative);
            return target != 0;
        }
        if (first == 0xEB)
        {
            if (!TryReadByte(address + 1, out byte relative))
                return false;
            target = unchecked(address + 2 + (sbyte)relative);
            return target != 0;
        }
        if (is64Bit && first == 0x48)
        {
            if (!TryReadByte(address + 1, out byte second))
                return false;
            if (second == 0xB8)
            {
                // mov rax, imm64; jmp rax
                if (!TryReadInt64(address + 2, out long absolute))
                    return false;
                if (!TryReadByte(address + 10, out byte ff) || ff != 0xFF)
                    return false;
                if (!TryReadByte(address + 11, out byte e0) || e0 != 0xE0)
                    return false;
                target = unchecked((nint)absolute);
                return target != 0;
            }
            if (second == 0xFF)
                return TryReadIndirectSlot(address, offset: 1, is64Bit: true, out target);
            return false;
        }
        if (first == 0xFF)
            return TryReadIndirectSlot(address, offset: 0, is64Bit, out target);
        if (first == 0xB8)
        {
            // mov eax, imm32; jmp rax/eax. On x64 the immediate is zero-extended,
            // on x86 it is the absolute 32-bit target.
            if (!TryReadUInt32(address + 1, out uint absolute))
                return false;
            if (!TryReadByte(address + 5, out byte ff) || ff != 0xFF)
                return false;
            if (!TryReadByte(address + 6, out byte e0) || e0 != 0xE0)
                return false;
            target = unchecked((nint)absolute);
            return target != 0;
        }
        if (!is64Bit && first == 0x68)
        {
            // push imm32; ret (x86 absolute jump).
            if (!TryReadUInt32(address + 1, out uint absolute))
                return false;
            if (!TryReadByte(address + 5, out byte ret) || ret != 0xC3)
                return false;
            target = unchecked((nint)absolute);
            return target != 0;
        }
        return false;
    }

    private static bool TryReadIndirectSlot(nint address, int offset, bool is64Bit, out nint target)
    {
        target = 0;
        if (!TryReadByte(address + offset + 1, out byte modrm) || modrm != 0x25)
            return false;
        if (!TryReadInt32(address + offset + 2, out int displacement))
            return false;
        // x64 FF 25 is RIP-relative; x86 FF 25 addresses an absolute 32-bit slot.
        nint slot = is64Bit
            ? unchecked(address + offset + 6 + displacement)
            : unchecked((nint)(uint)displacement);
        // A slot in readable unbacked relay memory is allowed (Steam's x64
        // overlay uses FF 25 00 00 00 00 with the pointer after the stub).
        // TryReadPointer follows TryReadBytes and therefore only explicitly
        // readable, fully resident ranges; the hop bound and the final
        // Valve-signed overlay/client attribution still apply.
        if (slot == 0)
            return false;
        return TryReadPointer(slot, is64Bit, out target) && target != 0;
    }

    private static bool TryReadByte(nint address, out byte value)
    {
        Span<byte> buffer = stackalloc byte[1];
        if (!TryReadBytes(address, buffer))
        {
            value = 0;
            return false;
        }
        value = buffer[0];
        return true;
    }

    private static bool TryReadInt32(nint address, out int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        if (!TryReadBytes(address, buffer))
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        return true;
    }

    private static bool TryReadUInt32(nint address, out uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        if (!TryReadBytes(address, buffer))
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        return true;
    }

    private static bool TryReadInt64(nint address, out long value)
    {
        Span<byte> buffer = stackalloc byte[8];
        if (!TryReadBytes(address, buffer))
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadInt64LittleEndian(buffer);
        return true;
    }

    private static bool TryReadPointer(nint address, bool is64Bit, out nint value)
    {
        value = 0;
        if (is64Bit)
        {
            if (!TryReadInt64(address, out long raw))
                return false;
            value = unchecked((nint)raw);
            return true;
        }
        if (!TryReadUInt32(address, out uint raw32))
            return false;
        // x86 pointers are 32 bits; zero-extend them on a 64-bit test host.
        value = unchecked((nint)raw32);
        return true;
    }

    private static LoadedModule? FindModule(LoadedModule[] modules, nint address)
    {
        ulong value = unchecked((ulong)address);
        foreach (var module in modules)
        {
            ulong start = unchecked((ulong)module.Base);
            if (module.Size != 0 && value >= start && value - start < module.Size)
                return module;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public int State;
        public uint Protect;
        public int Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(
        nint process,
        nint baseAddress,
        [Out] byte[] buffer,
        nuint size,
        out nuint read
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQuery(nint address, out MemoryBasicInformation buffer, nuint length);
}
