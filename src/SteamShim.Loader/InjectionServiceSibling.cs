using System.Diagnostics;

namespace SteamShim.Loader;

internal sealed partial class InjectionService
{
    private bool TryInjectViaSibling(
        int pid,
        string procName,
        IReadOnlyList<string> dllAbsPaths,
        bool forX86,
        bool verify,
        long expectedCreationTime = 0
    )
    {
        if (DelegationDepth >= MaxDelegationDepth)
        {
            _log.Warn(
                $"Refusing to delegate injection into '{procName}' (PID {pid}) to a sibling loader: "
                    + $"delegation depth limit ({MaxDelegationDepth}) reached."
            );
            return false;
        }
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
        if (TrustPolicy.Elevated)
        {
            if (!TrustPolicy.IsTrustedFile(sib, out string trustReason))
            {
                _log.Warn(
                    $"Refusing to start the {(forX86 ? "x86" : "x64")} sibling loader '{sib}' while running "
                        + $"elevated: {trustReason}. {TrustPolicy.ElevatedGuidance}"
                );
                return false;
            }
            if (!TrustPolicy.TryProtectFile(sib, out string? protectError))
            {
                _log.Warn(
                    $"Refusing to start the sibling loader '{sib}' while running elevated: the file could "
                        + $"not be held open without write/delete sharing ({protectError})."
                );
                return false;
            }
        }
        _log.Detail($"Delegating injection to {Path.GetFileName(sib)} ...");
        _log.Detail(
            "The sibling logs into the same --log file as this loader (FileShare.ReadWrite) - "
                + "interleaved lines are expected."
        );
        // ArgumentList performs canonical Windows quoting for every value;
        // building one command-line string broke on paths with quotes or
        // trailing backslashes and left --bootstrap unquoted.
        var psi = new ProcessStartInfo(sib) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("--attach");
        psi.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--dll");
        psi.ArgumentList.Add(string.Join(";", dllAbsPaths));
        psi.ArgumentList.Add("--method");
        psi.ArgumentList.Add(Injector.MethodToName(Method));
        psi.ArgumentList.Add("--bootstrap");
        psi.ArgumentList.Add(BootstrapEnabled() ? _bootstrapName : "off");
        if (verify)
        {
            // the sibling can still verify while the module is visible.
            // Its bootstrap may cloak SteamShim.dll afterwards (HideModule), at
            // which point a module-list check in the parent would be a false
            // negative. Forwarding --verify makes the sibling's successful exit
            // a verified result; non-hidden modules are additionally checked by
            // exact path in the parent below.
            psi.ArgumentList.Add("--verify");
        }
        if (expectedCreationTime != 0)
        {
            // Bind the sibling's --attach reopen to the exact process instance
            // this loader already identified ( PID reuse after the parent's
            // handle check must not redirect the injection ).
            psi.ArgumentList.Add("--expect-creation");
            psi.ArgumentList.Add(
                expectedCreationTime.ToString(System.Globalization.CultureInfo.InvariantCulture)
            );
            _log.Detail(
                $"Passing expected process creation time {expectedCreationTime} to the sibling loader for "
                    + $"PID {pid}."
            );
        }
        // The ACTUALLY read configuration travels along ( L8 ): otherwise a
        // sibling started via <loadername>.ini or a SteamShim.ini outside its
        // own search paths would silently lose INI-only options.
        if (_iniMapName is not null)
        {
            psi.ArgumentList.Add("--ini-map");
            psi.ArgumentList.Add(_iniMapName);
        }
        else if (_iniPath is not null)
        {
            psi.ArgumentList.Add("--ini");
            psi.ArgumentList.Add(_iniPath);
        }
        // A CLI --log travels along so the sibling writes into the SAME log file.
        if (_logFile is not null)
        {
            psi.ArgumentList.Add("--log");
            psi.ArgumentList.Add(_logFile);
        }
        psi.ArgumentList.Add("--quiet");
        psi.Environment[DelegationDepthVariable] = NextDelegationDepth();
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
            if (verify)
            {
                foreach (string dllAbs in dllAbsPaths)
                {
                    // [Misc] HideModule=true removes SteamShim.dll from
                    // the PEB loader lists during its attach/bootstrap. The sibling
                    // already verified before that cloak and its successful exit
                    // ( with the process identity bound via --expect-creation )
                    // is authoritative here - re-enumerating the module list in
                    // the parent can only produce a false failure. Non-hidden
                    // modules stay subject to the exact-path identity check, so a
                    // real failure or a same-named decoy is still rejected.
                    if (IsCloakedByHideModule(dllAbs))
                    {
                        _log.Info(
                            $"Verified: '{Path.GetFileName(dllAbs)}' is cloaked from the module lists by "
                                + $"HideModule in PID {pid} - accepting the successful sibling injection."
                        );
                        continue;
                    }
                    // the sibling already proves the load by path
                    // identity. The parent's confirmation must not fall back to
                    // a same-named decoy either.
                    if (!VerifyModuleByIdentity(pid, Path.GetFileName(dllAbs), dllAbs, attempts: 6))
                    {
                        return false;
                    }
                }
            }
            // Success is logged only after the optional verification passed.
            _log.Info($"Injected (via {Path.GetFileName(sib)}): '{procName}' (PID {pid}).");
            return true;
        }
        _log.Warn(
            $"Injection into '{procName}' (PID {pid}) via {Path.GetFileName(sib)} failed "
                + $"(exit code {p.ExitCode})."
        );
        return false;
    }

    /// <summary>
    /// true when the injected module is SteamShim.dll and the loader
    /// knows that the shim will engage [Misc] HideModule, i.e. remove itself
    /// from the PEB loader lists. Two transports can carry that opt-in:
    /// the per-process configuration map ( only built when HideModule is on )
    /// or the shim's own SteamShim.ini next to the DLL. A module hidden that
    /// way can no longer be found by exact path after the sibling exits.
    /// </summary>
    private bool IsCloakedByHideModule(string dllAbsPath)
    {
        if (!string.Equals(Path.GetFileName(dllAbsPath), "SteamShim.dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (_hiddenIniText is not null)
        {
            // Per-process configuration map: built only when HideModule is on.
            return true;
        }
        if (_iniMapName is not null)
        {
            // An explicit configuration map is the shim's complete
            // configuration and wins over the sidecar next to the DLL; a map
            // without HideModule therefore never grants the exception.
            return false;
        }
        // No map: the sidecar is the shim's configuration source. An elevated
        // loader only uses it after the trust validation in
        // ShimConfigHidesModule, which returns false for an untrusted sidecar.
        return Program.ShimConfigHidesModule(dllAbsPath, _log);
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

    /// <summary>
    /// identity-based verification. The module must be listed under
    /// the EXACT injected path; a same-named module from another directory
    /// ( decoy ) does not count and the name-keyed verification cache is not
    /// consulted ( it cannot distinguish two same-named files ).
    /// </summary>
    public bool VerifyModuleByIdentity(int pid, string dllFile, string dllAbsPath, int attempts)
    {
        for (int i = 0; i < attempts; i++)
        {
            if (
                ProcessList.TryGetModuleBaseByPath(pid, dllAbsPath, out IntPtr baseAddress)
                && baseAddress != IntPtr.Zero
            )
            {
                _log.Info($"Verified: '{dllFile}' is loaded from the injected path in PID {pid}.");
                return true;
            }
            Thread.Sleep(100);
        }
        _log.Warn(
            $"Verification: '{dllFile}' is not loaded from the injected path '{dllAbsPath}' in PID {pid} "
                + "(a pre-existing same-named module from another location does not count) - counted as a "
                + "failed injection."
        );
        return false;
    }
}
