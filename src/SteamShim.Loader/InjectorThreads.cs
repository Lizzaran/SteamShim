namespace SteamShim.Loader;

internal static unsafe partial class Injector
{
    // Definitive DLL-load failure: LoadLibraryW ran in the target and returned
    // NULL. No other injection technique can change that verdict (the file is a
    // bad image / wrong bitness / has a missing dependency), so the auto chain
    // must stop instead of falling through to apc/hijack - those only report
    // 'queued' as success and would turn this into a false positive.
    // The Bad Image hard-error dialog that Windows shows for such a file is
    // suppressed by QuietTargetHardErrors before the first attempt.
    internal const string LoadLibraryFailedError =
        "LoadLibraryW returned NULL in the target - usually a DLL bitness mismatch (x86/x64) "
        + "or missing DLL dependencies (e.g. the VC++ runtime).";

    /// <summary>
    /// Suppresses the target's 'Bad Image' hard-error dialog before we inject:
    /// that system dialog is modal and blocks the calling (remote LoadLibraryW)
    /// thread - and with it every later attempt plus the target's own threads -
    /// until someone clicks it. SetErrorMode( SEM_FAILCRITICALERRORS |
    /// SEM_NOOPENFILEERRORBOX ) is called through a short-lived remote thread.
    /// Best effort: if the target does not allow a remote thread, it keeps its
    /// dialogs. The mode deliberately stays on for the process lifetime - the
    /// load may still be pending on an APC/hijack thread after we return.
    /// </summary>
    internal static void QuietTargetHardErrors(IntPtr hProcess)
    {
        IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
        IntPtr setErrorMode = k32 == IntPtr.Zero ? IntPtr.Zero : Native.GetProcAddress(k32, "SetErrorMode");
        if (setErrorMode == IntPtr.Zero)
        {
            return;
        }
        IntPtr hThread = Native.CreateRemoteThread(
            hProcess,
            IntPtr.Zero,
            UIntPtr.Zero,
            setErrorMode,
            (IntPtr)0x8001,
            0,
            out _
        );
        if (hThread == IntPtr.Zero)
        {
            return;
        }
        try
        {
            Native.WaitForSingleObject(hThread, 2000);
        }
        finally
        {
            Native.CloseHandle(hThread);
        }
    }

    // loadlib: classic injection via CreateRemoteThread + LoadLibraryW.
    private static bool TryLoadLib(
        IntPtr hProcess,
        int pid,
        string dllFile,
        IntPtr loadLibraryW,
        IntPtr remote,
        out IntPtr moduleBase,
        out string? label,
        out string? error
    )
    {
        moduleBase = IntPtr.Zero;
        label = "LoadLibraryW via CreateRemoteThread";
        error = null;

        IntPtr hThread = Native.CreateRemoteThread(
            hProcess,
            IntPtr.Zero,
            UIntPtr.Zero,
            loadLibraryW,
            remote,
            0,
            out _
        );
        if (hThread == IntPtr.Zero)
        {
            error = Describe(Err(), "CreateRemoteThread (target protected or insufficient rights)");
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        return FinishLoadLibraryThread(hProcess, pid, dllFile, hThread, remote, out moduleBase, out error);
    }

    // nt: NtCreateThreadEx instead of CreateRemoteThread - also works when the
    // latter is hooked/blocked by the target.
    private static bool TryNtThread(
        IntPtr hProcess,
        int pid,
        string dllFile,
        IntPtr loadLibraryW,
        IntPtr remote,
        out IntPtr moduleBase,
        out string? label,
        out string? error
    )
    {
        moduleBase = IntPtr.Zero;
        label = "LoadLibraryW via NtCreateThreadEx";
        error = null;

        int st = Native.NtCreateThreadEx(
            out IntPtr hThread,
            Native.THREAD_ALL_ACCESS,
            IntPtr.Zero,
            hProcess,
            loadLibraryW,
            remote,
            0,
            UIntPtr.Zero,
            UIntPtr.Zero,
            UIntPtr.Zero,
            IntPtr.Zero
        );
        if (st != 0)
        {
            error = $"NtCreateThreadEx failed (NTSTATUS 0x{st:X8}).";
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        return FinishLoadLibraryThread(hProcess, pid, dllFile, hThread, remote, out moduleBase, out error);
    }

    /// <summary>
    /// Shared completion step for loadlib/nt: waits for the remote LoadLibraryW
    /// thread (20 s), reads the returned module base, closes the thread handle and
    /// frees the remote path block. On timeout the memory is deliberately NOT
    /// freed - the thread may still be about to read it.
    /// The thread exit code carries only 32 bits - the FULL module base is
    /// read from the target's module list ( falling back to the truncated
    /// value if the list does not show the module yet ).
    /// </summary>
    private static bool FinishLoadLibraryThread(
        IntPtr hProcess,
        int pid,
        string dllFile,
        IntPtr hThread,
        IntPtr remote,
        out IntPtr moduleBase,
        out string? error
    )
    {
        moduleBase = IntPtr.Zero;
        uint wait = Native.WaitForSingleObject(hThread, 20000);
        IntPtr hmod = IntPtr.Zero;
        if (wait == 0)
        {
            Native.GetExitCodeThread(hThread, out uint exitCode);
            hmod = new IntPtr(exitCode);
        }
        Native.CloseHandle(hThread);
        if (wait != 0)
        {
            error = "Injection thread did not finish (20 s timeout) - the target may be blocked right now.";
            return false;
        }

        Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
        // Full HMODULE: LoadLibraryW returned a 64-bit base, the thread exit
        // code truncated it to 32 bits - the module list has the true value.
        // A successful load whose base has a zero LOW dword ( e.g. a 64-KB
        // aligned module at 0x7FF6_00000000 ) reads as hmod == 0 here: ask the
        // module list BEFORE treating the exit code as failure, and only
        // accept it when the listed base's low dword matches the observed
        // exit code ( a pre-existing same-named module with a different base
        // must not turn a real failure into a success ).
        IntPtr full = IntPtr.Zero;
        bool listed = pid > 0 && ProcessList.TryGetModuleBase(pid, dllFile, out full) && full != IntPtr.Zero;
        if (listed && ((uint)full.ToInt64()) == (uint)hmod.ToInt64())
        {
            moduleBase = full;
            error = null;
            return true;
        }
        if (hmod == IntPtr.Zero)
        {
            error = LoadLibraryFailedError;
            return false;
        }
        moduleBase = hmod;
        error = null;
        return true;
    }
}
