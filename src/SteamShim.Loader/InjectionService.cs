namespace SteamShim.Loader;

internal sealed partial class InjectionService : IDisposable
{
    // Deferred bootstrap call: with apc/hijack on the suspended startup thread the
    // module is not yet loaded at injection time (the APC or the hijack stub runs
    // only after ResumeThread) - the bootstrap is therefore executed only after
    // the target has started (RunPendingBootstrap).
    private sealed class PendingBootstrap
    {
        public int Pid;
        public string ProcName = "";
        public string DllAbsPath = "";
        public string DllFile = "";
        public string Label = "";
        public IntPtr RemotePath;

        // The module initializer bootstraps itself and reports through the
        // loader's readiness event; no export lookup (which needs the loader
        // lists) is possible for this entry.
        public bool SelfBootstrap;
    }

    // Deferred hijack cleanup: the stub of a suspended startup thread runs only
    // after ResumeThread - Program hands the cleanup over once the thread got
    // started ( RunPendingHijackCleanup ).
    private sealed class PendingHijack
    {
        public int Pid;
        public Injector.HijackCleanup Cleanup = null!;
    }

    private sealed class PendingApcWait
    {
        public int Pid;
        public Injector.ApcCleanup Cleanup = null!;
    }

    private readonly Logger _log;
    private readonly IReadOnlyList<string> _dllPaths;
    private readonly string _bootstrapName;
    private readonly string? _iniPath;
    private readonly string? _iniMapName;
    private readonly string? _logFile;
    private readonly string? _hiddenIniText;
    private readonly Dictionary<int, IniMap> _hiddenMaps = new();
    private readonly object _hiddenMapsSync = new();
    private readonly List<PendingBootstrap> _pendingBootstrap = new();
    private readonly List<PendingHijack> _pendingHijack = new();
    private readonly List<PendingApcWait> _pendingApcWait = new();
    private readonly bool _guardSteamAppId;
    private readonly HashSet<string> _guardedAppIdFiles = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
    );
    private readonly object _appIdSync = new();

    // Pending lists are only appended for knownThreadId != 0 ( the suspended
    // startup thread ) and consumed by Program after the fact - no practical
    // race today, but watch/debug injections run on background tasks, so this
    // cheap lock removes the latent hazard entirely.
    private readonly object _pendingSync = new();

    /// <summary>
    /// Loader-side readiness event for a directly launched SteamShim module
    /// ( see STEAMSHIM_READY_EVENT ). Zero for every other launch mode.
    /// </summary>
    public IntPtr ReadyEvent { get; set; }

    /// <summary>
    /// Gate that blocks the startup thread after an APC/hijack LoadLibrary until
    /// the bootstrap has completed. The target holds a duplicated handle; the
    /// loader signals this one after the deferred bootstrap. Zero otherwise.
    /// </summary>
    public IntPtr StartupGate { get; set; }

    /// <summary>
    /// Releases the startup thread of an APC/hijack injection and closes the
    /// loader-side gate handle. Safe to call when no gate exists.
    /// </summary>
    public void SignalStartupGate()
    {
        IntPtr gate = StartupGate;
        if (gate == IntPtr.Zero)
        {
            return;
        }

        StartupGate = IntPtr.Zero;
        Native.SetEvent(gate);
        Native.CloseHandle(gate);
    }

    // Modules already confirmed loaded. A cloaked module disappears from the
    // loader lists after its bootstrap; the confirmation must survive that.
    private readonly HashSet<string> _verified = new(StringComparer.OrdinalIgnoreCase);

    private static string VerifiedKey(int pid, string dllFile) =>
        $"{pid}:{(ProcessList.TryGetCreationTime(pid, out var created) ? created : 0)}:{dllFile}";

    private bool IsVerified(int pid, string dllFile)
    {
        lock (_verified)
        {
            return _verified.Contains(VerifiedKey(pid, dllFile));
        }
    }

    internal bool IsVerifiedModule(int pid, string dllFile) => IsVerified(pid, dllFile);

    private void MarkVerified(int pid, string dllFile)
    {
        lock (_verified)
        {
            // Drop stale entries for the same PID ( a recycled PID must not
            // inherit a verification ) and keep the cache bounded.
            var prefix = $"{pid}:";
            _verified.RemoveWhere(key => key.StartsWith(prefix, StringComparison.Ordinal));
            _verified.Add(VerifiedKey(pid, dllFile));
            if (_verified.Count > 8192)
                _verified.Clear();
        }
    }

    private bool UsesReadyHandshake(string dllFile) =>
        ReadyEvent != IntPtr.Zero
        && string.Equals(dllFile, "SteamShim.dll", StringComparison.OrdinalIgnoreCase);

    private bool WaitForReady(int timeoutMs)
    {
        if (ReadyEvent == IntPtr.Zero)
        {
            return false;
        }

        return Native.WaitForSingleObject(ReadyEvent, (uint)timeoutMs) == 0;
    }

    private void EnsureHiddenMap(int pid)
    {
        if (_hiddenIniText is null)
        {
            return;
        }

        lock (_hiddenMapsSync)
        {
            if (_hiddenMaps.ContainsKey(pid))
            {
                return;
            }

            _hiddenMaps[pid] = IniMap.CreateForProcess(pid, _hiddenIniText);
            _log.Detail($"HideModule: per-process configuration mapping created for PID {pid}.");
        }
    }

    private void ReleaseHiddenMap(int pid)
    {
        IniMap? map;
        lock (_hiddenMapsSync)
        {
            if (!_hiddenMaps.Remove(pid, out map))
            {
                return;
            }
        }

        map.Dispose();
        _log.Detail($"HideModule: per-process configuration mapping for PID {pid} released.");
    }

    // The shim marks the per-process mapping consumed as soon as it has read
    // its configuration. Wait ( bounded ) for that handshake so the loader can
    // release the mapping even when no bootstrap export confirms initialization
    // ( Bootstrap=off, missing export or a deferred path ).
    private void WaitAndReleaseHiddenMap(int pid)
    {
        IniMap? map;
        lock (_hiddenMapsSync)
        {
            if (!_hiddenMaps.TryGetValue(pid, out map))
                return;
        }

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!map.IsConsumed && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
        if (!map.IsConsumed)
        {
            _log.Detail(
                $"HideModule: per-process configuration mapping for PID {pid} was not marked consumed before release."
            );
        }
        ReleaseHiddenMap(pid);
    }

    public InjectionService(
        Logger log,
        IReadOnlyList<string> dllAbsPaths,
        InjectionMethod method,
        string bootstrapName,
        string? iniPath,
        string? iniMapName,
        string? logFile = null,
        string? hiddenIniText = null,
        bool guardSteamAppId = false
    )
    {
        _log = log;
        _dllPaths = dllAbsPaths;
        _bootstrapName = bootstrapName;
        _iniPath = iniPath;
        _iniMapName = iniMapName;
        _logFile = logFile;
        _hiddenIniText = hiddenIniText;
        _guardSteamAppId = guardSteamAppId;
        Method = method;
    }

    public void Dispose()
    {
        string[] files;
        lock (_appIdSync)
        {
            if (_guardedAppIdFiles.Count == 0)
                return;
            files = _guardedAppIdFiles.ToArray();
            _guardedAppIdFiles.Clear();
        }
        foreach (string file in files)
        {
            SteamAppIdFile.TryMoveBack(file, _log);
        }
    }

    // A child process in another directory may ship its own steam_appid.txt:
    // guard it like the root target before injection ( restored when this
    // loader instance ends, i.e. after all watched/debugged processes exited ).
    private void GuardProcessAppId(int pid)
    {
        if (!_guardSteamAppId)
            return;
        string? image = ProcessList.GetImagePath(pid);
        if (string.IsNullOrEmpty(image))
            return;
        string? dir = Path.GetDirectoryName(image);
        if (string.IsNullOrEmpty(dir))
            return;
        string file = Path.Combine(dir, SteamAppIdFile.FileName);
        lock (_appIdSync)
        {
            if (_guardedAppIdFiles.Contains(file) || !File.Exists(file))
                return;
        }
        if (SteamAppIdFile.TryMoveAway(file, _log))
        {
            lock (_appIdSync)
            {
                _guardedAppIdFiles.Add(file);
            }
        }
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

    public bool HasPendingApcCleanup
    {
        get
        {
            lock (_pendingSync)
            {
                return _pendingApcWait.Count > 0;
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
        _bootstrapName.Length > 0 && !_bootstrapName.Equals("off", StringComparison.OrdinalIgnoreCase);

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
    ) => TryInjectPid(pid, procName, knownHandle, knownThreadId, verify, out _);

    public bool TryInjectPid(
        int pid,
        string procName,
        IntPtr knownHandle,
        uint knownThreadId,
        bool verify,
        out IReadOnlyList<string> injectableDlls
    )
    {
        injectableDlls = Array.Empty<string>();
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
            injectableDlls = injectable;
            GuardProcessAppId(pid);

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

            bool injectsShim = injectable.Any(d =>
                string.Equals(Path.GetFileName(d), "SteamShim.dll", StringComparison.OrdinalIgnoreCase)
            );
            if (injectsShim)
            {
                try
                {
                    EnsureHiddenMap(pid);
                }
                catch (Exception error)
                    when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _log.Error(
                        $"HideModule: the per-process configuration mapping for PID {pid} could not "
                            + $"be created: {error.Message}"
                    );
                    return false;
                }
            }

            // apc/hijack on the suspended startup thread load the module only
            // after ResumeThread, so the game thread can reach Steam init
            // before the shim has installed its hooks. Queue a wait stub after
            // the load ( or in the hijack stub ) that blocks the startup thread
            // on this gate until the deferred bootstrap in RunPendingBootstrap
            // has completed. Real games validate the timing much harder than
            // the demo did: without the gate they can initialize Steam before
            // the bootstrap and give up permanently.
            // 3) Direct injection: every DLL in turn; a single failure does not
            //    abort the rest, the result is true only if ALL of them worked.
            bool allOk = true;
            bool holdHiddenMap = false;
            bool releaseHiddenMap = false;
            bool deferredHiddenMap = false;
            foreach (string dllAbs in injectable)
            {
                string dllFile = Path.GetFileName(dllAbs);
                bool isShim = string.Equals(dllFile, "SteamShim.dll", StringComparison.OrdinalIgnoreCase);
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
                        out Injector.HijackCleanup? hijack,
                        out IntPtr startupGateLoader,
                        out IntPtr apcPathBlock,
                        out Injector.ApcCleanup? apcWait
                    )
                )
                {
                    _log.Warn($"Injecting '{dllFile}' into '{procName}' (PID {pid}) failed: {err}");
                    allOk = false;
                    if (isShim)
                    {
                        releaseHiddenMap = true;
                    }
                    continue;
                }
                if (startupGateLoader != IntPtr.Zero)
                {
                    StartupGate = startupGateLoader;
                }

                // SteamShim.dll bootstraps itself through its module initializer
                // when the loader announces a direct launch ( see
                // STEAMSHIM_READY_EVENT ). The module is already cloaked at that
                // point, so an export lookup over the loader lists is neither
                // needed nor possible - readiness replaces it.
                bool selfBootstrap = UsesReadyHandshake(dllFile);
                // apc/hijack on the suspended startup thread load the module only
                // after ResumeThread: their bootstrap/verification is deferred,
                // independent of the bootstrap option.
                bool deferredLoad =
                    knownThreadId != 0
                    && (usedMethod == InjectionMethod.Apc || usedMethod == InjectionMethod.Hijack);
                // Classic APC on a RUNNING thread reports success already at
                // enqueueing - the call runs only at the next alertable wait.
                bool apcUncertain = usedMethod == InjectionMethod.Apc && knownThreadId == 0 && label != null;
                // Running-thread APCs execute asynchronously: give verification
                // a longer adaptive window ( 5 s instead of ~600 ms ).
                int verifyAttempts = apcUncertain ? 50 : 6;
                string basis = moduleBase != IntPtr.Zero ? $" (base 0x{moduleBase:X})" : "";
                if (deferredLoad)
                {
                    if (isShim)
                    {
                        holdHiddenMap = true;
                        deferredHiddenMap = true;
                    }
                    if (apcWait is not null)
                    {
                        lock (_pendingSync)
                        {
                            _pendingApcWait.Add(new PendingApcWait { Pid = pid, Cleanup = apcWait });
                        }
                    }
                    lock (_pendingSync)
                    {
                        _pendingBootstrap.Add(
                            new PendingBootstrap
                            {
                                Pid = pid,
                                ProcName = procName,
                                DllAbsPath = dllAbs,
                                DllFile = dllFile,
                                Label = label ?? Injector.MethodToName(usedMethod),
                                RemotePath = usedMethod == InjectionMethod.Apc ? apcPathBlock : IntPtr.Zero,
                                SelfBootstrap = selfBootstrap,
                            }
                        );
                    }
                    _log.Info(
                        $"Queued: '{procName}' (PID {pid}) -> {dllFile} via {label}{basis} "
                            + (
                                selfBootstrap
                                    ? "- module-initializer bootstrap pending until the thread starts ( verification pending )."
                                    : "- load pending until the thread starts ( verification pending )."
                            )
                    );
                }
                else
                {
                    string? boot = null;
                    bool selfBootstrapReady = false;
                    if (selfBootstrap)
                    {
                        // The module initializer runs as soon as the module is
                        // loaded. Waiting here is the barrier that used to be
                        // the explicit SteamShim_Attach call: the game must not
                        // start before the shim is initialized and cloaked.
                        if (WaitForReady(15000))
                        {
                            selfBootstrapReady = true;
                            MarkVerified(pid, dllFile);
                            _log.Info(
                                $"Bootstrap: '{dllFile}' module-initializer completed in the target (PID {pid})."
                            );
                        }
                        else
                        {
                            _log.Error(
                                $"Bootstrap: '{dllFile}' module initializer did not report readiness within 15 s - the injection failed."
                            );
                            allOk = false;
                        }

                        if (
                            (verify || apcUncertain)
                            && !IsVerified(pid, dllFile)
                            && !VerifyModule(pid, dllFile, attempts: verifyAttempts)
                        )
                        {
                            allOk = false;
                        }
                    }
                    else
                    {
                        // Verify BEFORE the explicit bootstrap: with HideModule the
                        // attach call cloaks the module, which would hide it from a
                        // later module-list check.
                        if ((verify || apcUncertain) && !VerifyModule(pid, dllFile, attempts: verifyAttempts))
                        {
                            allOk = false;
                        }

                        if (BootstrapEnabled())
                        {
                            boot = Injector.TryCallBootstrap(
                                hProcess,
                                pid,
                                dllAbs,
                                dllFile,
                                _bootstrapName,
                                _log
                            );
                            // A completed bootstrap is also a load confirmation:
                            // with HideModule the attach call hides the module
                            // from the later verification round.
                            if (boot != null)
                            {
                                MarkVerified(pid, dllFile);
                            }
                        }
                    }

                    if (isShim)
                    {
                        // Deferred entries keep the map until their readiness
                        // handshake has completed in RunPendingBootstrap.
                        if (selfBootstrap)
                        {
                            if (selfBootstrapReady)
                            {
                                releaseHiddenMap = true;
                            }
                            else
                            {
                                holdHiddenMap = true;
                            }
                        }
                        else if (boot is not null)
                        {
                            releaseHiddenMap = true;
                        }
                        else
                        {
                            holdHiddenMap = true;
                        }
                    }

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

                if (apcUncertain)
                {
                    _log.Warn(
                        $"The APC for '{procName}' (PID {pid}) was only QUEUED - its execution is "
                            + "asynchronous and not guaranteed (see the verification result)."
                    );
                }

                // The deferred (apc/hijack) verification runs after ResumeThread
                // in RunPendingBootstrap; a verification failure makes the
                // injection a FAILURE ( exit 4 ).
            }
            if (!deferredHiddenMap && (releaseHiddenMap || holdHiddenMap || !allOk))
            {
                WaitAndReleaseHiddenMap(pid);
            }
            else if (!allOk)
            {
                ReleaseHiddenMap(pid);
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
    public bool RunPendingBootstrap(IntPtr hProcess, int pid)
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

        bool allOk = true;
        foreach (PendingBootstrap b in entries)
        {
            bool loaded = false;
            if (b.SelfBootstrap)
            {
                // No export lookup: the module is cloaked from its first
                // instruction and the module initializer reports through the
                // readiness event once it has initialized the shim.
                if (WaitForReady(15000))
                {
                    MarkVerified(pid, b.DllFile);
                    loaded = true;
                    _log.Info(
                        $"Bootstrap: '{b.DllFile}' module-initializer completed in the target (PID {pid})."
                    );
                }
                else
                {
                    _log.Error(
                        $"Bootstrap: '{b.DllFile}' module initializer did not report readiness within 15 s - the injection failed."
                    );
                }
            }
            else
            {
                IntPtr baseAddress = IntPtr.Zero;
                for (
                    int waited = 0;
                    waited < 7500 && !ProcessList.TryGetModuleBase(pid, b.DllFile, out baseAddress);
                    waited++
                )
                {
                    // Tight polling: the game may scan its loader lists right after
                    // the startup thread resumes ( apc/hijack ). A 100 ms poll used
                    // to let that first scan win before the attach could cloak.
                    Thread.Sleep(2);
                }
                if (baseAddress == IntPtr.Zero)
                {
                    _log.Error(
                        $"Bootstrap: '{b.DllFile}' was not loaded in PID {pid} even after 15 s "
                            + "- the injection failed."
                    );
                }
                else
                {
                    // The module was found in the loader list: that is the load
                    // confirmation ( later the attach call may cloak it away ).
                    MarkVerified(pid, b.DllFile);
                    loaded = true;
                    _log.Detail(
                        $"Bootstrap: '{b.DllFile}' is loaded in PID {pid} - running the bootstrap ..."
                    );
                    if (BootstrapEnabled())
                    {
                        var bootstrap = Injector.TryCallBootstrap(
                            hProcess,
                            pid,
                            b.DllAbsPath,
                            b.DllFile,
                            _bootstrapName,
                            _log
                        );
                        // A missing/disabled export is logged as skipped by
                        // TryCallBootstrap; only the module load itself decides
                        // success here.
                        _ = bootstrap;
                    }
                }
            }

            if (loaded)
            {
                if (b.RemotePath != IntPtr.Zero)
                {
                    // The module has demonstrably loaded: the queued APC has
                    // consumed the UTF-16 path block.
                    Native.VirtualFreeEx(hProcess, b.RemotePath, UIntPtr.Zero, Native.MEM_RELEASE);
                }
                _log.Info(
                    $"Injected: '{b.ProcName}' (PID {pid}) -> {b.DllFile} via {b.Label} (verified after resume)."
                );
            }
            else
            {
                allOk = false;
            }
        }

        // All deferred entries for this PID have completed (or were dropped);
        // the per-process configuration map is released once the shim has
        // acknowledged reading it ( bounded wait ).
        WaitAndReleaseHiddenMap(pid);
        return allOk;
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

    public void RunPendingApcCleanup(IntPtr hProcess, int pid)
    {
        PendingApcWait[] entries;
        lock (_pendingSync)
        {
            entries = _pendingApcWait.Where(w => w.Pid == pid).ToArray();
            foreach (PendingApcWait wait in entries)
            {
                _pendingApcWait.Remove(wait);
            }
        }
        foreach (PendingApcWait wait in entries)
        {
            Injector.TryCompleteApcWaitCleanup(hProcess, wait.Cleanup, _log, 5000);
        }
    }

    private static PeMachine? GetArchByPid(int pid)
    {
        string? img = ProcessList.GetImagePath(pid);
        return img is null ? null : PeInfo.TryReadMachine(img);
    }
}
