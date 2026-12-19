using System.Runtime.InteropServices;

namespace SteamShim.Demo;

/// <summary>
/// Resolves the owner of an inline hook on an audited LoadLibrary/registry
/// export. Steam's own overlay and client also hook some of these exports; a
/// prologue mismatch is ignored only when the jump transfers control into a
/// loaded, Valve-signed gameoverlayrenderer or steamclient module. The shim's
/// own hooks, private trampolines, other detours and unbacked targets remain
/// findings.
/// </summary>
internal static class HookAudit
{
    private const int MaxJumpHops = 8;

    internal static bool IsValveOverlayHook(
        nint address,
        LoadedModule[] modules,
        Func<string, bool> isValveSigned,
        out string? owner
    )
    {
        owner = null;
        if (address == 0)
            return false;
        nint current = address;
        for (int hop = 0; hop < MaxJumpHops; hop++)
        {
            if (!TryReadJumpTarget(current, modules, out nint target))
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

    private static bool TryReadJumpTarget(nint address, LoadedModule[] modules, out nint target)
    {
        target = 0;
        byte first = Marshal.ReadByte(address);
        byte second = first == 0x48 ? Marshal.ReadByte(address + 1) : (byte)0;
        if (first == 0xE9)
        {
            int relative = Marshal.ReadInt32(address + 1);
            target = unchecked(address + 5 + relative);
            return target != 0;
        }
        if (first == 0xEB)
        {
            sbyte relative = unchecked((sbyte)Marshal.ReadByte(address + 1));
            target = unchecked(address + 2 + relative);
            return target != 0;
        }
        if (
            first == 0x48
            && second == 0xB8
            && Marshal.ReadByte(address + 10) == 0xFF
            && Marshal.ReadByte(address + 11) == 0xE0
        )
        {
            target = Marshal.ReadIntPtr(address + 2);
            return target != 0;
        }
        int offset;
        if (first == 0xFF)
            offset = 0;
        else if (first == 0x48 && second == 0xFF)
            offset = 1;
        else
            return false;
        if (Marshal.ReadByte(address + offset + 1) != 0x25)
            return false;
        int displacement = Marshal.ReadInt32(address + offset + 2);
        nint slot = unchecked(address + offset + 6 + displacement);
        if (FindModule(modules, slot) is null)
            return false;
        return TryReadPointer(slot, out target) && target != 0;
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

    private static bool TryReadPointer(nint address, out nint value)
    {
        value = 0;
        var buffer = new byte[IntPtr.Size];
        if (
            !ReadProcessMemory(GetCurrentProcess(), address, buffer, (nuint)buffer.Length, out nuint read)
            || read != (nuint)buffer.Length
        )
            return false;
        value =
            IntPtr.Size == 8 ? (nint)BitConverter.ToInt64(buffer, 0) : (nint)BitConverter.ToInt32(buffer, 0);
        return true;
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
}
