using System.Runtime.InteropServices;

namespace SteamShim.Loader;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal unsafe struct ProcessEntry32W
{
    public uint dwSize;
    public uint cntUsage;
    public uint th32ProcessID;
    public IntPtr th32DefaultHeapID;
    public uint th32ModuleID;
    public uint cntThreads;
    public uint th32ParentProcessID;
    public int pcPriClassBase;
    public uint dwFlags;
    public fixed char szExeFile[260];

    public string Name
    {
        get
        {
            fixed (char* p = szExeFile)
            {
                return new string(p);
            }
        }
    }
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal unsafe struct ModuleEntry32W
{
    public uint dwSize;
    public uint th32ModuleID;
    public uint th32ProcessID;
    public uint GlblcntUsage;
    public uint ProccntUsage;
    public IntPtr modBaseAddr;
    public uint modBaseSize;
    public IntPtr hModule;
    public fixed char szModule[256];
    public fixed char szExePath[260];

    public string ModuleName
    {
        get
        {
            fixed (char* p = szModule)
            {
                return new string(p);
            }
        }
    }

    public string ExePath
    {
        get
        {
            fixed (char* p = szExePath)
            {
                return new string(p);
            }
        }
    }
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct StartupInfoW
{
    public uint cb;
    public IntPtr lpReserved;
    public IntPtr lpDesktop;
    public IntPtr lpTitle;
    public uint dwX;
    public uint dwY;
    public uint dwXSize;
    public uint dwYSize;
    public uint dwXCountChars;
    public uint dwYCountChars;
    public uint dwFillAttribute;
    public uint dwFlags;
    public ushort wShowWindow;
    public ushort cbReserved2;
    public IntPtr lpReserved2;
    public IntPtr hStdInput;
    public IntPtr hStdOutput;
    public IntPtr hStdError;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ProcessInformation
{
    public IntPtr hProcess;
    public IntPtr hThread;
    public uint dwProcessId;
    public uint dwThreadId;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DebugEvent
{
    public uint dwDebugEventCode;
    public uint dwProcessId;
    public uint dwThreadId;
    public fixed byte Union[176];

    // On x64 the C compiler aligns the union (HANDLE members) to 8 bytes:
    // it starts at offset 16 instead of 12. The readers compensate for that.
    private static int UnionBase => sizeof(IntPtr) == 8 ? 4 : 0;

    public uint ReadU32(int offset)
    {
        fixed (byte* p = Union)
        {
            return *(uint*)(p + UnionBase + offset);
        }
    }

    public IntPtr ReadPtr(int offset)
    {
        fixed (byte* p = Union)
        {
            return *(IntPtr*)(p + UnionBase + offset);
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct ProcessBasicInformation
{
    public uint ExitStatus;
    public IntPtr PebBaseAddress;
    public UIntPtr AffinityMask;
    public IntPtr BasePriority;
    public UIntPtr UniqueProcessId;
    public UIntPtr InheritedFromUniqueProcessId;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Luid
{
    // Split into LowPart/HighPart ( like the C LUID ): a 'long' field would
    // drag its 8-byte alignment into the layout and grow TOKEN_PRIVILEGES to
    // 24 bytes on x64 instead of the 16 bytes advapi32 expects.
    public uint LowPart;
    public uint HighPart;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TokenPrivileges
{
    public uint PrivilegeCount;
    public Luid Luid;
    public uint Attributes;
}
