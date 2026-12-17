using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim;

public static unsafe partial class Native
{
    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(nint module, StringBuilder path, int count);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadLibraryExW(string path, nint file, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetModuleHandleExW(uint flags, nint address, out nint module);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint window, string text, string title, uint flags);

    /// <summary>
    /// Auto-closing error dialog: a blocking MessageBox on the bootstrap
    /// thread would freeze the game silently when nobody clicks OK (
    /// empirically a ten-minute hang in headless test sessions ). The
    /// timeout variant shows the same message and dismisses itself.
    /// ANSI entry point - all our diagnostics are plain English ASCII.
    /// </summary>
    [DllImport("user32.dll", EntryPoint = "MessageBoxTimeoutA", CharSet = CharSet.Ansi)]
    private static extern int MessageBoxTimeoutA(
        nint window,
        string text,
        string title,
        uint flags,
        ushort languageId,
        uint milliseconds
    );

    private static void ShowAttachError(string message, string title)
    {
        // Test harnesses ( matrix, launcher probe ) set STEAMSHIM_QUIET=1 so
        // automated runs stay invisible on the desktop; normal gameplay is
        // unaffected. The error itself is always in the debug trace.
        if (Environment.GetEnvironmentVariable("STEAMSHIM_QUIET") is "1" or "true")
        {
            return;
        }

        try
        {
            _ = MessageBoxTimeoutA(0, message, title, 0x10, 0, 30_000);
        }
        catch
        {
            // Even the error dialog must never take the process down.
        }
    }

    [DllImport("kernel32.dll")]
    private static extern void ExitProcess(uint code);

    [DllImport("shell32.dll", EntryPoint = "ShellExecuteA")]
    private static extern nint ShellExecuteNativeA(
        nint window,
        nint operation,
        nint file,
        nint parameters,
        nint directory,
        int show
    );

    [DllImport("shell32.dll", EntryPoint = "ShellExecuteW")]
    private static extern nint ShellExecuteNativeW(
        nint window,
        nint operation,
        nint file,
        nint parameters,
        nint directory,
        int show
    );

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        nint process,
        int informationClass,
        void* information,
        uint length,
        uint* returned
    );

    [DllImport("ntdll.dll")]
    private static extern int LdrLockLoaderLock(uint flags, out uint state, out nint cookie);

    [DllImport("ntdll.dll")]
    private static extern int LdrUnlockLoaderLock(uint flags, nint cookie);

    // Loader <-> module readiness handshake. The loader creates the event
    // before CreateProcess and passes its name through STEAMSHIM_READY_EVENT;
    // a cloaked module cannot be found in the loader lists for verification.
    private const uint EventModifyState = 0x0002;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint OpenEventW(uint desiredAccess, bool inheritHandle, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetEvent(nint handle);

    [DllImport("kernel32.dll")]
    private static extern nint VirtualAlloc(nint address, nuint size, uint allocation, uint protection);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualProtect(nint address, nuint size, uint protection, out uint previous);

    [DllImport("kernel32.dll")]
    private static extern nuint VirtualQuery(
        nint address,
        out MemoryBasicInformation information,
        nuint length
    );

    [DllImport("kernel32.dll")]
    private static extern bool FlushInstructionCache(nint process, nint address, nuint size);

    // Cdecl is mandatory: without it the ILC emits the stdcall-decorated
    // import _malloc@4 on x86, which the ucrt does not export (LNK2001).
    [DllImport("ucrtbase.dll", EntryPoint = "malloc", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint CrtAllocate(nuint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern nint GetModuleHandleA(string? name);

    [DllImport("kernel32.dll")]
    private static extern bool K32GetModuleInformation(
        nint process,
        nint module,
        out ModuleInformation information,
        uint length
    );
}
