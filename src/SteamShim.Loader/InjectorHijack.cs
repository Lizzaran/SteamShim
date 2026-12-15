using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim.Loader;

internal static unsafe partial class Injector
{
    private const uint PAGE_EXECUTE_READWRITE = 0x40;

    // hijack: redirect the (suspended) target thread to a small rescue stub that
    // calls LoadLibraryW, then restores ALL registers/flags and jumps back to the
    // original instruction - the thread continues normally afterwards.
    private static bool TryHijack(
        IntPtr hProcess,
        int pid,
        uint knownThreadId,
        IntPtr loadLibraryW,
        IntPtr remote,
        out string? label,
        out string? error
    )
    {
        label = "LoadLibraryW via Thread-Hijack";
        error = null;

        uint tid = knownThreadId != 0 ? knownThreadId : Native.FindAnyThreadId(pid);
        if (tid == 0)
        {
            error = "No thread found in the target.";
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        IntPtr hThread = Native.OpenThread(
            Native.THREAD_GET_CONTEXT | Native.THREAD_SET_CONTEXT | Native.THREAD_SUSPEND_RESUME,
            false,
            tid
        );
        if (hThread == IntPtr.Zero)
        {
            error = Describe(Err(), $"OpenThread (TID {tid})");
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return false;
        }

        // The root startup thread is already suspended (CREATE_SUSPENDED); pause
        // running threads here.
        bool selfSuspended = false;
        if (knownThreadId == 0)
        {
            Native.SuspendThread(hThread);
            selfSuspended = true;
        }

        try
        {
            byte[] stub = BuildHijackStub(loadLibraryW, remote);

            // Dedicated executable region for the stub (deliberately kept alive
            // until the thread has worked it off).
            IntPtr stubMem = Native.VirtualAllocEx(
                hProcess,
                IntPtr.Zero,
                (UIntPtr)(uint)stub.Length,
                Native.MEM_COMMIT | Native.MEM_RESERVE,
                PAGE_EXECUTE_READWRITE
            );
            if (stubMem == IntPtr.Zero)
            {
                error = Describe(Err(), "VirtualAllocEx (stub)");
                Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
                return false;
            }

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
                Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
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
                    Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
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
                    Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
                    return false;
                }

                Native.SetIp(ctx, stubMem);
                Native.SetSp(ctx, retSlot);
                if (!Native.SetThreadContext(hThread, ctx))
                {
                    error = Describe(Err(), "SetThreadContext");
                    Native.VirtualFreeEx(hProcess, stubMem, UIntPtr.Zero, Native.MEM_RELEASE);
                    Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
                    return false;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ctxRaw);
            }

            // Success: 'remote' (path) and the stub deliberately stay in place -
            // the thread works them off when it resumes.
            return true;
        }
        finally
        {
            if (selfSuspended)
            {
                Native.ResumeThread(hThread);
            }
            Native.CloseHandle(hThread);
        }
    }

    private static byte[] BuildHijackStub(IntPtr loadLibraryW, IntPtr path)
    {
        var s = new MemoryStream();
        void B(params byte[] bytes) => s.Write(bytes, 0, bytes.Length);
        void U64(ulong v) => B(BitConverter.GetBytes(v));
        void U32(uint v) => B(BitConverter.GetBytes(v));

        if (sizeof(IntPtr) == 8)
        {
            B(0x9C); // pushfq
            B(0x50, 0x51, 0x52); // push rax, rcx, rdx
            B(0x41, 0x50, 0x41, 0x51, 0x41, 0x52, 0x41, 0x53); // push r8, r9, r10, r11
            B(0x55); // push rbp
            B(0x48, 0x89, 0xE5); // mov rbp, rsp
            B(0x48, 0x83, 0xE4, 0xF0); // and rsp, -16 (stack alignment)
            B(0x48, 0xB9);
            U64((ulong)path.ToInt64()); // movabs rcx, <dll path>
            B(0x48, 0xB8);
            U64((ulong)loadLibraryW.ToInt64()); // movabs rax, LoadLibraryW
            B(0xFF, 0xD0); // call rax
            B(0x48, 0x89, 0xEC); // mov rsp, rbp
            B(0x5D); // pop rbp
            B(0x41, 0x5B, 0x41, 0x5A, 0x41, 0x59, 0x41, 0x58); // pop r11, r10, r9, r8
            B(0x5A, 0x59, 0x58); // pop rdx, rcx, rax
            B(0x9D); // popfq
            B(0xC3); // ret -> original instruction
        }
        else
        {
            B(0x9C); // pushfd
            B(0x60); // pushad (all registers)
            B(0x68);
            U32(unchecked((uint)path.ToInt32())); // push <dll path>
            B(0xB8);
            U32(unchecked((uint)loadLibraryW.ToInt32())); // mov eax, LoadLibraryW
            B(0xFF, 0xD0); // call eax (stdcall pops the argument)
            B(0x61); // popad
            B(0x9D); // popfd
            B(0xC3); // ret -> original instruction
        }
        return s.ToArray();
    }
}
