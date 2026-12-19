namespace SteamShim.Loader;

internal static unsafe partial class Injector
{
    // Definitive DLL-load failure: LoadLibraryW ran in the target and returned
    // NULL. No other injection technique can change that verdict (the file is a
    // bad image / wrong bitness / has a missing dependency), so the auto chain
    // must stop instead of falling through to apc/hijack - those only report
    // 'queued' as success and would turn this into a false positive.
    // The Bad Image hard-error dialog that Windows shows for such a file is
    // suppressed by the injection pass ( Injector.SuppressTargetHardErrors )
    // before the first attempt and restored once the load finished.
    internal const string LoadLibraryFailedError =
        "LoadLibraryW returned NULL in the target - usually a DLL bitness mismatch (x86/x64) "
        + "or missing DLL dependencies (e.g. the VC++ runtime).";

    // Flags for the target's process-wide error mode. The modal 'Bad Image'
    // hard-error dialog that Windows shows for an unloadable DLL would block
    // the remote LoadLibraryW thread - and with it every later attempt plus the
    // target's own threads - until someone clicks it.
    internal const uint SemFailCriticalErrors = 0x0001;
    internal const uint SemNoOpenFileErrorBox = 0x8000;
    internal const uint QuietErrorMode = SemFailCriticalErrors | SemNoOpenFileErrorBox;

    private const uint ErrorModeRemoteThreadTimeoutMs = 2000;
    private const int DefaultLoadLibraryThreadTimeoutMs = 20000;

    // Test-only override ( inert without the explicit loader test mode ): lets
    // the E2E suite exercise the loadlib/nt timeout fallbacks in a short time.
    // Production and test defaults are the historic 20 s.
    private static uint LoadLibraryThreadTimeoutMs() =>
        (uint)
            LoaderTestHooks.GetInt(
                "STEAMSHIM_LOADER_TEST_LOADLIB_TIMEOUT_MS",
                DefaultLoadLibraryThreadTimeoutMs,
                minimum: 100,
                maximum: DefaultLoadLibraryThreadTimeoutMs
            );

    /// <summary>
    /// Result of suppressing the target's hard-error mode. <see cref="PreviousMode"/>
    /// is the value SetErrorMode returned in the target ( the process-wide mode
    /// before the loader changed it ) and is restored once the injection
    /// attempts - including deferred loads - are finished. <see cref="None"/> is
    /// returned when the mode could not be captured/set; the target then keeps
    /// its own mode ( best effort, as before ).
    /// </summary>
    internal readonly record struct TargetErrorMode(bool Suppressed, uint PreviousMode)
    {
        public static readonly TargetErrorMode None = new(false, 0);
    }

    // Runs SetErrorMode( <value> ) on a short-lived remote thread in the target
    // and returns the value SetErrorMode returned there ( the PREVIOUS mode ).
    // The thread exit code carries the full 32-bit error mode, so a preceding
    // mode of 0 is distinguishable from "the thread never completed". A
    // timed-out thread may still run later; in that case no previous mode is
    // known and the caller must not guess one.
    private static bool TrySetTargetErrorMode(IntPtr hProcess, uint value, out uint previousMode, Logger? log)
    {
        previousMode = 0;
        if (hProcess == IntPtr.Zero)
        {
            return false;
        }
        IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
        IntPtr setErrorMode = k32 == IntPtr.Zero ? IntPtr.Zero : Native.GetProcAddress(k32, "SetErrorMode");
        if (setErrorMode == IntPtr.Zero)
        {
            log?.Detail("SetErrorMode: GetProcAddress(kernel32, SetErrorMode) failed.");
            return false;
        }
        IntPtr hThread = Native.CreateRemoteThread(
            hProcess,
            IntPtr.Zero,
            UIntPtr.Zero,
            setErrorMode,
            (IntPtr)value,
            0,
            out _
        );
        if (hThread == IntPtr.Zero)
        {
            log?.Detail(
                $"SetErrorMode: CreateRemoteThread failed ({Describe(Err(), "CreateRemoteThread")})."
            );
            return false;
        }
        try
        {
            if (Native.WaitForSingleObject(hThread, ErrorModeRemoteThreadTimeoutMs) != 0)
            {
                log?.Detail(
                    $"SetErrorMode: the remote thread did not finish within "
                        + $"{ErrorModeRemoteThreadTimeoutMs} ms - the previous mode is unknown."
                );
                return false;
            }
            if (!Native.GetExitCodeThread(hThread, out previousMode))
            {
                log?.Detail(
                    $"SetErrorMode: GetExitCodeThread failed ({Describe(Err(), "GetExitCodeThread")})."
                );
                return false;
            }
            return true;
        }
        finally
        {
            Native.CloseHandle(hThread);
        }
    }

    /// <summary>
    /// Suppresses the target's 'Bad Image' hard-error dialog before the first
    /// injection attempt and captures the target's previous process-wide error
    /// mode. Call exactly once per target injection pass and pass the result to
    /// <see cref="RestoreTargetErrorMode"/> after the load has actually
    /// completed - for asynchronous methods that is not necessarily when the
    /// injection call returns.
    /// </summary>
    internal static TargetErrorMode SuppressTargetHardErrors(IntPtr hProcess, Logger log)
    {
        if (!TrySetTargetErrorMode(hProcess, QuietErrorMode, out uint previousMode, log))
        {
            log.Detail(
                "SetErrorMode: the target's hard-error mode could not be suppressed and captured - "
                    + "continuing without changing (or restoring) it."
            );
            return TargetErrorMode.None;
        }
        log.Detail(
            $"SetErrorMode: target hard-error mode set to 0x{QuietErrorMode:X} "
                + $"(previous mode 0x{previousMode:X}, captured for restore)."
        );
        return new TargetErrorMode(true, previousMode);
    }

    /// <summary>
    /// Restores the target's previously captured process-wide error mode. No-op
    /// when nothing was suppressed. The restore itself is a remote thread calling
    /// SetErrorMode( previousMode ); a failure is logged ( the target may already
    /// be gone ) and never throws.
    /// </summary>
    internal static bool RestoreTargetErrorMode(IntPtr hProcess, TargetErrorMode state, Logger log)
    {
        if (!state.Suppressed)
        {
            return true;
        }
        if (!TrySetTargetErrorMode(hProcess, state.PreviousMode, out _, log))
        {
            log.Warn(
                $"SetErrorMode: the previous target error mode (0x{state.PreviousMode:X}) could not be "
                    + "restored - the target keeps the suppressed hard-error mode."
            );
            return false;
        }
        log.Detail($"SetErrorMode: target hard-error mode restored to 0x{state.PreviousMode:X}.");
        return true;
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
        uint timeoutMs = LoadLibraryThreadTimeoutMs();
        uint wait = Native.WaitForSingleObject(hThread, timeoutMs);
        IntPtr hmod = IntPtr.Zero;
        if (wait == 0)
        {
            Native.GetExitCodeThread(hThread, out uint exitCode);
            hmod = new IntPtr(exitCode);
        }
        Native.CloseHandle(hThread);
        if (wait != 0)
        {
            error =
                $"Injection thread did not finish ({timeoutMs} ms timeout) - the target may be blocked right now.";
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
