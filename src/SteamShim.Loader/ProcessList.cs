using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim.Loader;

internal static unsafe class ProcessList
{
    private const int ERROR_NO_MORE_FILES = 18;
    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint PROCESS_CREATE_THREAD = 0x0002;

    public const uint InjectRights =
        PROCESS_VM_OPERATION
        | PROCESS_VM_READ
        | PROCESS_VM_WRITE
        | PROCESS_CREATE_THREAD
        | Native.PROCESS_QUERY_INFORMATION;

    public sealed record ProcEntry(int Pid, int ParentPid, string Name);

    /// <summary>
    /// Takes a process snapshot. Returns false when the snapshot could not be
    /// created or enumerated, so callers can distinguish a failed snapshot from
    /// an actually empty process list ( never treat failure as "no processes" ).
    /// </summary>
    public static bool TrySnapshot(out List<ProcEntry> list)
    {
        list = new List<ProcEntry>(300);
        IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
        {
            return false;
        }
        try
        {
            var e = new ProcessEntry32W { dwSize = (uint)sizeof(ProcessEntry32W) };
            if (!Native.Process32FirstW(snap, ref e))
            {
                int firstError = Marshal.GetLastWin32Error();
                list.Clear();
                return firstError == ERROR_NO_MORE_FILES;
            }
            do
            {
                list.Add(new ProcEntry((int)e.th32ProcessID, (int)e.th32ParentProcessID, e.Name));
            } while (Native.Process32NextW(snap, ref e));
            // Process32NextW returns false both at the natural end ( ERROR_NO_MORE_FILES )
            // and on a real enumeration error. A partial list must never be
            // mistaken for a complete snapshot.
            if (Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES)
            {
                list.Clear();
                return false;
            }
            return true;
        }
        finally
        {
            Native.CloseHandle(snap);
        }
    }

    public static List<ProcEntry> Snapshot() => TrySnapshot(out var list) ? list : [];

    /// <summary>Creation time of a process, used to bind cached state to a
    /// process identity instead of a recyclable PID.</summary>
    public static bool TryGetCreationTime(int pid, out long creationTime)
    {
        creationTime = 0;
        IntPtr handle = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (handle == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            return Native.GetProcessTimes(handle, out creationTime, out _, out _, out _);
        }
        finally
        {
            Native.CloseHandle(handle);
        }
    }

    public static string? GetImagePath(int pid)
    {
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return Native.QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString(0, (int)size) : null;
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }

    public static bool IsModuleLoaded(int pid, string dllFile)
    {
        return TryGetModuleBase(pid, dllFile, out _);
    }

    /// <summary>Full (64-bit) base address of a module loaded in the target.</summary>
    public static bool TryGetModuleBase(int pid, string dllFile, out IntPtr baseAddress) =>
        TryGetModuleBaseDetailed(pid, dllFile, out baseAddress, out _);

    /// <summary>
    /// Like <see cref="TryGetModuleBase"/>, but also reports whether the module
    /// snapshot itself was enumerated successfully. Callers that must distinguish
    /// "module absent" from "snapshot failed" ( or verify a module identity ) use
    /// this information instead of trusting a partial enumeration.
    /// </summary>
    public static bool TryGetModuleBaseDetailed(
        int pid,
        string dllFile,
        out IntPtr baseAddress,
        out bool snapshotSucceeded
    )
    {
        baseAddress = IntPtr.Zero;
        snapshotSucceeded = false;
        IntPtr snap = Native.CreateToolhelp32Snapshot(
            Native.TH32CS_SNAPMODULE | Native.TH32CS_SNAPMODULE32,
            (uint)pid
        );
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
        {
            return false;
        }
        try
        {
            var m = new ModuleEntry32W { dwSize = (uint)sizeof(ModuleEntry32W) };
            if (!Native.Module32FirstW(snap, ref m))
            {
                snapshotSucceeded = Marshal.GetLastWin32Error() == ERROR_NO_MORE_FILES;
                return false;
            }
            do
            {
                if (string.Equals(m.ModuleName, dllFile, StringComparison.OrdinalIgnoreCase))
                {
                    baseAddress = m.modBaseAddr;
                    snapshotSucceeded = true;
                    return true;
                }
            } while (Native.Module32NextW(snap, ref m));
            snapshotSucceeded = Marshal.GetLastWin32Error() == ERROR_NO_MORE_FILES;
            return false;
        }
        finally
        {
            Native.CloseHandle(snap);
        }
    }
}
