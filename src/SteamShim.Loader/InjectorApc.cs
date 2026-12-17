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
        IntPtr waitFunction,
        IntPtr waitHandle,
        out string? label,
        out string? error,
        out ApcCleanup? waitCleanup
    )
    {
        label = "LoadLibraryW via QueueUserAPC";
        error = null;
        waitCleanup = null;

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

            // For a suspended startup thread the loader queues a second APC
            // behind LoadLibraryW. It blocks the thread until the loader's
            // deferred bootstrap has completed, so the game cannot reach Steam
            // init before the shim is attached.
            if (knownThreadId != 0 && waitHandle != IntPtr.Zero && waitFunction != IntPtr.Zero)
            {
                byte[] waitStub = BuildWaitApcStub(waitFunction, waitHandle, IntPtr.Zero);
                IntPtr waitMemory = Native.VirtualAllocEx(
                    hProcess,
                    IntPtr.Zero,
                    (UIntPtr)(uint)waitStub.Length,
                    Native.MEM_COMMIT | Native.MEM_RESERVE,
                    Native.PAGE_READWRITE
                );
                if (waitMemory == IntPtr.Zero)
                {
                    // The primary APC is already queued; failing the whole
                    // injection would risk a second injection attempt. The
                    // game may race the bootstrap, but the injection stands.
                    return true;
                }

                IntPtr waitData = Native.VirtualAllocEx(
                    hProcess,
                    IntPtr.Zero,
                    (UIntPtr)4096,
                    Native.MEM_COMMIT | Native.MEM_RESERVE,
                    Native.PAGE_READWRITE
                );
                if (waitData == IntPtr.Zero)
                {
                    Native.VirtualFreeEx(hProcess, waitMemory, UIntPtr.Zero, Native.MEM_RELEASE);
                    return true;
                }
                waitStub = BuildWaitApcStub(waitFunction, waitHandle, waitData);

                bool waitOk;
                UIntPtr waitWritten;
                fixed (byte* wp = waitStub)
                {
                    waitOk = Native.WriteProcessMemory(
                        hProcess,
                        waitMemory,
                        wp,
                        (UIntPtr)(uint)waitStub.Length,
                        out waitWritten
                    );
                }
                if (!waitOk || (uint)waitWritten != (uint)waitStub.Length)
                {
                    Native.VirtualFreeEx(hProcess, waitMemory, UIntPtr.Zero, Native.MEM_RELEASE);
                    Native.VirtualFreeEx(hProcess, waitData, UIntPtr.Zero, Native.MEM_RELEASE);
                    return true;
                }

                if (
                    !Native.VirtualProtectEx(
                        hProcess,
                        waitMemory,
                        (UIntPtr)(uint)waitStub.Length,
                        Native.PAGE_EXECUTE_READ,
                        out _
                    )
                )
                {
                    Native.VirtualFreeEx(hProcess, waitMemory, UIntPtr.Zero, Native.MEM_RELEASE);
                    Native.VirtualFreeEx(hProcess, waitData, UIntPtr.Zero, Native.MEM_RELEASE);
                    return true;
                }

                if (!Native.QueueUserAPC(waitMemory, hThread, IntPtr.Zero))
                {
                    // Same reasoning: do not fall through to another method.
                    Native.VirtualFreeEx(hProcess, waitMemory, UIntPtr.Zero, Native.MEM_RELEASE);
                    Native.VirtualFreeEx(hProcess, waitData, UIntPtr.Zero, Native.MEM_RELEASE);
                    return true;
                }
                waitCleanup = new ApcCleanup(waitMemory, waitData, tid, waitStub.Length);
            }

            // Success: 'remote' deliberately stays allocated (the APC reads the path later).
            return true;
        }
        finally
        {
            Native.CloseHandle(hThread);
        }
    }

    private static byte[] BuildWaitApcStub(IntPtr waitFunction, IntPtr waitHandle, IntPtr flagAddr)
    {
        var s = new MemoryStream();
        void B(params byte[] bytes) => s.Write(bytes, 0, bytes.Length);
        void U32(uint value) => B(BitConverter.GetBytes(value));
        void U64(ulong value) => B(BitConverter.GetBytes(value));
        IntPtr closeFunction = IntPtr.Zero;
        if (waitHandle != IntPtr.Zero)
        {
            IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
            if (k32 != IntPtr.Zero)
                closeFunction = Native.GetProcAddress(k32, "CloseHandle");
        }

        // Bounded wait: if the loader disappears before signaling the gate the
        // game still gets its startup thread back after 20 seconds.
        const uint GateTimeoutMs = 20000;
        if (sizeof(IntPtr) == 8)
        {
            B(0x48, 0xB9);
            U64((ulong)waitHandle.ToInt64()); // mov rcx, gate handle
            B(0xBA);
            U32(GateTimeoutMs); // mov edx, timeout
            B(0x48, 0xB8);
            U64((ulong)waitFunction.ToInt64()); // mov rax, WaitForSingleObject
            B(0x48, 0x83, 0xEC, 0x28); // sub rsp, 0x28 (shadow space + alignment)
            B(0xFF, 0xD0); // call rax
            B(0x48, 0x83, 0xC4, 0x28); // add rsp, 0x28
            if (closeFunction != IntPtr.Zero)
            {
                // Close the target's duplicated gate handle after the wait, so
                // the handle does not leak into the game process lifetime.
                B(0x48, 0xB9);
                U64((ulong)waitHandle.ToInt64()); // mov rcx, gate handle
                B(0x48, 0xB8);
                U64((ulong)closeFunction.ToInt64()); // mov rax, CloseHandle
                B(0x48, 0x83, 0xEC, 0x28);
                B(0xFF, 0xD0);
                B(0x48, 0x83, 0xC4, 0x28);
            }
            B(0x48, 0xB8);
            U64((ulong)flagAddr.ToInt64()); // mov rax, completion flag
            B(0xC6, 0x00, 0x01); // mov byte ptr [rax], 1
            B(0xC3); // ret
        }
        else
        {
            B(0x68);
            U32(GateTimeoutMs); // push timeout
            B(0x68);
            U32(unchecked((uint)waitHandle.ToInt32())); // push gate handle
            B(0xB8);
            U32(unchecked((uint)waitFunction.ToInt32())); // mov eax, WaitForSingleObject
            B(0xFF, 0xD0); // call eax (stdcall pops both arguments)
            if (closeFunction != IntPtr.Zero)
            {
                B(0x68);
                U32(unchecked((uint)waitHandle.ToInt32())); // push gate handle
                B(0xB8);
                U32(unchecked((uint)closeFunction.ToInt32())); // mov eax, CloseHandle
                B(0xFF, 0xD0); // call eax (stdcall pops the argument)
            }
            B(0xB8);
            U32(unchecked((uint)flagAddr.ToInt32())); // mov eax, completion flag
            B(0xC6, 0x00, 0x01); // mov byte ptr [eax], 1
            B(0xC2, 0x04, 0x00); // ret 4 (pop the APC parameter)
        }
        return s.ToArray();
    }

    internal static bool TryCompleteApcWaitCleanup(
        IntPtr hProcess,
        ApcCleanup cleanup,
        Logger log,
        int timeoutMs
    )
    {
        byte done = 0;
        for (int waited = 0; waited < timeoutMs; waited += 20)
        {
            if (Native.ReadProcessMemory(hProcess, cleanup.DataMem, &done, 1, out _) && done != 0)
            {
                break;
            }
            Thread.Sleep(20);
        }
        if (done == 0)
        {
            log.Detail("APC wait stub did not report completion - wait stub retained.");
            return false;
        }

        if (!IsThreadOutsideStub(cleanup.ThreadId, cleanup.StubMem, cleanup.StubSize))
        {
            log.Detail("APC wait stub thread is still inside the stub - wait stub retained.");
            return false;
        }
        Native.VirtualFreeEx(hProcess, cleanup.StubMem, UIntPtr.Zero, Native.MEM_RELEASE);
        Native.VirtualFreeEx(hProcess, cleanup.DataMem, UIntPtr.Zero, Native.MEM_RELEASE);
        log.Detail("APC wait stub and completion flag were released after execution.");
        return true;
    }
}
