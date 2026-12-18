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
        TargetErrorMode targetErrorMode,
        Logger log,
        out string? label,
        out string? error,
        out ApcCleanup? waitCleanup,
        out bool targetRestoresErrorMode
    )
    {
        label = "LoadLibraryW via QueueUserAPC";
        error = null;
        waitCleanup = null;
        targetRestoresErrorMode = false;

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
            // Running-thread APC: queue ONE small in-target stub that calls
            // LoadLibraryW and immediately restores the process-wide error mode
            // - regardless of whether the load succeeded. That keeps the
            // suppression in place until the asynchronous load has actually
            // returned ( a premature loader-side restore could let a late
            // 'Bad Image' dialog block the target ), and it restores the mode
            // even when the load fails or the loader never gets a confirmation
            // ( or exits first ). The stub also writes a completion flag so its
            // memory can be released after execution.
            if (knownThreadId == 0 && targetErrorMode.Suppressed)
            {
                if (
                    TryBuildLoadAndRestoreApcStub(
                        hProcess,
                        loadLibraryW,
                        targetErrorMode.PreviousMode,
                        out IntPtr stubMem,
                        out IntPtr stubData,
                        out int stubSize,
                        out string? stubError
                    )
                )
                {
                    label = "LoadLibraryW via QueueUserAPC2 (special user APC)";
                    bool stubQueued;
                    try
                    {
                        stubQueued = Native.QueueUserAPC2(
                            stubMem,
                            hThread,
                            remote,
                            Native.QUEUE_USER_APC_FLAGS_SPECIAL_USER_APC
                        );
                    }
                    catch (EntryPointNotFoundException)
                    {
                        // Win7 fallback: the classic APC only runs at the next
                        // alertable wait; the label marks the result as unconfirmed.
                        label =
                            "LoadLibraryW via classic QueueUserAPC (only queued, runs at the next alertable wait)";
                        stubQueued = Native.QueueUserAPC(stubMem, hThread, remote);
                    }
                    if (stubQueued)
                    {
                        targetRestoresErrorMode = true;
                        waitCleanup = new ApcCleanup(stubMem, stubData, tid, stubSize);
                        return true;
                    }
                    // Nothing was queued, so no load is pending: release the
                    // stub and report the queue failure (same verdict as before).
                    error = Describe(Err(), "QueueUserAPC");
                    Native.VirtualFreeEx(hProcess, stubMem, UIntPtr.Zero, Native.MEM_RELEASE);
                    Native.VirtualFreeEx(hProcess, stubData, UIntPtr.Zero, Native.MEM_RELEASE);
                    Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
                    return false;
                }
                log.Detail(
                    $"APC: the in-target error-mode restore stub could not be prepared ({stubError}) - "
                        + "falling back to the loader-side restore policy."
                );
            }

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

    /// <summary>
    /// Builds a tiny APC routine for a RUNNING thread that combines the
    /// LoadLibraryW call with the error-mode restore:
    ///   x64: LoadLibraryW(path) -> SetErrorMode(previous) -> flag = 1 -> ret
    ///   x86: LoadLibraryW(path) -> SetErrorMode(previous) -> flag = 1 -> ret 4
    /// The APC parameter is the UTF-16 path block in the target ( the same block
    /// the direct LoadLibraryW APC used before ). The flag lives in a separate
    /// read/write page so the loader can release the executable stub after it
    /// demonstrably ran ( ApcCleanup / TryCompleteApcWaitCleanup ).
    /// </summary>
    private static bool TryBuildLoadAndRestoreApcStub(
        IntPtr hProcess,
        IntPtr loadLibraryW,
        uint previousErrorMode,
        out IntPtr stubMem,
        out IntPtr dataMem,
        out int stubSize,
        out string? error
    )
    {
        stubMem = IntPtr.Zero;
        dataMem = IntPtr.Zero;
        stubSize = 0;
        error = null;

        IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
        IntPtr setErrorMode = k32 == IntPtr.Zero ? IntPtr.Zero : Native.GetProcAddress(k32, "SetErrorMode");
        if (setErrorMode == IntPtr.Zero)
        {
            error = "GetProcAddress(kernel32, SetErrorMode) failed";
            return false;
        }

        byte[] BuildStub(IntPtr flagAddr)
        {
            var s = new MemoryStream();
            void B(params byte[] bytes) => s.Write(bytes, 0, bytes.Length);
            void U32(uint value) => B(BitConverter.GetBytes(value));
            void U64(ulong value) => B(BitConverter.GetBytes(value));

            if (sizeof(IntPtr) == 8)
            {
                // APC callback: RCX = parameter (pointer to the UTF-16 path).
                B(0x48, 0x83, 0xEC, 0x28); // sub rsp, 0x28 (shadow space + alignment)
                B(0x48, 0xB8);
                U64((ulong)loadLibraryW.ToInt64()); // movabs rax, LoadLibraryW
                B(0xFF, 0xD0); // call rax (RCX still holds the path)
                B(0xB9);
                U32(previousErrorMode); // mov ecx, <previous error mode>
                B(0x48, 0xB8);
                U64((ulong)setErrorMode.ToInt64()); // movabs rax, SetErrorMode
                B(0xFF, 0xD0); // call rax
                B(0x48, 0xB8);
                U64((ulong)flagAddr.ToInt64()); // movabs rax, completion flag
                B(0xC6, 0x00, 0x01); // mov byte ptr [rax], 1
                B(0x48, 0x83, 0xC4, 0x28); // add rsp, 0x28
                B(0xC3); // ret
            }
            else
            {
                // APC callback: [esp] = return address, [esp+4] = parameter (path).
                B(0x8B, 0x44, 0x24, 0x04); // mov eax, [esp+4]
                B(0x50); // push eax
                B(0xB8);
                U32(unchecked((uint)loadLibraryW.ToInt32())); // mov eax, LoadLibraryW
                B(0xFF, 0xD0); // call eax (stdcall: LoadLibraryW pops the path)
                B(0x68);
                U32(previousErrorMode); // push <previous error mode>
                B(0xB8);
                U32(unchecked((uint)setErrorMode.ToInt32())); // mov eax, SetErrorMode
                B(0xFF, 0xD0); // call eax (stdcall: SetErrorMode pops the argument)
                B(0xB8);
                U32(unchecked((uint)flagAddr.ToInt32())); // mov eax, completion flag
                B(0xC6, 0x00, 0x01); // mov byte ptr [eax], 1
                B(0xC2, 0x04, 0x00); // ret 4 (pop the APC parameter)
            }
            return s.ToArray();
        }

        int codeSize = BuildStub(IntPtr.Zero).Length;
        IntPtr code = Native.VirtualAllocEx(
            hProcess,
            IntPtr.Zero,
            (UIntPtr)(uint)codeSize,
            Native.MEM_COMMIT | Native.MEM_RESERVE,
            PAGE_EXECUTE_READWRITE
        );
        if (code == IntPtr.Zero)
        {
            error = Describe(Err(), "VirtualAllocEx (APC stub)");
            return false;
        }
        IntPtr data = Native.VirtualAllocEx(
            hProcess,
            IntPtr.Zero,
            (UIntPtr)4096,
            Native.MEM_COMMIT | Native.MEM_RESERVE,
            Native.PAGE_READWRITE
        );
        if (data == IntPtr.Zero)
        {
            error = Describe(Err(), "VirtualAllocEx (APC completion flag)");
            Native.VirtualFreeEx(hProcess, code, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        byte[] stub = BuildStub(data);
        bool stubOk;
        UIntPtr stubWritten;
        fixed (byte* p = stub)
        {
            stubOk = Native.WriteProcessMemory(
                hProcess,
                code,
                p,
                (UIntPtr)(uint)stub.Length,
                out stubWritten
            );
        }
        if (!stubOk || (uint)stubWritten != (uint)stub.Length)
        {
            error = Describe(Err(), "WriteProcessMemory (APC stub)");
            Native.VirtualFreeEx(hProcess, code, UIntPtr.Zero, Native.MEM_RELEASE);
            Native.VirtualFreeEx(hProcess, data, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }
        if (
            !Native.VirtualProtectEx(
                hProcess,
                code,
                (UIntPtr)(uint)stub.Length,
                Native.PAGE_EXECUTE_READ,
                out _
            )
        )
        {
            error = Describe(Err(), "VirtualProtectEx (APC stub)");
            Native.VirtualFreeEx(hProcess, code, UIntPtr.Zero, Native.MEM_RELEASE);
            Native.VirtualFreeEx(hProcess, data, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        stubMem = code;
        dataMem = data;
        stubSize = stub.Length;
        return true;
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
