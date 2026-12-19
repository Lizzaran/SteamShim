namespace SteamShim.Loader;

internal static unsafe partial class Injector
{
    private const string TestApcThreadVariable = "STEAMSHIM_LOADER_TEST_APC_THREAD_ID";
    private const string TestForceClassicVariable = "STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC";

    // Layout of the target-side error-mode completion guard. The loader queues
    // every running-thread APC load stub of one injection pass against the same
    // guard page:
    //   +0  expected   number of queued load stubs ( written when the pass seals )
    //   +4  completed  incremented atomically by every stub after LoadLibraryW
    //   +8  sealed     set by the loader once no further load stub can be queued
    //   +12 previousMode
    // A stub that observes sealed=1 and completed==expected restores the
    // captured previous error mode itself. This keeps the suppression active
    // until the LAST queued load returned even if the loader has already left
    // the bounded completion window or the process.
    private const int GuardExpectedOffset = 0;
    private const int GuardCompletedOffset = 4;
    private const int GuardSealedOffset = 8;
    private const int GuardPreviousModeOffset = 12;
    private const int GuardPageSize = 4096;

    // Loader-side handle of one guard page for an injection pass.
    internal sealed class ApcGuard
    {
        public IntPtr Memory;
        public int Queued;
    }

    internal static bool TryCreateApcGuard(
        IntPtr hProcess,
        uint previousMode,
        out ApcGuard? guard,
        out string? error
    )
    {
        guard = null;
        error = null;
        IntPtr memory = Native.VirtualAllocEx(
            hProcess,
            IntPtr.Zero,
            (UIntPtr)GuardPageSize,
            Native.MEM_COMMIT | Native.MEM_RESERVE,
            Native.PAGE_READWRITE
        );
        if (memory == IntPtr.Zero)
        {
            error = Describe(Err(), "VirtualAllocEx (APC error-mode guard)");
            return false;
        }
        byte[] previous = BitConverter.GetBytes(previousMode);
        byte* buffer = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            buffer[i] = 0;
        }
        for (int i = 0; i < previous.Length; i++)
        {
            buffer[GuardPreviousModeOffset + i] = previous[i];
        }
        UIntPtr written;
        bool ok = Native.WriteProcessMemory(hProcess, memory, buffer, (UIntPtr)16, out written);
        if (!ok || (uint)written != 16)
        {
            error = Describe(Err(), "WriteProcessMemory (APC error-mode guard)");
            Native.VirtualFreeEx(hProcess, memory, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }
        guard = new ApcGuard { Memory = memory };
        return true;
    }

    /// <summary>
    /// Publishes the final "expected" count and then the seal flag. A stub that
    /// sees sealed=1 always sees the final expected count; a stub that completed
    /// before the seal is covered by the loader's own bounded check.
    /// </summary>
    internal static bool SealApcGuard(IntPtr hProcess, ApcGuard guard, Logger log)
    {
        if (guard.Memory == IntPtr.Zero)
        {
            return false;
        }
        bool expectedOk = WriteTargetBytes(
            hProcess,
            guard.Memory + GuardExpectedOffset,
            BitConverter.GetBytes(guard.Queued)
        );
        bool sealedOk =
            expectedOk && WriteTargetBytes(hProcess, guard.Memory + GuardSealedOffset, new byte[] { 1 });
        if (!sealedOk)
        {
            log.Detail(
                "APC: the target-side error-mode completion guard could not be sealed - the loader keeps "
                    + "the captured mode suppressed on its own until every completion stub reported."
            );
            return false;
        }
        log.Detail(
            $"APC: completion guard sealed with {guard.Queued} queued load(s) - the last completion "
                + "restores the target's previous hard-error mode in the target."
        );
        return true;
    }

    internal static void ReleaseApcGuard(IntPtr hProcess, ApcGuard? guard, Logger log)
    {
        if (guard is null || guard.Memory == IntPtr.Zero)
        {
            return;
        }
        if (Native.VirtualFreeEx(hProcess, guard.Memory, UIntPtr.Zero, Native.MEM_RELEASE))
        {
            log.Detail("APC: target-side error-mode completion guard was released.");
        }
        else
        {
            log.Detail(
                $"APC: target-side error-mode completion guard could not be released: "
                    + $"{Describe(Err(), "VirtualFreeEx")} - retained."
            );
        }
        guard.Memory = IntPtr.Zero;
    }

    private static bool WriteTargetBytes(IntPtr hProcess, IntPtr address, byte[] bytes)
    {
        UIntPtr written;
        fixed (byte* p = bytes)
        {
            return Native.WriteProcessMemory(hProcess, address, p, (UIntPtr)(uint)bytes.Length, out written)
                && (uint)written == (uint)bytes.Length;
        }
    }

    // apc: queue LoadLibraryW as an APC into a target thread (QueueUserAPC2 with
    // special-user-APC, otherwise classic QueueUserAPC). On a not-yet-started
    // startup thread the APC runs before the first instruction.
    //
    // Both the running-thread and the startup-thread path queue an in-target
    // load stub that calls LoadLibraryW and sets a completion flag AFTER the
    // call returned. The flag is the only proof that the queued APC consumed
    // the DLL path block; a module instance at the injected path that appeared
    // independently (target self-load, an earlier loadlib/nt stage that loaded
    // late) never counts on its own.
    private static bool TryApc(
        IntPtr hProcess,
        int pid,
        uint knownThreadId,
        IntPtr loadLibraryW,
        IntPtr remote,
        IntPtr waitFunction,
        IntPtr waitHandle,
        ApcGuard? errorModeGuard,
        Logger log,
        out string? label,
        out string? error,
        out ApcCleanup? loadCleanup,
        out ApcCleanup? waitCleanup,
        out bool apcCompletionStub
    )
    {
        label = "LoadLibraryW via QueueUserAPC";
        error = null;
        loadCleanup = null;
        waitCleanup = null;
        apcCompletionStub = false;

        bool runningThread = knownThreadId == 0;
        string? threadError = null;
        uint tid = knownThreadId != 0 ? knownThreadId : RunningApcThreadId(pid, log, out threadError);
        if (tid == 0)
        {
            error = threadError ?? "No thread found in the target.";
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
            // A running-thread stub can restore the captured error mode itself
            // once the whole pass completed; the startup path hands the mode to
            // the deferred bootstrap instead, so it needs no guard.
            IntPtr guardForStub = IntPtr.Zero;
            IntPtr setErrorMode = IntPtr.Zero;
            if (runningThread && errorModeGuard is not null && errorModeGuard.Memory != IntPtr.Zero)
            {
                IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
                setErrorMode = k32 == IntPtr.Zero ? IntPtr.Zero : Native.GetProcAddress(k32, "SetErrorMode");
                if (setErrorMode != IntPtr.Zero)
                {
                    guardForStub = errorModeGuard.Memory;
                }
                else
                {
                    log.Detail(
                        "APC: SetErrorMode could not be resolved for the target-side completion guard - "
                            + "the load stub is queued without the target-side restore."
                    );
                }
            }

            if (
                !TryBuildLoadApcStub(
                    hProcess,
                    loadLibraryW,
                    guardForStub,
                    setErrorMode,
                    out IntPtr stubMem,
                    out IntPtr stubData,
                    out int stubSize,
                    out string? stubError
                )
            )
            {
                // No observable completion marker means no safe acceptance and
                // no safe path-block release: do not queue an unverifiable APC.
                error =
                    $"The in-target APC completion stub could not be prepared ({stubError}) - "
                    + "the APC was not queued.";
                log.Warn("APC: " + error);
                Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
                return false;
            }

            bool queued;
            if (runningThread)
            {
                // Running process: prefer the special user APC (interrupts the
                // thread), otherwise the classic APC (only on alertable waits).
                label = "LoadLibraryW via QueueUserAPC2 (special user APC)";
                bool classicFallback = ForceClassicApc();
                queued = false;
                if (classicFallback)
                {
                    label =
                        "LoadLibraryW via classic QueueUserAPC (only queued, runs at the next alertable wait)";
                    queued = Native.QueueUserAPC(stubMem, hThread, remote);
                }
                else
                {
                    try
                    {
                        queued = Native.QueueUserAPC2(
                            stubMem,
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
                        classicFallback = true;
                        queued = false;
                    }
                    if (!queued && classicFallback)
                    {
                        label =
                            "LoadLibraryW via classic QueueUserAPC (only queued, runs at the next alertable wait)";
                        queued = Native.QueueUserAPC(stubMem, hThread, remote);
                    }
                }
            }
            else
            {
                // Not-yet-started (suspended) startup thread: the classic APC is
                // delivered before the thread code starts running and runs the
                // completion stub before the first instruction.
                label = "LoadLibraryW via QueueUserAPC";
                queued = Native.QueueUserAPC(stubMem, hThread, remote);
            }

            if (!queued)
            {
                error = Describe(Err(), "QueueUserAPC");
                Native.VirtualFreeEx(hProcess, stubMem, UIntPtr.Zero, Native.MEM_RELEASE);
                Native.VirtualFreeEx(hProcess, stubData, UIntPtr.Zero, Native.MEM_RELEASE);
                Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
                return false;
            }

            loadCleanup = new ApcCleanup(stubMem, stubData, tid, stubSize);
            apcCompletionStub = true;
            if (runningThread && errorModeGuard is not null)
            {
                // Count the stub even if it was built without the guard: the
                // target-side restore then simply never fires, while the
                // loader still waits for every completion flag before restoring.
                errorModeGuard.Queued++;
            }

            // For a suspended startup thread the loader queues a second APC
            // behind the load stub. It blocks the thread until the loader's
            // deferred bootstrap has completed, so the game cannot reach Steam
            // init before the shim is attached.
            if (!runningThread && waitHandle != IntPtr.Zero && waitFunction != IntPtr.Zero)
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
    /// Builds a tiny APC routine that calls LoadLibraryW and sets a completion
    /// flag. The flag is written only after LoadLibraryW returned, so it proves
    /// that the queued APC consumed its UTF-16 path block. It deliberately does
    /// NOT restore the error mode on its own: with several queued loads the
    /// first completion would re-enable the modal 'Bad Image' dialog while
    /// later loads are still pending. When a shared guard page is supplied, each
    /// stub increments the completed counter atomically and the LAST stub of a
    /// sealed pass calls SetErrorMode(previousMode); the loader keeps the
    /// suppression otherwise.
    ///   x64: LoadLibraryW(path) -> [guard accounting] -> flag = 1 -> ret
    ///   x86: LoadLibraryW(path) -> [guard accounting] -> flag = 1 -> ret 4
    /// The APC parameter is the UTF-16 path block in the target. The flag lives
    /// in a separate read/write page so the loader can release the executable
    /// stub after it demonstrably ran.
    /// </summary>
    internal static bool TryBuildLoadApcStub(
        IntPtr hProcess,
        IntPtr loadLibraryW,
        IntPtr guardMem,
        IntPtr setErrorMode,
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

        if (guardMem != IntPtr.Zero && setErrorMode == IntPtr.Zero)
        {
            error = "SetErrorMode is required for the target-side completion guard.";
            return false;
        }

        byte[] BuildStub(IntPtr flagAddr)
        {
            var s = new MemoryStream();
            void B(params byte[] bytes) => s.Write(bytes, 0, bytes.Length);
            void U32(uint value) => B(BitConverter.GetBytes(value));
            void U64(ulong value) => B(BitConverter.GetBytes(value));
            void Rel32(int at, int target)
            {
                byte[] disp = BitConverter.GetBytes(target - (at + 4));
                s.Position = at;
                s.Write(disp, 0, disp.Length);
                s.Position = s.Length;
            }

            if (sizeof(IntPtr) == 8)
            {
                // APC callback: RCX = parameter (pointer to the UTF-16 path).
                B(0x48, 0x83, 0xEC, 0x28); // sub rsp, 0x28 (shadow space + alignment)
                B(0x48, 0xB8);
                U64((ulong)loadLibraryW.ToInt64()); // movabs rax, LoadLibraryW
                B(0xFF, 0xD0); // call rax (RCX still holds the path)
                if (guardMem != IntPtr.Zero)
                {
                    B(0x48, 0xB8);
                    U64((ulong)guardMem.ToInt64()); // movabs rax, guard
                    B(0xF0, 0xFF, 0x40, 0x04); // lock inc dword ptr [rax+4] (completed)
                    B(0x80, 0x78, 0x08, 0x00); // cmp byte ptr [rax+8], 0 (sealed?)
                    int jeDisp = (int)s.Length + 2;
                    B(0x0F, 0x84, 0, 0, 0, 0); // je skip
                    B(0x8B, 0x08); // mov ecx, [rax] (expected)
                    B(0x39, 0x48, 0x04); // cmp [rax+4], ecx (completed == expected?)
                    int jneDisp = (int)s.Length + 2;
                    B(0x0F, 0x85, 0, 0, 0, 0); // jne skip
                    B(0x8B, 0x48, 0x0C); // mov ecx, [rax+12] (previous mode)
                    B(0x48, 0xB8);
                    U64((ulong)setErrorMode.ToInt64()); // movabs rax, SetErrorMode
                    B(0xFF, 0xD0); // call rax
                    int skip = (int)s.Length;
                    Rel32(jeDisp, skip);
                    Rel32(jneDisp, skip);
                }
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
                if (guardMem != IntPtr.Zero)
                {
                    B(0xB8);
                    U32(unchecked((uint)guardMem.ToInt32())); // mov eax, guard
                    B(0xF0, 0xFF, 0x40, 0x04); // lock inc dword ptr [eax+4] (completed)
                    B(0x80, 0x78, 0x08, 0x00); // cmp byte ptr [eax+8], 0 (sealed?)
                    int jeDisp = (int)s.Length + 2;
                    B(0x0F, 0x84, 0, 0, 0, 0); // je skip
                    B(0x8B, 0x08); // mov ecx, [eax] (expected)
                    B(0x39, 0x48, 0x04); // cmp [eax+4], ecx (completed == expected?)
                    int jneDisp = (int)s.Length + 2;
                    B(0x0F, 0x85, 0, 0, 0, 0); // jne skip
                    B(0xFF, 0x70, 0x0C); // push dword ptr [eax+12] (previous mode)
                    B(0xB8);
                    U32(unchecked((uint)setErrorMode.ToInt32())); // mov eax, SetErrorMode
                    B(0xFF, 0xD0); // call eax (stdcall pops the argument)
                    int skip = (int)s.Length;
                    Rel32(jeDisp, skip);
                    Rel32(jneDisp, skip);
                }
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

    // Test-only hook: pins the running-thread APC to one exact target thread so
    // a test can queue a classic QueueUserAPC onto a thread that never waits
    // alertably ( and therefore never receives it ). The hook is inert unless
    // the explicit loader test mode is enabled. A forced thread ID must belong
    // to the target PID; a foreign ID is rejected before OpenThread/QueueUserAPC.
    private static uint RunningApcThreadId(int pid, Logger log, out string? error)
    {
        error = null;
        string? forced = LoaderTestHooks.Get(TestApcThreadVariable);
        if (!string.IsNullOrEmpty(forced))
        {
            if (!uint.TryParse(forced, out uint forcedTid) || forcedTid == 0)
            {
                error =
                    $"The test-only APC thread override '{forced}' is not a valid thread ID - "
                    + "refusing to queue the APC.";
                log.Warn("APC: " + error);
                return 0;
            }
            if (!Native.IsThreadInProcess(forcedTid, pid))
            {
                error =
                    $"The test-only APC thread ID {forcedTid} does not belong to target PID {pid} - "
                    + "refusing to queue an APC into another process.";
                log.Warn("APC: " + error);
                return 0;
            }
            log.Detail(
                $"APC: using the test-only thread ID {forcedTid} (verified to belong to target PID {pid})."
            );
            return forcedTid;
        }
        return Native.FindAnyThreadId(pid);
    }

    // Test-only hook: forces the classic QueueUserAPC path ( the fallback for a
    // missing QueueUserAPC2 ) so the suite can exercise a queued APC that is
    // never delivered to a thread which does not wait alertably. Inert unless
    // the explicit loader test mode is enabled; off by default.
    private static bool ForceClassicApc() =>
        LoaderTestHooks.IsTrue(LoaderTestHooks.Get(TestForceClassicVariable));

    internal static bool IsApcStubComplete(IntPtr hProcess, ApcCleanup cleanup)
    {
        byte done = 0;
        return Native.ReadProcessMemory(hProcess, cleanup.DataMem, &done, 1, out _) && done != 0;
    }

    internal static bool AreAllApcStubsComplete(IntPtr hProcess, IReadOnlyList<ApcCleanup> stubs)
    {
        foreach (ApcCleanup cleanup in stubs)
        {
            if (!IsApcStubComplete(hProcess, cleanup))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Releases the completion stub + flag page of a running-thread APC load
    /// after its flag was observed and the thread has demonstrably left the
    /// executable stub page. On any doubt nothing is freed.
    /// </summary>
    internal static bool TryCompleteApcLoadCleanup(IntPtr hProcess, ApcCleanup cleanup, Logger log)
    {
        if (!IsApcStubComplete(hProcess, cleanup))
        {
            log.Detail("APC load completion stub did not report completion - stub and flag retained.");
            return false;
        }
        if (!IsThreadOutsideStub(cleanup.ThreadId, cleanup.StubMem, cleanup.StubSize))
        {
            log.Detail("APC load completion stub thread is still inside the stub - stub and flag retained.");
            return false;
        }
        Native.VirtualFreeEx(hProcess, cleanup.StubMem, UIntPtr.Zero, Native.MEM_RELEASE);
        Native.VirtualFreeEx(hProcess, cleanup.DataMem, UIntPtr.Zero, Native.MEM_RELEASE);
        log.Detail("APC load completion stub and flag were released after execution.");
        return true;
    }

    internal static bool TryCompleteApcWaitCleanup(
        IntPtr hProcess,
        ApcCleanup cleanup,
        Logger log,
        int timeoutMs
    )
    {
        bool complete = IsApcStubComplete(hProcess, cleanup);
        for (int waited = 0; !complete && waited < timeoutMs; waited += 20)
        {
            Thread.Sleep(20);
            complete = IsApcStubComplete(hProcess, cleanup);
        }
        if (!complete)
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
