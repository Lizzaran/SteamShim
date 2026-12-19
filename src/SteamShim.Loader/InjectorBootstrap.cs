namespace SteamShim.Loader;

internal enum BootstrapStatus
{
    Disabled,
    ExportNotFound,
    ModuleBaseMissing,
    CallFailed,
    TimedOut,
    ReturnedZero,
    Success,
}

/// <summary>
/// Structured outcome of a bootstrap-export call. A missing export is tolerated
/// for foreign DLLs ( they often have no SteamShim export ); every explicit
/// failure ( base lookup, thread creation, timeout, return value 0 ) is NOT.
/// For SteamShim.dll an enabled bootstrap export is mandatory.
/// </summary>
internal readonly record struct BootstrapResult(
    BootstrapStatus Status,
    string ExportName,
    uint ReturnValue,
    string? Detail = null
)
{
    public bool Succeeded => Status == BootstrapStatus.Success;

    public bool Tolerated(bool required) =>
        Status == BootstrapStatus.Disabled || (Status == BootstrapStatus.ExportNotFound && !required);

    public bool Failed(bool required) => !Succeeded && !Tolerated(required);
}

internal static unsafe partial class Injector
{
    /// <summary>
    /// True when the configured bootstrap export is mandatory for this DLL:
    /// SteamShim.dll must initialize itself through its export ( x86/direct,
    /// attach, watch and debug paths have no module-initializer fallback for
    /// that ). Generic test/foreign DLLs without the export stay tolerated.
    /// </summary>
    internal static bool BootstrapRequired(string dllFile, string exportName) =>
        string.Equals(Path.GetFileName(dllFile), "SteamShim.dll", StringComparison.OrdinalIgnoreCase)
        && exportName.Length > 0
        && !exportName.Equals("off", StringComparison.OrdinalIgnoreCase);

    /// <summary>Default bootstrap export name ( the logical Loader/INI contract ).</summary>
    internal const string DefaultBootstrapName = "SteamShim_Attach";

    /// <summary>
    /// Pinned ordinal of the default attach export in the final x64
    /// SteamShim.dll. The shipped image hides the contract names from the export
    /// name table; tools/internal/finalize_pe.py pins and
    /// tests/SteamShim.Native.Tests/verify_pe.py verifies this number.
    /// </summary>
    internal const uint DefaultAttachOrdinal = 50;

    /// <summary>
    /// After the DLL has been loaded, calls its bootstrap export inside the target
    /// (SteamShim contract: SteamShim_Attach(module) initializes runtime and hooks on
    /// a Windows thread outside of DllMain - the old winmm proxy performed exactly
    /// this step after LoadLibrary).
    /// </summary>
    internal static BootstrapResult TryCallBootstrap(
        IntPtr hProcess,
        int pid,
        string dllAbsPath,
        string dllFile,
        string exportName,
        Logger log,
        IntPtr knownModuleBase = default(IntPtr)
    )
    {
        if (exportName.Length == 0 || exportName.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            return new BootstrapResult(BootstrapStatus.Disabled, exportName, 0);
        }
        bool required = BootstrapRequired(dllFile, exportName);
        if (!PeExports.TryGetExportRva(dllAbsPath, exportName, out uint rva))
        {
            // Only the default bootstrap of the finalized x64 shim falls back to
            // its pinned ordinal. x86 images keep their names, and a custom
            // --bootstrap export ( or 'off' ) stays strictly name-based.
            bool ordinalFallback =
                PeInfo.TryReadMachine(dllAbsPath) == PeMachine.Amd64
                && string.Equals(
                    Path.GetFileName(dllFile),
                    "SteamShim.dll",
                    StringComparison.OrdinalIgnoreCase
                )
                && exportName.Equals(DefaultBootstrapName, StringComparison.OrdinalIgnoreCase)
                && PeExports.TryGetExportRvaByOrdinal(dllAbsPath, DefaultAttachOrdinal, out rva);
            if (ordinalFallback)
            {
                log.Detail(
                    $"Bootstrap: '{exportName}' resolved by pinned ordinal {DefaultAttachOrdinal} ( export name hidden in {dllFile} )."
                );
            }
            else
            {
                if (required)
                {
                    log.Error(
                        $"Bootstrap: required export '{exportName}' not found in {dllFile} - the injection failed."
                    );
                }
                else
                {
                    log.Detail($"Bootstrap: export '{exportName}' not found in {dllFile} - skipped.");
                }
                return new BootstrapResult(BootstrapStatus.ExportNotFound, exportName, 0);
            }
        }

        // Determine the full base address (the thread exit code only carries 32 bits).
        // A caller that already proved the module identity ( running-thread
        // APC path match ) passes that base so a same-named decoy from another
        // directory can never be picked by the name lookup.
        IntPtr baseAddress = knownModuleBase;
        for (int i = 0; baseAddress == IntPtr.Zero && i < 20; i++)
        {
            if (ProcessList.TryGetModuleBase(pid, dllFile, out baseAddress))
            {
                break;
            }
            Thread.Sleep(50);
        }
        if (baseAddress == IntPtr.Zero)
        {
            log.Warn(
                $"Bootstrap: module base of '{dllFile}' (PID {pid}) could not be determined - the injection failed."
            );
            return new BootstrapResult(BootstrapStatus.ModuleBaseMissing, exportName, 0);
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
                return new BootstrapResult(BootstrapStatus.CallFailed, exportName, 0, "VirtualAllocEx");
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
                return new BootstrapResult(BootstrapStatus.CallFailed, exportName, 0, "WriteProcessMemory");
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
                return new BootstrapResult(BootstrapStatus.CallFailed, exportName, 0, "CreateRemoteThread");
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
                return new BootstrapResult(BootstrapStatus.TimedOut, exportName, 0);
            }
            if (thunkExit == 0)
            {
                log.Warn(
                    $"Bootstrap '{exportName}' reported failure (return value 0) - details are in the target process."
                );
                return new BootstrapResult(BootstrapStatus.ReturnedZero, exportName, 0);
            }
            log.Info($"Bootstrap: '{exportName}' executed in the target (return value {thunkExit}).");
            return new BootstrapResult(BootstrapStatus.Success, exportName, thunkExit);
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
            return new BootstrapResult(BootstrapStatus.CallFailed, exportName, 0, "CreateRemoteThread");
        }

        uint wait64 = Native.WaitForSingleObject(hThread64, 20000);
        Native.GetExitCodeThread(hThread64, out uint exitCode);
        Native.CloseHandle(hThread64);
        if (wait64 != 0)
        {
            log.Warn($"Bootstrap '{exportName}' (PID {pid}): thread did not finish (timeout).");
            return new BootstrapResult(BootstrapStatus.TimedOut, exportName, 0);
        }
        if (exitCode == 0)
        {
            log.Warn(
                $"Bootstrap '{exportName}' reported failure (return value 0) - details are in the target process."
            );
            return new BootstrapResult(BootstrapStatus.ReturnedZero, exportName, 0);
        }
        log.Info($"Bootstrap: '{exportName}' executed in the target (return value {exitCode}).");
        return new BootstrapResult(BootstrapStatus.Success, exportName, exitCode);
    }
}
