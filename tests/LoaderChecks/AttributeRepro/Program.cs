using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SteamShim.LoaderChecks;

internal static unsafe class Program
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SIW
    {
        public uint cb;
        public IntPtr lpReserved,
            lpDesktop,
            lpTitle;
        public uint dwX,
            dwY,
            dwXSize,
            dwYSize,
            dwXCountChars,
            dwYCountChars,
            dwFillAttribute,
            dwFlags;
        public ushort wShowWindow,
            cbReserved2;
        public IntPtr lpReserved2,
            hStdInput,
            hStdOutput,
            hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIEX
    {
        public SIW StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PI
    {
        public IntPtr hProcess,
            hThread;
        public uint pid,
            tid;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr list,
        int count,
        uint flags,
        ref IntPtr size
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr list,
        uint flags,
        IntPtr attribute,
        IntPtr value,
        IntPtr size,
        IntPtr previousValue,
        IntPtr returnSize
    );

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        IntPtr appName,
        IntPtr cmdLine,
        IntPtr pa,
        IntPtr ta,
        bool inherit,
        uint flags,
        IntPtr env,
        string? dir,
        nint si,
        out PI pi
    );

    private static void Main(string[] args)
    {
        int mode = args.Length > 0 ? int.Parse(args[0]) : 3;
        Console.WriteLine($"mode={mode}");
        IntPtr parent;
        if (mode == 1)
        {
            parent = OpenProcess(0x0080, false, (uint)Environment.ProcessId);
        }
        else
        {
            var explorer = Process.GetProcessesByName("explorer")[0];
            Console.WriteLine($"explorer PID {explorer.Id}");
            parent = OpenProcess(0x0080, false, (uint)explorer.Id);
        }
        Console.WriteLine($"parent handle 0x{parent:X}");

        IntPtr size = IntPtr.Zero;
        bool ok = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        Console.WriteLine($"size query ok={ok} size={size.ToInt64()}");
        IntPtr list = Marshal.AllocHGlobal(size);
        ok = InitializeProcThreadAttributeList(list, 1, 0, ref size);
        Console.WriteLine($"init ok={ok}");
        if (mode != 0)
        {
            // lpValue is a POINTER to the value (here: &hParent), not the value itself.
            ok = UpdateProcThreadAttribute(
                list,
                0,
                (IntPtr)0x00020000,
                (nint)(&parent),
                (IntPtr)sizeof(IntPtr),
                IntPtr.Zero,
                IntPtr.Zero
            );
            Console.WriteLine($"update ok={ok}");
        }

        var si = new SIEX { StartupInfo = new SIW { cb = (uint)sizeof(SIEX) } };
        si.AttributeList = list;
        var cmd = Marshal.StringToHGlobalUni("cmd.exe /c exit");
        var pi = default(PI);
        uint suspended = mode == 3 ? 0x00000004u : 0u;
        Console.WriteLine(
            $"before CreateProcessW: cb={si.StartupInfo.cb}, flags=0x{0x00080000u | suspended:X}"
        );
        ok = CreateProcessW(
            IntPtr.Zero,
            cmd,
            IntPtr.Zero,
            IntPtr.Zero,
            false,
            0x00080000u | suspended,
            IntPtr.Zero,
            null,
            (nint)(&si),
            out pi
        );
        Console.WriteLine($"CreateProcessW ok={ok} err={Marshal.GetLastWin32Error()} pid={pi.pid}");
        Marshal.FreeHGlobal(cmd);
    }
}
