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

    // Deferred hijack cleanup: the stub of a suspended startup thread runs only
    // after ResumeThread - Program hands the cleanup over once the thread got
    // started ( RunPendingHijackCleanup ).
    private sealed class PendingHijack
    {
        public int Pid;
        public Injector.HijackCleanup Cleanup = null!;
    }

    private readonly Logger _log;
    private readonly IReadOnlyList<string> _dllPaths;
    private readonly string _bootstrapName;
    private readonly string? _iniPath;
    private readonly string? _logFile;
    private readonly List<PendingBootstrap> _pendingBootstrap = new();
    private readonly List<PendingHijack> _pendingHijack = new();

    // Pending lists are only appended for knownThreadId != 0 ( the suspended
    // startup thread ) and consumed by Program after the fact - no practical
    // race today, but watch/debug injections run on background tasks, so this
    // cheap lock removes the latent hazard entirely.
    private readonly object _pendingSync = new();

    public InjectionService(
        Logger log,
        IReadOnlyList<string> dllAbsPaths,
        InjectionMethod method,
        string bootstrapName,
        string? iniPath,
        string? logFile = null
    )
    {
        _log = log;
        _dllPaths = dllAbsPaths;
        _bootstrapName = bootstrapName;
        _iniPath = iniPath;
        _logFile = logFile;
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
    public bool HasPendingBootstrap
    {
        get
        {
            lock (_pendingSync)
            {
                return _pendingBootstrap.Count > 0;
            }
        }
    }

    /// <summary>True if hijack stubs are waiting for the (suspended) start to run.</summary>
    public bool HasPendingHijackCleanup
    {
        get
        {
            lock (_pendingSync)
            {
                return _pendingHijack.Count > 0;
            }
        }
    }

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

            // 1) Bitness filter per DLL: mismatched entries are FILTERED OUT
            //    with a log hint - mixed x64/x86 lists are legitimate ( the
            //    config even documents them ). Only when NOTHING remains does
            //    this count as a failure.
            var injectable = new List<string>(_dllPaths.Count);
            foreach (string dllAbs in _dllPaths)
            {
                PeMachine? dllArch = PeInfo.TryReadMachine(dllAbs);
                if (Decide(dllArch, targetArch) == InjectMode.SkipBitness)
                {
                    // Full path in the message: mixed lists regularly contain
                    // files with the SAME name from different folders.
                    _log.Warn(
                        $"Filtering '{dllAbs}' out for '{procName}' (PID {pid}): bitness mismatch "
                            + $"({PeInfo.Describe(dllArch)} vs. {PeInfo.Describe(targetArch)})."
                    );
                    continue;
                }
                injectable.Add(dllAbs);
            }
            if (injectable.Count == 0)
            {
                _log.Error(
                    $"No DLL with matching bitness for '{procName}' (PID {pid}, target "
                        + $"{PeInfo.Describe(targetArch)}) remains in the list - nothing was injected."
                );
                return false;
            }

            // 2) Target bitness does not match our own: inject the whole (filtered)
            //    list through the sibling loader - which decides again, DLL by DLL.
            //    The mixed-list case reaches this delegation now ( no 'allOk &&'
            //    short-circuit anymore ).
            if (
                injectable.Count > 0
                && Decide(PeInfo.TryReadMachine(injectable[0]), targetArch) == InjectMode.Sibling
            )
            {
                return TryInjectViaSibling(pid, procName, injectable, forX86: !SelfIs32, verify);
            }

            // 3) Direct injection: every DLL in turn; a single failure does not
            //    abort the rest, the result is true only if ALL of them worked.
            bool allOk = true;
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
                        out IntPtr moduleBase,
                        out InjectionMethod usedMethod,
                        out string? label,
                        out string? err,
                        out Injector.HijackCleanup? hijack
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
                string basis = moduleBase != IntPtr.Zero ? $" (base 0x{moduleBase:X})" : "";
                if (deferBootstrap)
                {
                    lock (_pendingSync)
                    {
                        _pendingBootstrap.Add(
                            new PendingBootstrap
                            {
                                Pid = pid,
                                DllAbsPath = dllAbs,
                                DllFile = dllFile,
                            }
                        );
                    }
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

                // Hijack cleanup: once the stub has demonstrably run, stub region
                // and path block are released in the target ( fixed leak ). For a
                // suspended startup thread the stub has not run YET - Program
                // hands the cleanup over after ResumeThread.
                if (usedMethod == InjectionMethod.Hijack && hijack is not null)
                {
                    if (knownThreadId != 0)
                    {
                        lock (_pendingSync)
                        {
                            _pendingHijack.Add(new PendingHijack { Pid = pid, Cleanup = hijack });
                        }
                    }
                    else
                    {
                        Injector.TryCompleteHijackCleanup(hProcess, hijack, _log, 2000);
                    }
                }

                // Classic APC on a RUNNING thread reports success already at
                // enqueueing - the call runs only at the next alertable wait.
                // The result stays marked unconfirmed and is checked via the
                // module list ( bounded, see VerifyModule ).
                bool apcUncertain = usedMethod == InjectionMethod.Apc && knownThreadId == 0 && label != null;

                if (apcUncertain)
                {
                    _log.Warn(
                        $"The APC for '{procName}' (PID {pid}) was only QUEUED - its execution is "
                            + "asynchronous and not guaranteed (see the verification result)."
                    );
                }

                // Verify ( also forced for the unconfirmed classic-APC case ) -
                // a verification failure makes the injection a FAILURE ( exit 4 ).
                if ((verify || apcUncertain) && !deferBootstrap)
                {
                    if (!VerifyModule(pid, dllFile, attempts: 6))
                    {
                        allOk = false;
                    }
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
        // Snapshot under the lock, then work on the copy - the ( blocking )
        // bootstrap call itself stays outside the lock.
        PendingBootstrap[] entries;
        lock (_pendingSync)
        {
            entries = _pendingBootstrap.Where(b => b.Pid == pid).ToArray();
            foreach (PendingBootstrap b in entries)
            {
                _pendingBootstrap.Remove(b);
            }
        }

        foreach (PendingBootstrap b in entries)
        {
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

    /// <summary>
    /// Releases the hijack stub and the DLL path block of a suspended startup
    /// thread: after ResumeThread the stub runs within milliseconds; the
    /// completion flag is polled ( bounded ) and both blocks are freed.
    /// Entries for other PIDs stay in the list.
    /// </summary>
    public void RunPendingHijackCleanup(IntPtr hProcess, int pid)
    {
        // Snapshot under the lock, then work on the copy - the ( polling )
        // cleanup call itself stays outside the lock.
        PendingHijack[] entries;
        lock (_pendingSync)
        {
            entries = _pendingHijack.Where(h => h.Pid == pid).ToArray();
            foreach (PendingHijack h in entries)
            {
                _pendingHijack.Remove(h);
            }
        }

        foreach (PendingHijack h in entries)
        {
            Injector.TryCompleteHijackCleanup(hProcess, h.Cleanup, _log, 15000);
        }
    }

    private static PeMachine? GetArchByPid(int pid)
    {
        string? img = ProcessList.GetImagePath(pid);
        return img is null ? null : PeInfo.TryReadMachine(img);
    }
}
