using System.Diagnostics;

namespace SteamShim.Loader;

internal sealed partial class InjectionService
{
    private bool TryInjectViaSibling(
        int pid,
        string procName,
        IReadOnlyList<string> dllAbsPaths,
        bool forX86,
        bool verify
    )
    {
        string sib = SiblingPath(forX86);
        if (!File.Exists(sib))
        {
            string expected = Path.GetRelativePath(AppContext.BaseDirectory, Path.GetFullPath(sib));
            _log.Warn(
                $"No {(forX86 ? "x86" : "x64")} loader for '{procName}' (PID {pid}) found: "
                    + $"'{expected}' is missing. Please provide both architectures (see README)."
            );
            return false;
        }
        _log.Detail($"Delegating injection to {Path.GetFileName(sib)} ...");
        string bootstrapArg = BootstrapEnabled() ? $"--bootstrap {_bootstrapName}" : "--bootstrap off";
        // Pass all DLLs as ONE argument ('a;b' quoted); the sibling loader splits
        // the semicolons apart again.
        string dllArg = string.Join(";", dllAbsPaths);
        var psi = new ProcessStartInfo(
            sib,
            $"--attach {pid} --dll \"{dllArg}\" --method {Injector.MethodToName(Method)} {bootstrapArg} --quiet"
        )
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process? p = Process.Start(psi);
        if (p is null || !p.WaitForExit(30000))
        {
            _log.Warn($"Sibling loader for PID {pid} did not respond.");
            return false;
        }
        if (p.ExitCode == 0)
        {
            _log.Info($"Injected (via {Path.GetFileName(sib)}): '{procName}' (PID {pid}).");
            if (verify)
            {
                foreach (string dllAbs in dllAbsPaths)
                {
                    VerifyModule(pid, Path.GetFileName(dllAbs), attempts: 6);
                }
            }
            return true;
        }
        _log.Warn(
            $"Injection into '{procName}' (PID {pid}) via {Path.GetFileName(sib)} failed "
                + $"(exit code {p.ExitCode})."
        );
        return false;
    }

    public void VerifyModule(int pid, string dllFile, int attempts)
    {
        for (int i = 0; i < attempts; i++)
        {
            if (ProcessList.IsModuleLoaded(pid, dllFile))
            {
                _log.Info($"Verified: '{dllFile}' is loaded in the target (PID {pid}).");
                return;
            }
            Thread.Sleep(100);
        }
        _log.Warn(
            $"Verification: '{dllFile}' was not found in the module list of PID {pid} "
                + "(possible for heavily protected processes)."
        );
    }
}
