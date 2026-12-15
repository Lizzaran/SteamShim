using System.Runtime.InteropServices;

namespace SteamShim.Loader;

internal static unsafe partial class Native
{
    // Threads
    public const uint TH32CS_SNAPTHREAD = 0x00000004;
    public const uint THREAD_GET_CONTEXT = 0x0008;
    public const uint THREAD_SET_CONTEXT = 0x0010;
    public const uint THREAD_SUSPEND_RESUME = 0x0002;
    public const uint QUEUE_USER_APC_FLAGS_SPECIAL_USER_APC = 1;
    public const uint THREAD_ALL_ACCESS = 0x1FFFFF;

    // CONTEXT (size and offsets depend on bitness)
    public const int CONTEXT_X64_SIZE = 0x4D0;
    public const int CONTEXT_X86_SIZE = 0x2CC;
    public const uint CONTEXT_X64_CONTROL_INTEGER = 0x100003;
    public const uint CONTEXT_X86_CONTROL_INTEGER = 0x10003;
    private const int OFF_X64_FLAGS = 0x30;
    private const int OFF_X64_RIP = 0xF8;
    private const int OFF_X64_RSP = 0x98;
    private const int OFF_X64_RCX = 0x80;
    private const int OFF_X86_FLAGS = 0x00;
    private const int OFF_X86_EIP = 0xB8;
    private const int OFF_X86_ESP = 0xC4;
    private const int OFF_X86_ECX = 0xAC;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenThread(uint access, bool inherit, uint tid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint SuspendThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetThreadContext(IntPtr thread, IntPtr context);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetThreadContext(IntPtr thread, IntPtr context);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool QueueUserAPC(IntPtr apcFunc, IntPtr thread, IntPtr data);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool QueueUserAPC2(IntPtr apcRoutine, IntPtr thread, IntPtr argument, uint flags);

    [DllImport("ntdll.dll")]
    public static extern int NtCreateThreadEx(
        out IntPtr threadHandle,
        uint desiredAccess,
        IntPtr objectAttributes,
        IntPtr processHandle,
        IntPtr startAddress,
        IntPtr parameter,
        uint createFlags,
        UIntPtr zeroBits,
        UIntPtr stackSize,
        UIntPtr maximumStackSize,
        IntPtr attributeList
    );

    [StructLayout(LayoutKind.Sequential)]
    public struct ThreadEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ThreadID;
        public uint th32OwnerProcessID;
        public int tpBasePri;
        public int tpDeltaPri;
        public uint dwFlags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool Thread32First(IntPtr snapshot, ref ThreadEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool Thread32Next(IntPtr snapshot, ref ThreadEntry32 entry);

    /// <summary>First thread ID of the process (0 if not found).</summary>
    public static uint FindAnyThreadId(int pid)
    {
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
        {
            return 0;
        }
        try
        {
            var e = new ThreadEntry32 { dwSize = (uint)sizeof(ThreadEntry32) };
            if (!Thread32First(snap, ref e))
            {
                return 0;
            }
            do
            {
                if (e.th32OwnerProcessID == (uint)pid)
                {
                    return e.th32ThreadID;
                }
            } while (Thread32Next(snap, ref e));
            return 0;
        }
        finally
        {
            CloseHandle(snap);
        }
    }

    public static int ContextSize => sizeof(IntPtr) == 8 ? CONTEXT_X64_SIZE : CONTEXT_X86_SIZE;

    /// <summary>Allocate a 16-byte-aligned CONTEXT buffer (x64 requires alignment).</summary>
    public static IntPtr AllocContext(out IntPtr raw)
    {
        raw = Marshal.AllocHGlobal(ContextSize + 16);
        return new IntPtr((raw.ToInt64() + 15) & ~15);
    }

    public static void InitContext(IntPtr ctx)
    {
        if (sizeof(IntPtr) == 8)
        {
            WriteU32(ctx, OFF_X64_FLAGS, CONTEXT_X64_CONTROL_INTEGER);
        }
        else
        {
            WriteU32(ctx, OFF_X86_FLAGS, CONTEXT_X86_CONTROL_INTEGER);
        }
    }

    public static IntPtr GetIp(IntPtr ctx) =>
        sizeof(IntPtr) == 8
            ? new IntPtr((long)ReadU64(ctx, OFF_X64_RIP))
            : new IntPtr((int)ReadU32(ctx, OFF_X86_EIP));

    public static void SetIp(IntPtr ctx, IntPtr v)
    {
        if (sizeof(IntPtr) == 8)
        {
            WriteU64(ctx, OFF_X64_RIP, (ulong)v.ToInt64());
        }
        else
        {
            WriteU32(ctx, OFF_X86_EIP, unchecked((uint)v.ToInt32()));
        }
    }

    public static IntPtr GetSp(IntPtr ctx) =>
        sizeof(IntPtr) == 8
            ? new IntPtr((long)ReadU64(ctx, OFF_X64_RSP))
            : new IntPtr((int)ReadU32(ctx, OFF_X86_ESP));

    public static void SetSp(IntPtr ctx, IntPtr v)
    {
        if (sizeof(IntPtr) == 8)
        {
            WriteU64(ctx, OFF_X64_RSP, (ulong)v.ToInt64());
        }
        else
        {
            WriteU32(ctx, OFF_X86_ESP, unchecked((uint)v.ToInt32()));
        }
    }

    public static void SetArgReg(IntPtr ctx, IntPtr v)
    {
        // x64: RCX (first parameter); x86: the parameter sits on the stack (see hijack stub).
        if (sizeof(IntPtr) == 8)
        {
            WriteU64(ctx, OFF_X64_RCX, (ulong)v.ToInt64());
        }
    }

    public static uint ReadU32(IntPtr b, int off) => *(uint*)((byte*)b + off);

    public static ulong ReadU64(IntPtr b, int off) => *(ulong*)((byte*)b + off);

    public static void WriteU32(IntPtr b, int off, uint v) => *(uint*)((byte*)b + off) = v;

    public static void WriteU64(IntPtr b, int off, ulong v) => *(ulong*)((byte*)b + off) = v;
}
