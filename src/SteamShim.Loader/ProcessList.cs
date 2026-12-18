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

    /// <summary>
    /// Creation time of the process behind an ALREADY OPEN handle. Binding
    /// state to this value ( instead of the recyclable PID ) also works for a
    /// handle whose process has already exited - GetProcessTimes keeps the
    /// last values of the process object alive as long as a handle exists.
    /// </summary>
    public static bool TryGetCreationTime(IntPtr processHandle, out long creationTime)
    {
        creationTime = 0;
        if (processHandle == IntPtr.Zero)
        {
            return false;
        }
        return Native.GetProcessTimes(processHandle, out creationTime, out _, out _, out _);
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
            return GetImagePath(h);
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }

    /// <summary>
    /// Image path of a PID only when it still belongs to the expected process
    /// instance. Used before a PID-based lookup influences any decision ( e.g.
    /// resolving the DLL search directory for a delegated --attach ).
    /// </summary>
    public static string? GetImagePath(int pid, long expectedCreationTime)
    {
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            if (
                expectedCreationTime != 0
                && (!TryGetCreationTime(h, out long actualCreation) || actualCreation != expectedCreationTime)
            )
            {
                return null;
            }
            return GetImagePath(h);
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }

    /// <summary>
    /// Image path of the process behind an already open handle. Unlike the
    /// PID overload this can never resolve a DIFFERENT process that happens to
    /// reuse the PID.
    /// </summary>
    public static string? GetImagePath(IntPtr processHandle)
    {
        if (processHandle == IntPtr.Zero)
        {
            return null;
        }
        var sb = new StringBuilder(1024);
        uint size = (uint)sb.Capacity;
        return Native.QueryFullProcessImageNameW(processHandle, 0, sb, ref size)
            ? sb.ToString(0, (int)size)
            : null;
    }

    public static bool IsModuleLoaded(int pid, string dllFile)
    {
        return TryGetModuleBase(pid, dllFile, out _);
    }

    /// <summary>
    /// Base address of the module whose FULL path is exactly <paramref name="fullPath"/>.
    /// This is the identity proof for asynchronous loads: a same-named module
    /// from another directory (decoy) must not count as "the DLL was loaded".
    /// </summary>
    public static bool TryGetModuleBaseByPath(int pid, string fullPath, out IntPtr baseAddress) =>
        TryGetModuleBaseByPathDetailed(pid, fullPath, out baseAddress, out _);

    /// <summary>
    /// Like <see cref="TryGetModuleBaseByPath"/> but also reports whether the
    /// module snapshot itself was enumerated successfully, so callers can tell
    /// "not loaded" from "could not inspect the process".
    /// </summary>
    public static bool TryGetModuleBaseByPathDetailed(
        int pid,
        string fullPath,
        out IntPtr baseAddress,
        out bool snapshotSucceeded
    )
    {
        baseAddress = IntPtr.Zero;
        snapshotSucceeded = false;
        string expected;
        try
        {
            expected = Path.GetFullPath(fullPath);
        }
        catch
        {
            expected = fullPath;
        }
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
                string modulePath = m.ExePath;
                if (modulePath.Length > 0 && ModulePathEquals(modulePath, expected))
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

    private static bool ModulePathEquals(string modulePath, string expected)
    {
        if (string.Equals(modulePath, expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        try
        {
            return string.Equals(Path.GetFullPath(modulePath), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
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
