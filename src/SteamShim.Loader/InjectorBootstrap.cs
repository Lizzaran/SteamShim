namespace SteamShim.Loader;

internal static unsafe partial class Injector
{
    /// <summary>
    /// After the DLL has been loaded, calls its bootstrap export inside the target
    /// (SteamShim contract: SteamShim_Attach(module) initializes runtime and hooks on
    /// a Windows thread outside of DllMain - the old winmm proxy performed exactly
    /// this step after LoadLibrary).
    /// </summary>
    internal static string? TryCallBootstrap(
        IntPtr hProcess,
        int pid,
        string dllAbsPath,
        string dllFile,
        string exportName,
        Logger log
    )
    {
        if (exportName.Length == 0 || exportName.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (!PeExports.TryGetExportRva(dllAbsPath, exportName, out uint rva))
        {
            log.Detail($"Bootstrap: export '{exportName}' not found in {dllFile} - skipped.");
            return null;
        }

        // Determine the full base address (the thread exit code only carries 32 bits).
        IntPtr baseAddress = IntPtr.Zero;
        for (int i = 0; i < 20; i++)
        {
            if (ProcessList.TryGetModuleBase(pid, dllFile, out baseAddress))
            {
                break;
            }
            Thread.Sleep(50);
        }
        if (baseAddress == IntPtr.Zero)
        {
            log.Warn($"Bootstrap: module base of '{dllFile}' (PID {pid}) could not be determined.");
            return null;
        }

        // Unsigned pointer arithmetic: (int)rva would sign-extend an RVA with
        // bit 31 set on x64 and point before the module base.
        IntPtr proc = (IntPtr)((ulong)baseAddress.ToInt64() + rva);
        if (sizeof(IntPtr) == 4)
        {
            // x86 calling-convention bridge: the remote thread proc is stdcall
            // ( the kernel pops the argument on return ), the bootstrap export
            // is cdecl ( the CALLER pops ). A direct thread-proc call would
            // leave the argument on the stack and derail the return. A tiny
            // thunk in the target bridges the conventions:
            //   push [esp+4]      re-push the thread parameter
            //   mov eax, <export>
            //   call eax          cdecl - the callee keeps the stack
            //   add esp, 4        pop the re-pushed argument
            //   ret 4              stdcall thread-proc return
            // The export's return value stays in EAX and becomes the thread
            // exit code, exactly like on x64.
            const uint PAGE_EXECUTE_READWRITE = 0x40;
            byte[] exportAddr = BitConverter.GetBytes(unchecked((uint)proc.ToInt32()));
            byte[] thunk =
            {
                0xFF,
                0x74,
                0x24,
                0x04, // push dword ptr [esp+4]
                0xB8,
                exportAddr[0],
                exportAddr[1],
                exportAddr[2],
                exportAddr[3], // mov eax, <export>
                0xFF,
                0xD0, // call eax
                0x83,
                0xC4,
                0x04, // add esp, 4
                0xC2,
                0x04,
                0x00, // ret 4
            };
            IntPtr thunkMem = Native.VirtualAllocEx(
                hProcess,
                IntPtr.Zero,
                (UIntPtr)(uint)thunk.Length,
                Native.MEM_COMMIT | Native.MEM_RESERVE,
                PAGE_EXECUTE_READWRITE
            );
            if (thunkMem == IntPtr.Zero)
            {
                log.Warn($"Bootstrap: VirtualAllocEx (thunk) failed: {Describe(Err(), "")}");
                return null;
            }
            bool thunkOk;
            UIntPtr thunkWritten;
            fixed (byte* tp = thunk)
            {
                thunkOk = Native.WriteProcessMemory(
                    hProcess,
                    thunkMem,
                    tp,
                    (UIntPtr)(uint)thunk.Length,
                    out thunkWritten
                );
            }
            if (!thunkOk || (uint)thunkWritten != (uint)thunk.Length)
            {
                log.Warn($"Bootstrap: WriteProcessMemory (thunk) failed: {Describe(Err(), "")}");
                Native.VirtualFreeEx(hProcess, thunkMem, UIntPtr.Zero, Native.MEM_RELEASE);
                return null;
            }
            IntPtr hThread = Native.CreateRemoteThread(
                hProcess,
                IntPtr.Zero,
                UIntPtr.Zero,
                thunkMem,
                baseAddress,
                0,
                out _
            );
            if (hThread == IntPtr.Zero)
            {
                log.Warn($"Bootstrap: CreateRemoteThread failed: {Describe(Err(), "")}");
                Native.VirtualFreeEx(hProcess, thunkMem, UIntPtr.Zero, Native.MEM_RELEASE);
                return null;
            }
            uint wait = Native.WaitForSingleObject(hThread, 20000);
            Native.GetExitCodeThread(hThread, out uint thunkExit);
            Native.CloseHandle(hThread);
            if (wait == 0)
            {
                // The thread finished - the thunk is no longer needed.
                Native.VirtualFreeEx(hProcess, thunkMem, UIntPtr.Zero, Native.MEM_RELEASE);
            }
            else
            {
                log.Warn(
                    $"Bootstrap '{exportName}' (PID {pid}): thread did not finish (timeout) - the thunk stays in the target."
                );
                return null;
            }
            if (thunkExit == 0)
            {
                log.Warn(
                    $"Bootstrap '{exportName}' reported failure (return value 0) - details are in the target process."
                );
                return null;
            }
            log.Info($"Bootstrap: '{exportName}' executed in the target (return value {thunkExit}).");
            return exportName;
        }

        // x64: one uniform calling convention - the export is called directly.
        IntPtr hThread64 = Native.CreateRemoteThread(
            hProcess,
            IntPtr.Zero,
            UIntPtr.Zero,
            proc,
            baseAddress,
            0,
            out _
        );
        if (hThread64 == IntPtr.Zero)
        {
            log.Warn($"Bootstrap: CreateRemoteThread failed: {Describe(Err(), "")}");
            return null;
        }

        uint wait64 = Native.WaitForSingleObject(hThread64, 20000);
        Native.GetExitCodeThread(hThread64, out uint exitCode);
        Native.CloseHandle(hThread64);
        if (wait64 != 0)
        {
            log.Warn($"Bootstrap '{exportName}' (PID {pid}): thread did not finish (timeout).");
            return null;
        }
        if (exitCode == 0)
        {
            log.Warn(
                $"Bootstrap '{exportName}' reported failure (return value 0) - details are in the target process."
            );
            return null;
        }
        log.Info($"Bootstrap: '{exportName}' executed in the target (return value {exitCode}).");
        return exportName;
    }
}
