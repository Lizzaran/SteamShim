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
        if (
            exportName.Length == 0
            || exportName.Equals("off", StringComparison.OrdinalIgnoreCase)
            || exportName.Equals("aus", StringComparison.OrdinalIgnoreCase)
        )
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

        IntPtr proc = baseAddress + (int)rva;
        IntPtr hThread = Native.CreateRemoteThread(
            hProcess,
            IntPtr.Zero,
            UIntPtr.Zero,
            proc,
            baseAddress,
            0,
            out _
        );
        if (hThread == IntPtr.Zero)
        {
            log.Warn($"Bootstrap: CreateRemoteThread failed: {Describe(Err(), "")}");
            return null;
        }

        uint wait = Native.WaitForSingleObject(hThread, 20000);
        Native.GetExitCodeThread(hThread, out uint exitCode);
        Native.CloseHandle(hThread);
        if (wait != 0)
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
