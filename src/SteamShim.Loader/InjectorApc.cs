namespace SteamShim.Loader;

internal static unsafe partial class Injector
{
    // apc: queue LoadLibraryW as an APC into a target thread (QueueUserAPC2 with
    // special-user-APC, otherwise classic QueueUserAPC). On a not-yet-started
    // startup thread the APC runs before the first instruction.
    private static bool TryApc(
        IntPtr hProcess,
        int pid,
        uint knownThreadId,
        IntPtr loadLibraryW,
        IntPtr remote,
        out string? label,
        out string? error
    )
    {
        label = "LoadLibraryW via QueueUserAPC";
        error = null;

        uint tid = knownThreadId != 0 ? knownThreadId : Native.FindAnyThreadId(pid);
        if (tid == 0)
        {
            error = "No thread found in the target.";
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        IntPtr hThread = Native.OpenThread(Native.THREAD_SET_CONTEXT, false, tid);
        if (hThread == IntPtr.Zero)
        {
            error = Describe(Err(), $"OpenThread (TID {tid})");
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        try
        {
            bool queued;
            if (knownThreadId != 0)
            {
                // Not-yet-started (suspended) startup thread: the classic APC is
                // delivered before the thread code starts running.
                label = "LoadLibraryW via QueueUserAPC";
                queued = Native.QueueUserAPC(loadLibraryW, hThread, remote);
            }
            else
            {
                // Running process: prefer the special user APC (interrupts the thread),
                // otherwise the classic APC (only on alertable waits - unreliable).
                label = "LoadLibraryW via QueueUserAPC2 (special user APC)";
                try
                {
                    queued = Native.QueueUserAPC2(
                        loadLibraryW,
                        hThread,
                        remote,
                        Native.QUEUE_USER_APC_FLAGS_SPECIAL_USER_APC
                    );
                }
                catch (EntryPointNotFoundException)
                {
                    // Win7 fallback: the classic APC on a running thread only runs at
                    // the next alertable wait - enqueueing succeeded, executing did
                    // not ( yet ). The label marks the result as unconfirmed.
                    label =
                        "LoadLibraryW via classic QueueUserAPC (only queued, runs at the next alertable wait)";
                    queued = Native.QueueUserAPC(loadLibraryW, hThread, remote);
                }
            }

            if (!queued)
            {
                error = Describe(Err(), "QueueUserAPC");
                Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
                return false;
            }

            // Success: 'remote' deliberately stays allocated (the APC reads the path later).
            return true;
        }
        finally
        {
            Native.CloseHandle(hThread);
        }
    }
}
