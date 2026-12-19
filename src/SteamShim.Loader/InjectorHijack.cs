using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim.Loader;

internal static unsafe partial class Injector
{
    private const uint PAGE_EXECUTE_READWRITE = 0x40;

    internal static bool IsHijackStubComplete(IntPtr hProcess, HijackCleanup cleanup)
    {
        byte done = 0;
        return Native.ReadProcessMemory(hProcess, cleanup.FlagAddr, &done, 1, out _) && done == 1;
    }

    // hijack: redirect the (suspended) target thread to a small rescue stub that
    // calls LoadLibraryW, then restores all VOLATILE registers ( GPRs, flags,
    // XMM0-5 and the x87 control word - XMM6-15 are nonvolatile and preserved by
    // the ABI-conforming callee ) and jumps back to the original instruction -
    // the thread continues normally afterwards. A completion flag written
    // right after LoadLibraryW returned ( before the optional startup-gate
    // wait ) lets the loader accept the load and release the path block once
    // the queued call has demonstrably run; the stub page is freed only after
    // the loader verified the thread left it ( TryCompleteHijackCleanup ).
    private static bool TryHijack(
        IntPtr hProcess,
        int pid,
        uint knownThreadId,
        IntPtr loadLibraryW,
        IntPtr remote,
        IntPtr waitFunction,
        IntPtr waitHandle,
        out string? label,
        out string? error,
        out HijackCleanup? cleanup
    )
    {
        label = "LoadLibraryW via Thread-Hijack";
        error = null;
        cleanup = null;

        // Hijacking a live running thread is intentionally refused: the stub
        // only saves XMM low halves and the x87 control word, not MXCSR, the
        // upper YMM halves or x87 data registers. Suspended startup threads
        // and debug-event threads have no live FP/SIMD state to lose.
        if (knownThreadId == 0)
        {
            error =
                "Refusing to hijack a running thread (live AVX/x87/MXCSR state cannot be preserved); "
                + "use apc, loadlib or nt for running processes.";
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        uint tid = knownThreadId;
        IntPtr hThread = Native.OpenThread(Native.THREAD_GET_CONTEXT | Native.THREAD_SET_CONTEXT, false, tid);
        if (hThread == IntPtr.Zero)
        {
            error = Describe(Err(), $"OpenThread (TID {tid})");
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        try
        {
            IntPtr stubMem;
            IntPtr flagAddr;
            if (
                !HijackStoppedThread(
                    hProcess,
                    hThread,
                    loadLibraryW,
                    remote,
                    waitFunction,
                    waitHandle,
                    out stubMem,
                    out flagAddr,
                    out string? err
                )
            )
            {
                error = err;
                Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
                return false;
            }

            cleanup = new HijackCleanup(stubMem, remote, flagAddr, tid, checked((int)(flagAddr - stubMem)));
            return true;
        }
        finally
        {
            Native.CloseHandle(hThread);
        }
    }

    /// <summary>
    /// Hijack core for a thread that is GUARANTEED to be stopped right now:
    /// suspended by us, startup-suspended, or stopped in a debug event ( the
    /// debug loop uses this directly with the event's thread handle ). Builds
    /// the register-saving stub, writes the return address below the original
    /// stack pointer and redirects RIP there. On failure the stub region is
    /// freed by this method; the PATH block stays with the caller.
    /// </summary>
    internal static bool HijackStoppedThread(
        IntPtr hProcess,
        IntPtr hThread,
        IntPtr loadLibraryW,
        IntPtr remote,
        IntPtr waitFunction,
        IntPtr waitHandle,
        out IntPtr stubMem,
        out IntPtr flagAddr,
        out string? error
    )
    {
        stubMem = IntPtr.Zero;
        flagAddr = IntPtr.Zero;
        error = null;

        // Two-pass build: the stub layout is address-independent ( movabs and
        // RIP-relative displacements are fixed-width ), so a dummy pass measures
        // the length before the region is allocated.
        byte[] stub = BuildHijackStub(
            loadLibraryW,
            remote,
            IntPtr.Zero,
            IntPtr.Zero,
            waitFunction,
            waitHandle
        );
        int flagOffset = stub.Length; // the flag byte sits right behind the code.

        // Dedicated executable region: code + 16 bytes for the completion flag.
        stubMem = Native.VirtualAllocEx(
            hProcess,
            IntPtr.Zero,
            (UIntPtr)(uint)(stub.Length + 16),
            Native.MEM_COMMIT | Native.MEM_RESERVE,
            PAGE_EXECUTE_READWRITE
        );
        if (stubMem == IntPtr.Zero)
        {
            error = Describe(Err(), "VirtualAllocEx (stub)");
            return false;
        }
        flagAddr = stubMem + flagOffset;
        stub = BuildHijackStub(loadLibraryW, remote, stubMem, flagAddr, waitFunction, waitHandle);

        bool stubOk;
        UIntPtr stubWritten;
        fixed (byte* sp = stub)
        {
            stubOk = Native.WriteProcessMemory(
                hProcess,
                stubMem,
                sp,
                (UIntPtr)(uint)stub.Length,
                out stubWritten
            );
        }
        if (!stubOk || (uint)stubWritten != (uint)stub.Length)
        {
            error = Describe(Err(), "WriteProcessMemory (stub)");
            Native.VirtualFreeEx(hProcess, stubMem, UIntPtr.Zero, Native.MEM_RELEASE);
            stubMem = IntPtr.Zero;
            return false;
        }

        IntPtr ctxRaw;
        IntPtr ctx = Native.AllocContext(out ctxRaw);
        try
        {
            Native.InitContext(ctx);
            if (!Native.GetThreadContext(hThread, ctx))
            {
                error = Describe(Err(), "GetThreadContext");
                Native.VirtualFreeEx(hProcess, stubMem, UIntPtr.Zero, Native.MEM_RELEASE);
                stubMem = IntPtr.Zero;
                return false;
            }

            IntPtr origIp = Native.GetIp(ctx);
            IntPtr origSp = Native.GetSp(ctx);

            // Write the return address onto the target stack (below the stack pointer).
            IntPtr retSlot = origSp - sizeof(IntPtr);
            byte[] retAddr =
                sizeof(IntPtr) == 8
                    ? BitConverter.GetBytes(origIp.ToInt64())
                    : BitConverter.GetBytes(origIp.ToInt32());
            bool retOk;
            UIntPtr retWritten;
            fixed (byte* rp = retAddr)
            {
                retOk = Native.WriteProcessMemory(
                    hProcess,
                    retSlot,
                    rp,
                    (UIntPtr)(uint)retAddr.Length,
                    out retWritten
                );
            }
            if (!retOk)
            {
                error = Describe(Err(), "WriteProcessMemory (return address)");
                Native.VirtualFreeEx(hProcess, stubMem, UIntPtr.Zero, Native.MEM_RELEASE);
                stubMem = IntPtr.Zero;
                return false;
            }

            Native.SetIp(ctx, stubMem);
            Native.SetSp(ctx, retSlot);
            if (!Native.SetThreadContext(hThread, ctx))
            {
                error = Describe(Err(), "SetThreadContext");
                Native.VirtualFreeEx(hProcess, stubMem, UIntPtr.Zero, Native.MEM_RELEASE);
                stubMem = IntPtr.Zero;
                return false;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ctxRaw);
        }
        return true;
    }

    /// <summary>
    /// Waits ( bounded ) until the hijack stub has set its completion flag and
    /// then releases the stub region AND the DLL path block in the target. On
    /// timeout nothing is freed - the thread may still be about to run the
    /// stub; the memory simply stays ( as before the cleanup existed ).
    /// </summary>
    internal static bool TryCompleteHijackCleanup(
        IntPtr hProcess,
        HijackCleanup cleanup,
        Logger log,
        int timeoutMs
    )
    {
        byte done = 0;
        for (int waited = 0; waited < timeoutMs; waited += 25)
        {
            if (Native.ReadProcessMemory(hProcess, cleanup.FlagAddr, &done, 1, out _) && done == 1)
            {
                break;
            }
            Thread.Sleep(25);
        }
        if (done != 1)
        {
            log.Detail(
                "Hijack stub has not completed (yet) - stub and path block stay in the target (safe)."
            );
            return false;
        }
        // Never free a page the target thread may still execute: a path block
        // that aliases ( or lies inside ) the executable stub region is released
        // only together with the stub after the thread has demonstrably left it.
        bool pathAliasesStub =
            cleanup.PathMem != IntPtr.Zero
            && cleanup.StubMem != IntPtr.Zero
            && (
                cleanup.PathMem == cleanup.StubMem
                || (
                    cleanup.StubSize > 0
                    && cleanup.PathMem.ToInt64() >= cleanup.StubMem.ToInt64()
                    && cleanup.PathMem.ToInt64() < cleanup.StubMem.ToInt64() + cleanup.StubSize
                )
            );
        if (cleanup.PathMem != IntPtr.Zero)
        {
            if (pathAliasesStub)
            {
                log.Detail(
                    "Hijack path block lies inside the executable stub region - it is released only together "
                        + "with the stub after the thread left it."
                );
            }
            else
            {
                Native.VirtualFreeEx(hProcess, cleanup.PathMem, UIntPtr.Zero, Native.MEM_RELEASE);
            }
        }
        // The completion flag is written before popfq/ret. Only release the
        // stub page after the target thread's RIP has left it.
        if (
            cleanup.StubMem != IntPtr.Zero
            && IsThreadOutsideStub(cleanup.ThreadId, cleanup.StubMem, cleanup.StubSize)
        )
        {
            Native.VirtualFreeEx(hProcess, cleanup.StubMem, UIntPtr.Zero, Native.MEM_RELEASE);
            log.Detail(
                pathAliasesStub
                    ? "Hijack stub page (also the path block) was released after execution."
                    : "Hijack DLL path block was released; stub released after execution."
            );
        }
        else
        {
            log.Detail(
                pathAliasesStub
                    ? "Hijack stub page (also the path block) retained because the thread was not verified "
                        + "outside it."
                    : "Hijack DLL path block was released; stub retained because the thread was not verified "
                        + "outside it."
            );
        }
        return true;
    }

    /// <summary>
    /// True when the thread has demonstrably left the executable stub region.
    /// Uses a short suspend/context query; returns false conservatively if the
    /// state cannot be observed ( OpenThread/SuspendThread/ResumeThread or
    /// GetThreadContext failed ). A retained stub is safer than freeing code a
    /// live thread may still execute.
    /// </summary>
    internal static bool IsThreadOutsideStub(uint threadId, IntPtr stubMem, int stubSize)
    {
        if (stubMem == IntPtr.Zero || stubSize <= 0)
            return true;
        IntPtr hThread = Native.OpenThread(
            Native.THREAD_GET_CONTEXT | Native.THREAD_SUSPEND_RESUME,
            false,
            threadId
        );
        if (hThread == IntPtr.Zero)
            return false;
        IntPtr ctxRaw;
        IntPtr ctx = Native.AllocContext(out ctxRaw);
        try
        {
            Native.InitContext(ctx);
            for (int attempt = 0; attempt < 200; attempt++)
            {
                uint suspended = Native.SuspendThread(hThread);
                if (suspended == uint.MaxValue)
                    return false;
                bool got = Native.GetThreadContext(hThread, ctx);
                IntPtr ip = got ? Native.GetIp(ctx) : IntPtr.Zero;
                uint resumed = Native.ResumeThread(hThread);
                if (resumed == uint.MaxValue || !got)
                    return false;
                long start = stubMem.ToInt64();
                long end = start + stubSize;
                if (ip.ToInt64() < start || ip.ToInt64() >= end)
                    return true;
                Thread.Sleep(1);
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(ctxRaw);
            Native.CloseHandle(hThread);
        }
    }

    /// <summary>
    /// Builds the rescue stub. Calling convention: on x64 the stack is aligned
    /// to 16 bytes at the call site and 32 bytes of home/shadow space sit below
    /// the saved registers, so the callee cannot clobber anything. On x86 the
    /// x87 control word and XMM0-7 are saved as well ( pushad covers neither ).
    /// XMM stores/loads use MOVDQU ( F3 0F 6F/7F, the UNALIGNED variant ) - the
    /// save slots are not guaranteed to be 16-byte aligned on x86. The
    /// completion flag write ( 'mov' does not touch flags ) sits between the
    /// register restores and popfq/popfd.
    /// </summary>
    private static byte[] BuildHijackStub(
        IntPtr loadLibraryW,
        IntPtr path,
        IntPtr stubMem,
        IntPtr flagAddr,
        IntPtr waitFunction,
        IntPtr waitHandle
    )
    {
        var s = new MemoryStream();
        void B(params byte[] bytes) => s.Write(bytes, 0, bytes.Length);
        void U64(ulong v) => B(BitConverter.GetBytes(v));
        void U32(uint v) => B(BitConverter.GetBytes(v));

        if (sizeof(IntPtr) == 8)
        {
            // --- save phase ---
            B(0x9C); // pushfq ( saves RFLAGS )
            B(0x50, 0x51, 0x52); // push rax, rcx, rdx
            B(0x41, 0x50, 0x41, 0x51, 0x41, 0x52, 0x41, 0x53); // push r8, r9, r10, r11
            B(0x55); // push rbp
            B(0x48, 0x89, 0xE5); // mov rbp, rsp ( base of the saved registers )
            // --- working frame: 16-byte aligned call site + shadow space ---
            B(0x48, 0x83, 0xE4, 0xF0); // and rsp, -16
            B(0x48, 0x81, 0xEC, 0x90, 0x00, 0x00, 0x00); // sub rsp, 0x90
            // [rsp+0x00..0x20)  home/shadow space for the callee
            // [rsp+0x20..0x80)  XMM0-5 ( volatile per the Win64 ABI )
            // [rsp+0x80]        x87 control word
            // +0x80 needs the disp32 form: as a signed disp8 it means -0x80,
            // which would save the control word below the frame and stack pointer.
            B(0xD9, 0xBC, 0x24, 0x80, 0x00, 0x00, 0x00); // fnstcw word ptr [rsp+0x80]
            B(0xF3, 0x0F, 0x7F, 0x44, 0x24, 0x20); // movdqu [rsp+0x20], xmm0
            B(0xF3, 0x0F, 0x7F, 0x4C, 0x24, 0x30); // movdqu [rsp+0x30], xmm1
            B(0xF3, 0x0F, 0x7F, 0x54, 0x24, 0x40); // movdqu [rsp+0x40], xmm2
            B(0xF3, 0x0F, 0x7F, 0x5C, 0x24, 0x50); // movdqu [rsp+0x50], xmm3
            B(0xF3, 0x0F, 0x7F, 0x64, 0x24, 0x60); // movdqu [rsp+0x60], xmm4
            B(0xF3, 0x0F, 0x7F, 0x6C, 0x24, 0x70); // movdqu [rsp+0x70], xmm5
            // --- the call ---
            B(0x48, 0xB9);
            U64((ulong)path.ToInt64()); // movabs rcx, <dll path>
            B(0x48, 0xB8);
            U64((ulong)loadLibraryW.ToInt64()); // movabs rax, LoadLibraryW
            B(0xFF, 0xD0); // call rax ( rsp 16-aligned, shadow space present )
            // Completion flag for the loader-side acceptance and cleanup. It is
            // written right after LoadLibraryW returned ( the path block is
            // consumed then ), BEFORE the optional startup gate keeps the
            // thread parked - a target self-load at the same path must not be
            // mistaken for the queued stub having run.
            int flagOff = (int)s.Length;
            B(0xC6, 0x05); // mov byte ptr [rip+disp32], 1
            U32((uint)(flagAddr.ToInt64() - (stubMem.ToInt64() + flagOff + 7)));
            B(0x01);
            // Optional startup gate: block the target thread until the loader's
            // deferred bootstrap has completed. The frame still has the aligned
            // stack and shadow space, and the volatile registers are already saved.
            if (waitHandle != IntPtr.Zero && waitFunction != IntPtr.Zero)
            {
                B(0x48, 0xB9);
                U64((ulong)waitHandle.ToInt64()); // movabs rcx, gate handle
                B(0xBA);
                U32(20000); // mov edx, timeout
                B(0x48, 0xB8);
                U64((ulong)waitFunction.ToInt64()); // movabs rax, WaitForSingleObject
                B(0xFF, 0xD0); // call rax
                IntPtr closeFunction = IntPtr.Zero;
                IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
                if (k32 != IntPtr.Zero)
                    closeFunction = Native.GetProcAddress(k32, "CloseHandle");
                if (closeFunction != IntPtr.Zero)
                {
                    // Close the duplicated gate handle after it has been used.
                    B(0x48, 0xB9);
                    U64((ulong)waitHandle.ToInt64()); // mov rcx, gate handle
                    B(0x48, 0xB8);
                    U64((ulong)closeFunction.ToInt64()); // mov rax, CloseHandle
                    B(0xFF, 0xD0); // call rax
                }
            }
            // --- restore phase ---
            B(0xD9, 0xAC, 0x24, 0x80, 0x00, 0x00, 0x00); // fldcw word ptr [rsp+0x80]
            B(0xF3, 0x0F, 0x6F, 0x44, 0x24, 0x20); // movdqu xmm0, [rsp+0x20]
            B(0xF3, 0x0F, 0x6F, 0x4C, 0x24, 0x30); // movdqu xmm1, [rsp+0x30]
            B(0xF3, 0x0F, 0x6F, 0x54, 0x24, 0x40); // movdqu xmm2, [rsp+0x40]
            B(0xF3, 0x0F, 0x6F, 0x5C, 0x24, 0x50); // movdqu xmm3, [rsp+0x50]
            B(0xF3, 0x0F, 0x6F, 0x64, 0x24, 0x60); // movdqu xmm4, [rsp+0x60]
            B(0xF3, 0x0F, 0x6F, 0x6C, 0x24, 0x70); // movdqu xmm5, [rsp+0x70]
            B(0x48, 0x81, 0xC4, 0x90, 0x00, 0x00, 0x00); // add rsp, 0x90
            B(0x48, 0x89, 0xEC); // mov rsp, rbp
            B(0x5D); // pop rbp
            B(0x41, 0x5B, 0x41, 0x5A, 0x41, 0x59, 0x41, 0x58); // pop r11, r10, r9, r8
            B(0x5A, 0x59, 0x58); // pop rdx, rcx, rax
            B(0x9D); // popfq
            B(0xC3); // ret -> original instruction
        }
        else
        {
            // --- save phase ---
            B(0x9C); // pushfd ( saves EFLAGS )
            B(0x60); // pushad ( all GPRs - but NEITHER SSE nor x87 )
            // --- working frame: XMM0-7 ( all volatile on x86 ) + x87 CW ---
            // imm32 form: 0x84 does not fit into a sign-extended imm8.
            B(0x81, 0xEC, 0x84, 0x00, 0x00, 0x00); // sub esp, 0x84 ( 128 bytes XMM + 4 bytes CW )
            // See the x64 note: 0x80 must be encoded with a disp32 displacement.
            B(0xD9, 0xBC, 0x24, 0x80, 0x00, 0x00, 0x00); // fnstcw word ptr [esp+0x80]
            B(0xF3, 0x0F, 0x7F, 0x04, 0x24); // movdqu [esp+0x00], xmm0
            B(0xF3, 0x0F, 0x7F, 0x4C, 0x24, 0x10); // movdqu [esp+0x10], xmm1
            B(0xF3, 0x0F, 0x7F, 0x54, 0x24, 0x20); // movdqu [esp+0x20], xmm2
            B(0xF3, 0x0F, 0x7F, 0x5C, 0x24, 0x30); // movdqu [esp+0x30], xmm3
            B(0xF3, 0x0F, 0x7F, 0x64, 0x24, 0x40); // movdqu [esp+0x40], xmm4
            B(0xF3, 0x0F, 0x7F, 0x6C, 0x24, 0x50); // movdqu [esp+0x50], xmm5
            B(0xF3, 0x0F, 0x7F, 0x74, 0x24, 0x60); // movdqu [esp+0x60], xmm6
            B(0xF3, 0x0F, 0x7F, 0x7C, 0x24, 0x70); // movdqu [esp+0x70], xmm7
            // --- the call ( x86 needs no home/shadow space ) ---
            B(0x68);
            U32(unchecked((uint)path.ToInt32())); // push <dll path>
            B(0xB8);
            U32(unchecked((uint)loadLibraryW.ToInt32())); // mov eax, LoadLibraryW
            B(0xFF, 0xD0); // call eax (stdcall pops the argument)
            // Completion flag: see the x64 note - written before the gate wait.
            B(0xC6, 0x05); // mov byte ptr [abs32], 1
            U32(unchecked((uint)flagAddr.ToInt32()));
            B(0x01);
            if (waitHandle != IntPtr.Zero && waitFunction != IntPtr.Zero)
            {
                B(0x68);
                U32(20000); // push timeout
                B(0x68);
                U32(unchecked((uint)waitHandle.ToInt32())); // push gate handle
                B(0xB8);
                U32(unchecked((uint)waitFunction.ToInt32())); // mov eax, WaitForSingleObject
                B(0xFF, 0xD0); // call eax (stdcall pops both arguments)
                IntPtr closeFunction = IntPtr.Zero;
                IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
                if (k32 != IntPtr.Zero)
                    closeFunction = Native.GetProcAddress(k32, "CloseHandle");
                if (closeFunction != IntPtr.Zero)
                {
                    B(0x68);
                    U32(unchecked((uint)waitHandle.ToInt32())); // push gate handle
                    B(0xB8);
                    U32(unchecked((uint)closeFunction.ToInt32())); // mov eax, CloseHandle
                    B(0xFF, 0xD0); // call eax (stdcall pops the argument)
                }
            }
            // --- restore phase ---
            B(0xD9, 0xAC, 0x24, 0x80, 0x00, 0x00, 0x00); // fldcw word ptr [esp+0x80]
            B(0xF3, 0x0F, 0x6F, 0x04, 0x24); // movdqu xmm0, [esp+0x00]
            B(0xF3, 0x0F, 0x6F, 0x4C, 0x24, 0x10); // movdqu xmm1, [esp+0x10]
            B(0xF3, 0x0F, 0x6F, 0x54, 0x24, 0x20); // movdqu xmm2, [esp+0x20]
            B(0xF3, 0x0F, 0x6F, 0x5C, 0x24, 0x30); // movdqu xmm3, [esp+0x30]
            B(0xF3, 0x0F, 0x6F, 0x64, 0x24, 0x40); // movdqu xmm4, [esp+0x40]
            B(0xF3, 0x0F, 0x6F, 0x6C, 0x24, 0x50); // movdqu xmm5, [esp+0x50]
            B(0xF3, 0x0F, 0x6F, 0x74, 0x24, 0x60); // movdqu xmm6, [esp+0x60]
            B(0xF3, 0x0F, 0x6F, 0x7C, 0x24, 0x70); // movdqu xmm7, [esp+0x70]
            B(0x81, 0xC4, 0x84, 0x00, 0x00, 0x00); // add esp, 0x84
            B(0x61); // popad
            B(0x9D); // popfd
            B(0xC3); // ret -> original instruction
        }
        return s.ToArray();
    }
}
