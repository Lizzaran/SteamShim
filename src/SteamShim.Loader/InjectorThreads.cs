namespace SteamShim.Loader;

internal static unsafe partial class Injector
{
    // loadlib: classic injection via CreateRemoteThread + LoadLibraryW.
    private static bool TryLoadLib(
        IntPtr hProcess,
        IntPtr loadLibraryW,
        IntPtr remote,
        out uint moduleBase,
        out string? label,
        out string? error
    )
    {
        moduleBase = 0;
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

        return FinishLoadLibraryThread(hProcess, hThread, remote, out moduleBase, out error);
    }

    // nt: NtCreateThreadEx instead of CreateRemoteThread - also works when the
    // latter is hooked/blocked by the target.
    private static bool TryNtThread(
        IntPtr hProcess,
        IntPtr loadLibraryW,
        IntPtr remote,
        out uint moduleBase,
        out string? label,
        out string? error
    )
    {
        moduleBase = 0;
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

        return FinishLoadLibraryThread(hProcess, hThread, remote, out moduleBase, out error);
    }

    /// <summary>
    /// Shared completion step for loadlib/nt: waits for the remote LoadLibraryW
    /// thread (20 s), reads the returned module base, closes the thread handle and
    /// frees the remote path block. On timeout the memory is deliberately NOT
    /// freed - the thread may still be about to read it.
    /// </summary>
    private static bool FinishLoadLibraryThread(
        IntPtr hProcess,
        IntPtr hThread,
        IntPtr remote,
        out uint moduleBase,
        out string? error
    )
    {
        moduleBase = 0;
        uint wait = Native.WaitForSingleObject(hThread, 20000);
        uint hmod = 0;
        if (wait == 0)
        {
            Native.GetExitCodeThread(hThread, out hmod);
        }
        Native.CloseHandle(hThread);
        if (wait != 0)
        {
            error = "Injection thread did not finish (20 s timeout) - the target may be blocked right now.";
            return false;
        }

        Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
        if (hmod == 0)
        {
            error =
                "LoadLibraryW returned NULL in the target - usually a DLL bitness mismatch (x86/x64) "
                + "or missing DLL dependencies (e.g. the VC++ runtime).";
            return false;
        }
        moduleBase = hmod;
        error = null;
        return true;
    }
}
