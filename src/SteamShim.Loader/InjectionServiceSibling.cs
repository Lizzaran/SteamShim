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
        _log.Detail(
            "The sibling logs into the same --log file as this loader (FileShare.ReadWrite) - "
                + "interleaved lines are expected."
        );
        string bootstrapArg = BootstrapEnabled() ? $"--bootstrap {_bootstrapName}" : "--bootstrap off";
        // The ACTUALLY read configuration travels along ( L8 ): otherwise a
        // sibling started via <loadername>.ini or a SteamShim.ini outside its
        // own search paths would silently lose INI-only options.
        string iniArg =
            _iniMapName is not null ? $" --ini-map \"{_iniMapName}\""
            : _iniPath is not null ? $" --ini \"{_iniPath}\""
            : "";
        // A CLI --log travels along as well: the sibling writes into the SAME
        // log file ( FileShare.ReadWrite ), as the detail message below promises.
        string logArg = _logFile is null ? "" : $" --log \"{_logFile}\"";
        // Pass all DLLs as ONE argument ('a;b' quoted); the sibling loader splits
        // the semicolons apart again.
        string dllArg = string.Join(";", dllAbsPaths);
        var psi = new ProcessStartInfo(
            sib,
            $"--attach {pid} --dll \"{dllArg}\" --method {Injector.MethodToName(Method)} {bootstrapArg}{iniArg}{logArg} --quiet"
        )
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process? p = Process.Start(psi);
        if (p is null)
        {
            _log.Warn($"Sibling loader for '{procName}' (PID {pid}) could not be started.");
            return false;
        }
        if (!p.WaitForExit(30000))
        {
            // The sibling is stuck ( blocked injection, hung target ): after the
            // timeout it is TERMINATED so nothing keeps running unnoticed.
            _log.Warn(
                $"Sibling loader for '{procName}' (PID {pid}) did not finish within 30 s - it is terminated."
            );
            try
            {
                p.Kill();
            }
            catch (Exception ex)
            {
                _log.Warn($"Terminating the sibling failed: {ex.Message}");
            }
            return false;
        }
        if (p.ExitCode == 0)
        {
            _log.Info($"Injected (via {Path.GetFileName(sib)}): '{procName}' (PID {pid}).");
            if (verify)
            {
                foreach (string dllAbs in dllAbsPaths)
                {
                    if (!VerifyModule(pid, Path.GetFileName(dllAbs), attempts: 6))
                    {
                        return false;
                    }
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

    /// <summary>
    /// Polls the target's module list for the DLL ( 'attempts' x 100 ms ).
    /// Returns the result - a verification failure makes the injection a
    /// FAILURE for the caller ( exit 4 ), the help promises exactly that.
    /// </summary>
    public bool VerifyModule(int pid, string dllFile, int attempts)
    {
        if (IsVerified(pid, dllFile))
        {
            _log.Info($"Verified: '{dllFile}' is loaded in the target (PID {pid}).");
            return true;
        }

        bool usesReady = UsesReadyHandshake(dllFile);
        for (int i = 0; i < attempts; i++)
        {
            if (ProcessList.IsModuleLoaded(pid, dllFile))
            {
                MarkVerified(pid, dllFile);
                _log.Info($"Verified: '{dllFile}' is loaded in the target (PID {pid}).");
                return true;
            }
            if (usesReady && WaitForReady(0))
            {
                MarkVerified(pid, dllFile);
                _log.Info(
                    $"Verified: '{dllFile}' is loaded in the target (PID {pid}) - "
                        + "module initializer reported ready."
                );
                return true;
            }
            Thread.Sleep(100);
        }
        _log.Warn(
            $"Verification: '{dllFile}' was not found in the module list of PID {pid} "
                + "(possible for heavily protected processes) - counted as a failed injection."
        );
        return false;
    }
}
