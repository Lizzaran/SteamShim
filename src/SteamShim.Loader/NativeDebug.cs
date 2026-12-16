using System.Runtime.InteropServices;

namespace SteamShim.Loader;

internal static unsafe partial class Native
{
    // Toolhelp
    public const uint TH32CS_SNAPPROCESS = 0x00000002;
    public const uint TH32CS_SNAPMODULE = 0x00000008;
    public const uint TH32CS_SNAPMODULE32 = 0x00000010;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern unsafe bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern unsafe bool Process32NextW(IntPtr snapshot, ref ProcessEntry32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern unsafe bool Module32FirstW(IntPtr snapshot, ref ModuleEntry32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern unsafe bool Module32NextW(IntPtr snapshot, ref ModuleEntry32W entry);

    // Debugging
    public const uint EXCEPTION_DEBUG_EVENT = 1;
    public const uint CREATE_THREAD_DEBUG_EVENT = 2;
    public const uint CREATE_PROCESS_DEBUG_EVENT = 3;
    public const uint EXIT_THREAD_DEBUG_EVENT = 4;
    public const uint EXIT_PROCESS_DEBUG_EVENT = 5;
    public const uint LOAD_DLL_DEBUG_EVENT = 6;
    public const uint UNLOAD_DLL_DEBUG_EVENT = 7;
    public const uint OUTPUT_DEBUG_STRING_DEBUG_EVENT = 8;
    public const uint RIP_DEBUG_EVENT = 9;

    public const uint DBG_CONTINUE = 0x00010002;
    public const uint DBG_EXCEPTION_NOT_HANDLED = 0x80010001;
    public const uint STATUS_BREAKPOINT = 0x80000003;
    public const uint STATUS_SINGLE_STEP = 0x80000004;
    public const uint WAIT_TIMEOUT = 0x00000102;
    public const int ProcessWow64Information = 26;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern unsafe bool WaitForDebugEvent(out DebugEvent debugEvent, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ContinueDebugEvent(uint processId, uint threadId, uint continueStatus);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DebugActiveProcessStop(uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DebugSetProcessKillOnExit(int killOnExit);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool IsWow64Process(IntPtr hProcess, out bool isWow64);

    [DllImport("ntdll.dll")]
    public static extern unsafe int NtQueryInformationProcess(
        IntPtr hProcess,
        int processInformationClass,
        void* info,
        int infoLength,
        out int returnLength
    );

    // Privileges (SeDebugPrivilege, best effort)
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint SE_PRIVILEGE_ENABLED = 0x0002;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string privilegeName, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        bool disableAllPrivileges,
        ref TokenPrivileges newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength
    );

    public static void TryEnableDebugPrivilege(Logger? log)
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY | TOKEN_ADJUST_PRIVILEGES, out IntPtr tok))
            {
                return;
            }
            try
            {
                if (!LookupPrivilegeValueW(null, "SeDebugPrivilege", out Luid luid))
                {
                    return;
                }
                var tp = new TokenPrivileges
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SE_PRIVILEGE_ENABLED,
                };
                // The return value says whether the call itself worked ( ERROR_NOT_ALL_ASSIGNED
                // lands in LastWin32Error when the privilege is not held ) - both are checked.
                bool adjusted = AdjustTokenPrivileges(
                    tok,
                    false,
                    ref tp,
                    (uint)sizeof(TokenPrivileges),
                    IntPtr.Zero,
                    IntPtr.Zero
                );
                if (adjusted && Marshal.GetLastWin32Error() == 0)
                {
                    log?.Detail("SeDebugPrivilege enabled (process is running with admin rights).");
                }
                else
                {
                    log?.Detail(
                        "SeDebugPrivilege could not be assigned (no admin rights?) - continuing without it."
                    );
                }
            }
            finally
            {
                CloseHandle(tok);
            }
        }
        catch
        {
            // Best effort - just keep going without admin rights.
        }
    }
}
