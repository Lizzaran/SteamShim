using System.Runtime.CompilerServices;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetModuleHandleExW(uint flags, nint address, out nint module);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint window, string text, string title, uint flags);

    [DllImport("user32.dll")]
    private static extern byte EnumWindows(
        delegate* unmanaged[Stdcall]<nint, nint, byte> callback,
        nint parameter
    );

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern byte ShowWindowAsync(nint window, int command);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static byte HideCurrentProcessWindow(nint window, nint parameter)
    {
        _ = parameter;
        if (
            GetWindowThreadProcessId(window, out var processId) != 0
            && processId == (uint)Environment.ProcessId
        )
        {
            _ = ShowWindowAsync(window, 0);
        }
        return 1;
    }

    private static void HideCurrentProcessWindows()
    {
        _ = EnumWindows(&HideCurrentProcessWindow, 0);
    }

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
    private static extern nint RtlGetCurrentPeb();

    [DllImport("ntdll.dll")]
    private static extern byte RtlIsCriticalSectionLockedByThread(nint criticalSection);

    // PEB.LoaderLock is an RTL_CRITICAL_SECTION* at a stable PEB offset
    // ( 0xA0 on x86, 0x110 on x64; the PEB prefix has not moved since
    // Windows 5.2/4.0 ). RtlIsCriticalSectionLockedByThread then answers
    // whether THIS thread owns the Windows loader lock. The attach/scan
    // paths use it to decide whether blocking for another thread's work is
    // safe: a thread that already owns the loader lock must never wait for
    // a thread that may need that same lock.
    //
    // the probe is fail-safe. Both ntdll exports are resolved once;
    // a missing export, a null or unreadable PEB / loader-lock pointer, or
    // any native failure means "unknown", which is treated as "held". Only a
    // validated probe that positively reports "not owned" returns false. A
    // wrong PEB offset therefore never reaches the ntdll call, and a Windows
    // build without the exports makes every consumer choose its non-blocking
    // path instead of silently re-enabling the ABBA deadlock class.
    private const int LoaderLockPebOffset32 = 0xA0;
    private const int LoaderLockPebOffset64 = 0x110;
    private const int LoaderLockStructureBytes32 = 0x18; // sizeof( RTL_CRITICAL_SECTION ) on x86
    private const int LoaderLockStructureBytes64 = 0x28; // sizeof( RTL_CRITICAL_SECTION ) on x64

    private static int loaderLockProbeAvailability; // 0 = unresolved, 1 = available, 2 = unavailable

    // Test seam: replaces the raw probe. true/false are validated answers;
    // null simulates detection failure ( missing export, unreadable pointer,
    // native error ) and must be handled exactly like a real failure.
    // Production never sets it.
    internal static Func<bool?>? LoaderLockDetectionTestHook { get; set; }

    private static bool LoaderLockProbeAvailable()
    {
        var availability = Volatile.Read(ref loaderLockProbeAvailability);
        if (availability != 0)
        {
            return availability == 1;
        }

        var available = false;
        try
        {
            // ntdll is mapped for the process lifetime. GetModuleHandleW and
            // GetProcAddress are recursive for a thread that already owns the
            // loader lock ( the DllMain-time Wrap path ).
            var ntdll = GetModuleHandleW("ntdll.dll");
            available =
                ntdll != 0
                && NativeLibrary.TryGetExport(ntdll, "RtlGetCurrentPeb", out var getPeb)
                && getPeb != 0
                && NativeLibrary.TryGetExport(ntdll, "RtlIsCriticalSectionLockedByThread", out var isLocked)
                && isLocked != 0;
        }
        catch
        {
            available = false;
        }

        var newAvailability = available ? 1 : 2;
        var previous = Interlocked.CompareExchange(ref loaderLockProbeAvailability, newAvailability, 0);
        return (previous == 0 ? newAvailability : previous) == 1;
    }

    /// <summary>
    /// Returns true when this thread owns the Windows loader lock. Detection
    /// failures are treated as "held" ( fail-safe ), so callers never take a
    /// blocking path on a thread whose loader-lock state is unknown.
    /// </summary>
    internal static bool IsLoaderLockHeldByCurrentThread()
    {
        bool? detected;
        if (LoaderLockDetectionTestHook is { } hook)
        {
            try
            {
                detected = hook();
            }
            catch
            {
                detected = null;
            }
        }
        else
        {
            detected = DetectLoaderLockHeldByCurrentThread();
        }

        return detected ?? true;
    }

    private static bool? DetectLoaderLockHeldByCurrentThread()
    {
        try
        {
            if (!LoaderLockProbeAvailable())
            {
                return null;
            }

            var peb = RtlGetCurrentPeb();
            if (peb == 0)
            {
                return null;
            }

            var offset = sizeof(nint) == 8 ? LoaderLockPebOffset64 : LoaderLockPebOffset32;
            if (!IsReadableRange(peb, (nuint)(offset + sizeof(nint))))
            {
                return null;
            }

            var loaderLock = *(nint*)(peb + offset);
            var structureBytes = sizeof(nint) == 8 ? LoaderLockStructureBytes64 : LoaderLockStructureBytes32;
            if (loaderLock == 0 || !IsReadableRange(loaderLock, (nuint)structureBytes))
            {
                return null;
            }

            return RtlIsCriticalSectionLockedByThread(loaderLock) != 0;
        }
        catch
        {
            return null;
        }
    }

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
