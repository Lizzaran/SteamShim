namespace SteamShim.Loader;

internal sealed partial class InjectionService
{
    // Deferred bootstrap call: with apc/hijack on the suspended startup thread the
    // module is not yet loaded at injection time (the APC or the hijack stub runs
    // only after ResumeThread) - the bootstrap is therefore executed only after
    // the target has started (RunPendingBootstrap).
    private sealed class PendingBootstrap
    {
        public int Pid;
        public string DllAbsPath = "";
        public string DllFile = "";
    }

    private readonly Logger _log;
    private readonly IReadOnlyList<string> _dllPaths;
    private readonly string _bootstrapName;
    private readonly List<PendingBootstrap> _pendingBootstrap = new();

    public InjectionService(
        Logger log,
        IReadOnlyList<string> dllAbsPaths,
        InjectionMethod method,
        string bootstrapName
    )
    {
        _log = log;
        _dllPaths = dllAbsPaths;
        _bootstrapName = bootstrapName;
        Method = method;
    }

    public enum InjectMode
    {
        Direct,
        Sibling,
        SkipBitness,
    }

    public InjectionMethod Method { get; }

    public bool SelfIs32 => IntPtr.Size == 4;

    /// <summary>True if bootstrap calls have been deferred for the suspended start.</summary>
    public bool HasPendingBootstrap => _pendingBootstrap.Count > 0;

    public InjectMode Decide(PeMachine? dllArch, PeMachine? targetArch)
    {
        if (
            targetArch != null
            && dllArch != null
            && PeInfo.Is32Bit(dllArch.Value) != PeInfo.Is32Bit(targetArch.Value)
        )
        {
            return InjectMode.SkipBitness;
        }
        if (targetArch != null && PeInfo.Is32Bit(targetArch.Value) != SelfIs32)
        {
            return InjectMode.Sibling;
        }
        return InjectMode.Direct;
    }

    /// <summary>True if the bootstrap export should be called at all.</summary>
    public bool BootstrapEnabled() =>
        _bootstrapName.Length > 0
        && !_bootstrapName.Equals("off", StringComparison.OrdinalIgnoreCase)
        && !_bootstrapName.Equals("aus", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Path of the matching sibling loader. Two layouts are probed in order:
    /// the release layout keeps the sibling in an 'x86\' subfolder beside the
    /// matching DLLs ( both loaders share the same file name ), the classic
    /// layout keeps it beside us as 'SteamShim.Loader.x86.exe'. The first
    /// existing candidate wins; a missing sibling reports the first candidate.
    /// </summary>
    public static string SiblingPath(bool forX86)
    {
        string exe = Environment.ProcessPath ?? "";
        string dir = Path.GetDirectoryName(exe) ?? "";
        if (string.IsNullOrEmpty(dir))
        {
            dir = AppContext.BaseDirectory;
        }
        string stem = Path.GetFileNameWithoutExtension(exe);
        if (stem.EndsWith(".x86", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^4];
        }

        string[] candidates;
        if (forX86)
        {
            candidates = [Path.Combine(dir, "x86", stem + ".exe"), Path.Combine(dir, stem + ".x86.exe")];
        }
        else if (
            string.Equals(Path.GetFileName(dir), "x86", StringComparison.OrdinalIgnoreCase)
            && Directory.GetParent(dir) is { FullName: var parent }
        )
        {
            // We SIT in the x86 subfolder: the x64 sibling is one level up.
            candidates = [Path.Combine(parent, stem + ".exe"), Path.Combine(dir, stem + ".exe")];
        }
        else
        {
            candidates = [Path.Combine(dir, stem + ".exe")];
        }

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return candidates[0];
    }

    public bool TryInjectPid(
        int pid,
        string procName,
        IntPtr knownHandle,
        uint knownThreadId,
        bool verify = true
    )
    {
        IntPtr hProcess =
            knownHandle != IntPtr.Zero
                ? knownHandle
                : Native.OpenProcess(ProcessList.InjectRights, false, (uint)pid);
        bool ownHandle = knownHandle == IntPtr.Zero;
        if (hProcess == IntPtr.Zero)
        {
            int e = Injector.Err();
            _log.Warn(
                $"OpenProcess for '{procName}' (PID {pid}) failed: {Injector.Describe(e, "")} "
                    + "- is the loader running with sufficient rights (as administrator)?"
            );
            return false;
        }
        try
        {
            PeMachine? targetArch = GetArchByPid(pid);

            // 1) Bitness filter per DLL: mismatched DLLs are skipped with a
            //    warning, the rest is still attempted.
            bool allOk = true;
            var injectable = new List<string>(_dllPaths.Count);
            foreach (string dllAbs in _dllPaths)
            {
                PeMachine? dllArch = PeInfo.TryReadMachine(dllAbs);
                if (Decide(dllArch, targetArch) == InjectMode.SkipBitness)
                {
                    _log.Warn(
                        $"Skipping '{procName}' (PID {pid}) for '{Path.GetFileName(dllAbs)}': bitness mismatch "
                            + $"({PeInfo.Describe(dllArch)} vs. {PeInfo.Describe(targetArch)})."
                    );
                    allOk = false;
                    continue;
                }
                injectable.Add(dllAbs);
            }

            // 2) Target bitness does not match our own: inject the whole (filtered)
            //    list through the sibling loader - which decides again, DLL by DLL.
            if (
                injectable.Count > 0
                && Decide(PeInfo.TryReadMachine(injectable[0]), targetArch) == InjectMode.Sibling
            )
            {
                return allOk && TryInjectViaSibling(pid, procName, injectable, forX86: !SelfIs32, verify);
            }

            // 3) Direct injection: every DLL in turn; a single failure does not
            //    abort the rest, the result is true only if ALL of them worked.
            foreach (string dllAbs in injectable)
            {
                string dllFile = Path.GetFileName(dllAbs);
                if (
                    !Injector.TryInjectRemote(
                        hProcess,
                        pid,
                        knownThreadId,
                        dllAbs,
                        Method,
                        _log,
                        out uint hmod,
                        out InjectionMethod usedMethod,
                        out string? label,
                        out string? err
                    )
                )
                {
                    _log.Warn($"Injecting '{dllFile}' into '{procName}' (PID {pid}) failed: {err}");
                    allOk = false;
                    continue;
                }

                // Deferred bootstrap: only apc/hijack on the suspended startup
                // thread load the module after ResumeThread. Coupled to the method
                // actually used (usedMethod) so the auto fallback to apc/hijack is
                // treated exactly like the explicit choice.
                bool deferBootstrap =
                    BootstrapEnabled()
                    && knownThreadId != 0
                    && (usedMethod == InjectionMethod.Apc || usedMethod == InjectionMethod.Hijack);
                string basis = hmod != 0 ? $" (base 0x{hmod:X8})" : "";
                if (deferBootstrap)
                {
                    _pendingBootstrap.Add(
                        new PendingBootstrap
                        {
                            Pid = pid,
                            DllAbsPath = dllAbs,
                            DllFile = dllFile,
                        }
                    );
                    _log.Info(
                        $"Injected: '{procName}' (PID {pid}) -> {dllFile} via {label}{basis} "
                            + "- bootstrap pending until the thread starts."
                    );
                }
                else
                {
                    string? boot = Injector.TryCallBootstrap(
                        hProcess,
                        pid,
                        dllAbs,
                        dllFile,
                        _bootstrapName,
                        _log
                    );
                    string bootNote = boot != null ? $" + Bootstrap({boot})" : "";
                    _log.Info(
                        $"Injected: '{procName}' (PID {pid}) -> {dllFile} via {label}{basis}{bootNote}."
                    );
                }
                if (verify)
                {
                    VerifyModule(pid, dllFile, attempts: 6);
                }
            }
            return allOk;
        }
        finally
        {
            if (ownHandle)
            {
                Native.CloseHandle(hProcess);
            }
        }
    }

    /// <summary>
    /// Runs the bootstrap calls that were deferred for the suspended start: the
    /// module is loaded only AFTER ResumeThread, so per entry this waits up to
    /// 15 s (100 ms polling) for it to appear in the module list and then calls
    /// the bootstrap export in the target. Entries for other PIDs stay in the list.
    /// </summary>
    public void RunPendingBootstrap(IntPtr hProcess, int pid)
    {
        for (int i = _pendingBootstrap.Count - 1; i >= 0; i--)
        {
            PendingBootstrap b = _pendingBootstrap[i];
            if (b.Pid != pid)
            {
                continue;
            }
            _pendingBootstrap.RemoveAt(i);

            IntPtr baseAddress = IntPtr.Zero;
            for (
                int waited = 0;
                waited < 150 && !ProcessList.TryGetModuleBase(pid, b.DllFile, out baseAddress);
                waited++
            )
            {
                Thread.Sleep(100);
            }
            if (baseAddress == IntPtr.Zero)
            {
                _log.Warn(
                    $"Bootstrap: '{b.DllFile}' was not loaded in PID {pid} even after 15 s "
                        + "- the deferred bootstrap is dropped."
                );
                continue;
            }
            _log.Detail($"Bootstrap: '{b.DllFile}' is loaded in PID {pid} - running the bootstrap ...");
            Injector.TryCallBootstrap(hProcess, pid, b.DllAbsPath, b.DllFile, _bootstrapName, _log);
        }
    }

    private static PeMachine? GetArchByPid(int pid)
    {
        string? img = ProcessList.GetImagePath(pid);
        return img is null ? null : PeInfo.TryReadMachine(img);
    }
}
