using System.Runtime.InteropServices;

public sealed partial class DemoTests
{
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageNoAccess = 0x01;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecute = 0x10;
    private const uint CreateSuspended = 0x00000004;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(nint address, nuint size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualProtect(nint address, nuint size, uint newProtect, out uint oldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateThread(
        nint attributes,
        nuint stackSize,
        nint startAddress,
        nint parameter,
        uint flags,
        out uint threadId
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateThread(nint thread, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    private static nint AllocatePages(nuint size)
    {
        nint address = VirtualAlloc(0, size, MemCommit | MemReserve, PageReadWrite);
        if (address == 0)
            throw new InvalidOperationException(
                $"VirtualAlloc({size}) failed (error {Marshal.GetLastWin32Error()})."
            );
        return address;
    }

    private static nint AllocateLowPages(nuint size)
    {
        foreach (nint preferred in new nint[] { 0x10000000, 0x20000000, 0x30000000, 0x40000000 })
        {
            nint address = VirtualAlloc(preferred, size, MemCommit | MemReserve, PageReadWrite);
            if (address != 0)
                return address;
        }
        throw new InvalidOperationException(
            $"VirtualAlloc below 4 GB failed (error {Marshal.GetLastWin32Error()})."
        );
    }

    private static void FreePages(nint address)
    {
        if (address != 0)
            _ = VirtualFree(address, 0, MemRelease);
    }

    private static void ProtectPages(nint address, nuint size, uint protection)
    {
        if (!VirtualProtect(address, size, protection, out _))
            throw new InvalidOperationException(
                $"VirtualProtect(0x{address:X}, {size}) failed (error {Marshal.GetLastWin32Error()})."
            );
    }
}
