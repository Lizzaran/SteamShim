using System.Runtime.InteropServices;

namespace SteamShim.Loader;

internal static unsafe partial class Native
{
    public const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    public const uint PROCESS_CREATE_PROCESS = 0x0080;
    public const int PROC_THREAD_ATTRIBUTE_NUMBER = 0x00020000; // PROC_THREAD_ATTRIBUTE_PARENT_PROCESS

    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public IntPtr AttributeList;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool InitializeProcThreadAttributeList(
        IntPtr attributeList,
        int attributeCount,
        uint flags,
        ref IntPtr size
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool UpdateProcThreadAttribute(
        IntPtr attributeList,
        uint flags,
        IntPtr attribute,
        IntPtr value,
        IntPtr size,
        IntPtr previousValue,
        IntPtr returnSize
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeleteProcThreadAttributeList(IntPtr attributeList);

    /// <summary>
    /// Opens a candidate to act as the spoofed parent process. Fault-tolerant: on
    /// any problem IntPtr.Zero is returned and the target starts normally.
    /// </summary>
    public static IntPtr OpenParentCandidate(string nameOrPid)
    {
        try
        {
            if (int.TryParse(nameOrPid, out int pid) && pid > 0)
            {
                return OpenProcess(PROCESS_CREATE_PROCESS, false, (uint)pid);
            }

            int foundPid = 0;
            foreach (ProcessList.ProcEntry p in ProcessList.Snapshot())
            {
                if (string.Equals(p.Name, nameOrPid, StringComparison.OrdinalIgnoreCase))
                {
                    foundPid = p.Pid;
                    break;
                }
            }
            if (foundPid == 0)
            {
                return IntPtr.Zero;
            }

            return OpenProcess(PROCESS_CREATE_PROCESS, false, (uint)foundPid);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }
}
