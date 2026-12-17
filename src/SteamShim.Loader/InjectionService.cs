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

        // Loader-side startup-gate event for THIS DLL ( apc/hijack on the
        // suspended startup thread ). The target thread blocks on the duplicated
        // handle after LoadLibraryW until this entry's bootstrap completed.
        public IntPtr StartupGate;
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
        long created = ProcessList.TryGetCreationTime(pid, out long c) ? c : 0;
        lock (_verified)
        {
            // Drop stale entries for the same PID only when they belong to a
            // DIFFERENT process instance ( different creation time ): other
            // DLLs verified for the current instance must survive.
            var prefix = $"{pid}:";
            string currentPrefix = $"{pid}:{created}:";
            _verified.RemoveWhere(key =>
                key.StartsWith(prefix, StringComparison.Ordinal)
                && !key.StartsWith(currentPrefix, StringComparison.Ordinal)
            );
            _verified.Add($"{currentPrefix}{dllFile}");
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

    // The debug loop injects the root itself and never routes it through
    // TryInjectPid, so Program must create the per-process configuration map
    // before the shim's module initializer reads it.
    internal void EnsureHiddenMapFor(int pid) => EnsureHiddenMap(pid);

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
    //
    // The shim's module-initializer fallback waits 2 s before it reads the
    // mapping, so the consumption wait must cover that grace period. Only a
    // CONFIRMED consumption releases the mapping; on timeout the mapping is
    // kept until loader exit rather than pulled away from under the shim.
    private const int SelfBootstrapGraceMs = 2000;
    private const int HiddenMapConsumptionMarginMs = 3000;

    private static bool ShimCanSelfBootstrap() =>
        IntPtr.Size == 8
        && !(Environment.GetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP") is "1" or "true");

    private void WaitAndReleaseHiddenMap(int pid, bool waitForConsumption)
    {
        IniMap? map;
        lock (_hiddenMapsSync)
        {
            if (!_hiddenMaps.TryGetValue(pid, out map))
                return;
        }

        if (!map.IsConsumed && waitForConsumption)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            int budget = SelfBootstrapGraceMs + HiddenMapConsumptionMarginMs;
            while (!map.IsConsumed && waited.ElapsedMilliseconds < budget)
            {
                Thread.Sleep(10);
            }
            if (!map.IsConsumed)
            {
                _log.Detail(
                    $"HideModule: per-process configuration mapping for PID {pid} was not marked consumed "
                        + $"within {waited.ElapsedMilliseconds} ms - keeping it alive until the loader exits."
                );
                return;
            }
            _log.Detail(
                $"HideModule: per-process configuration mapping for PID {pid} was consumed after "
                    + $"{waited.ElapsedMilliseconds} ms."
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
        PendingBootstrap[] pending;
        lock (_pendingSync)
        {
            pending = _pendingBootstrap.ToArray();
            _pendingBootstrap.Clear();
            _pendingApcWait.Clear();
            _pendingHijack.Clear();
        }
        foreach (PendingBootstrap entry in pending)
        {
            // Never leave the target's startup thread parked on a gate whose
            // loader-side handle is about to disappear.
            ReleaseStartupGate(entry);
        }
        lock (_hiddenMapsSync)
        {
            foreach (IniMap map in _hiddenMaps.Values)
            {
                map.Dispose();
            }
            _hiddenMaps.Clear();
        }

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
    /// layout keeps it beside us as 'SteamShim.Loader.x86.exe'. The running
    /// executable itself is never returned ( in the release layout a missing
    /// x64 sibling would otherwise resolve to the x86 loader itself and cause
    /// a self-delegation chain ); the first existing NON-self candidate wins.
    /// If none exists, the first expected non-self candidate is returned so
    /// the caller can report the missing sibling.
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

        string? own = CanonicalPath(exe);
        var usable = new List<string>(candidates.Length);
        foreach (string candidate in candidates)
        {
            string? canonical = CanonicalPath(candidate);
            if (
                own is not null
                && canonical is not null
                && string.Equals(canonical, own, StringComparison.OrdinalIgnoreCase)
            )
            {
                continue;
            }
            usable.Add(candidate);
        }
        if (usable.Count == 0)
        {
            return candidates[0];
        }
        foreach (string candidate in usable)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return usable[0];
    }

    private static string? CanonicalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            string full = Path.GetFullPath(path);
            // Resolve symlinks/hardlink aliases when possible so a link to the
            // running loader is excluded as well.
            try
            {
                FileSystemInfo? target = File.ResolveLinkTarget(full, returnFinalTarget: true);
                return target is null ? full : Path.GetFullPath(target.FullName);
            }
            catch
            {
                return full;
            }
        }
        catch
        {
            return null;
        }
    }

    // Bitness delegation is only ever one level deep in a correct layout. The
    // environment marker survives into children so a broken layout ( or a
    // manually crafted loop ) cannot spawn an unbounded loader chain.
    public const int MaxDelegationDepth = 4;
    public const string DelegationDepthVariable = "STEAMSHIM_DELEGATION_DEPTH";

    public static int DelegationDepth
    {
        get
        {
            string? raw = Environment.GetEnvironmentVariable(DelegationDepthVariable);
            return int.TryParse(raw, out int depth) && depth > 0 ? depth : 0;
        }
    }

    public static string NextDelegationDepth() =>
        Math.Min(DelegationDepth + 1, MaxDelegationDepth)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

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
            bool shimMayConsume = false;
            bool shimTarget = injectable.Any(d =>
                string.Equals(Path.GetFileName(d), "SteamShim.dll", StringComparison.OrdinalIgnoreCase)
            );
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
                                StartupGate = startupGateLoader,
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
                    BootstrapResult boot = new(BootstrapStatus.Disabled, _bootstrapName, 0);
                    bool selfBootstrapReady = false;
                    bool dllOk = true;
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
                            dllOk = false;
                            allOk = false;
                        }

                        if (
                            (verify || apcUncertain)
                            && !IsVerified(pid, dllFile)
                            && !VerifyModule(pid, dllFile, attempts: verifyAttempts)
                        )
                        {
                            dllOk = false;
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
                            dllOk = false;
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
                            bool required = Injector.BootstrapRequired(dllFile, _bootstrapName);
                            // A completed bootstrap is also a load confirmation:
                            // with HideModule the attach call hides the module
                            // from the later verification round.
                            if (boot.Succeeded)
                            {
                                MarkVerified(pid, dllFile);
                            }
                            else if (boot.Failed(required))
                            {
                                _log.Error(
                                    $"Bootstrap: '{dllFile}' failed ({boot.Status}) - the injection failed."
                                );
                                dllOk = false;
                                allOk = false;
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
                        else if (boot.Status == BootstrapStatus.Success)
                        {
                            releaseHiddenMap = true;
                        }
                        else
                        {
                            holdHiddenMap = true;
                            // x64 shims still have the module-initializer
                            // fallback ( 2 s grace ): wait for its consumption
                            // handshake before releasing the mapping.
                            if (ShimCanSelfBootstrap())
                            {
                                shimMayConsume = true;
                            }
                        }
                    }

                    if (dllOk)
                    {
                        string bootNote = boot.Succeeded ? $" + Bootstrap({boot.ExportName})" : "";
                        _log.Info(
                            $"Injected: '{procName}' (PID {pid}) -> {dllFile} via {label}{basis}{bootNote}."
                        );
                    }
                }

                // A startup gate is only handed out for deferred APC/hijack
                // injections. Should one arrive for a non-deferred path, close
                // it immediately instead of leaking the loader handle.
                if (!deferredLoad && startupGateLoader != IntPtr.Zero)
                {
                    Native.SetEvent(startupGateLoader);
                    Native.CloseHandle(startupGateLoader);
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
            if (!deferredHiddenMap && (releaseHiddenMap || holdHiddenMap || !allOk || shimMayConsume))
            {
                // For a hidden x64 shim, a successful custom bootstrap is not
                // proof that the shim has already read the per-process map:
                // only the consumed mark is. Wait for that handshake on every
                // successful path ( Bootstrap=off, missing/custom export ).
                WaitAndReleaseHiddenMap(
                    pid,
                    waitForConsumption: shimMayConsume || (shimTarget && allOk && ShimCanSelfBootstrap())
                );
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
    /// module is loaded only AFTER ResumeThread. Every entry owns its own
    /// startup-gate handle, which is signaled as soon as that entry's module
    /// has loaded and its bootstrap/readiness completed - that lets the target
    /// thread continue to the next APC or the next ( LIFO-nested ) hijack stub.
    /// The module wait is bounded by one real 15 s deadline ( + 50 ms polling )
    /// for the whole pending set, not by a toolhelp-snapshot iteration count.
    /// Entries for other PIDs stay in the list.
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
        bool shimLoaded = false;
        bool shimConsumed = false;
        var remaining = new List<PendingBootstrap>(entries);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        const int TimeoutMs = 15000;
        const int PollMs = 50;
        try
        {
            while (remaining.Count > 0)
            {
                bool progressed = false;
                for (int i = 0; i < remaining.Count; i++)
                {
                    PendingBootstrap b = remaining[i];
                    bool moduleLoaded = false;
                    bool entryOk = false;
                    BootstrapResult boot = new(BootstrapStatus.Disabled, _bootstrapName, 0);
                    if (b.SelfBootstrap)
                    {
                        // No export lookup: the module is cloaked from its first
                        // instruction and the module initializer reports through
                        // the readiness event once it has initialized the shim.
                        if (WaitForReady(0))
                        {
                            moduleLoaded = true;
                            entryOk = true;
                            MarkVerified(pid, b.DllFile);
                            _log.Info(
                                $"Bootstrap: '{b.DllFile}' module-initializer completed in the target (PID {pid})."
                            );
                        }
                    }
                    else if (
                        ProcessList.TryGetModuleBase(pid, b.DllFile, out IntPtr baseAddress)
                        && baseAddress != IntPtr.Zero
                    )
                    {
                        moduleLoaded = true;
                        entryOk = true;
                        // The module was found in the loader list: that is the load
                        // confirmation ( later the attach call may cloak it away ).
                        MarkVerified(pid, b.DllFile);
                        _log.Detail(
                            $"Bootstrap: '{b.DllFile}' is loaded in PID {pid} - running the bootstrap ..."
                        );
                        if (BootstrapEnabled())
                        {
                            boot = Injector.TryCallBootstrap(
                                hProcess,
                                pid,
                                b.DllAbsPath,
                                b.DllFile,
                                _bootstrapName,
                                _log
                            );
                            bool required = Injector.BootstrapRequired(b.DllFile, _bootstrapName);
                            if (boot.Succeeded)
                            {
                                MarkVerified(pid, b.DllFile);
                            }
                            else if (boot.Failed(required))
                            {
                                _log.Error(
                                    $"Bootstrap: '{b.DllFile}' failed ({boot.Status}) - the injection failed."
                                );
                                entryOk = false;
                            }
                        }
                    }
                    if (!moduleLoaded)
                    {
                        continue; // still waiting - let other entries make progress
                    }

                    if (entryOk)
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
                    if (string.Equals(b.DllFile, "SteamShim.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        shimLoaded = true;
                        if (b.SelfBootstrap || boot.Status == BootstrapStatus.Success)
                        {
                            shimConsumed = true;
                        }
                    }
                    ReleaseStartupGate(b);
                    remaining.RemoveAt(i);
                    i--;
                    progressed = true;
                }

                if (remaining.Count == 0)
                {
                    break;
                }
                if (!progressed)
                {
                    if (elapsed.ElapsedMilliseconds < TimeoutMs)
                    {
                        Thread.Sleep(PollMs);
                        continue;
                    }
                    double seconds = elapsed.Elapsed.TotalSeconds;
                    foreach (PendingBootstrap b in remaining)
                    {
                        if (b.SelfBootstrap)
                        {
                            _log.Error(
                                $"Bootstrap: '{b.DllFile}' module initializer did not report readiness within "
                                    + $"{seconds:0.0} s (limit {TimeoutMs / 1000} s) - the injection failed."
                            );
                        }
                        else
                        {
                            _log.Error(
                                $"Bootstrap: '{b.DllFile}' was not loaded in PID {pid} within {seconds:0.0} s "
                                    + $"(limit {TimeoutMs / 1000} s) - the injection failed."
                            );
                        }
                        allOk = false;
                        ReleaseStartupGate(b);
                    }
                    remaining.Clear();
                    break;
                }
            }
        }
        finally
        {
            // An exception before an entry was signaled must not leave its
            // loader-side gate handle open ( the target would wait for the full
            // 20 s stub timeout and the handle would leak ).
            foreach (PendingBootstrap b in remaining)
            {
                ReleaseStartupGate(b);
            }
        }

        // All deferred entries for this PID have completed (or timed out). Keep
        // the per-process configuration mapping while the x64 shim's
        // module-initializer fallback may still be about to read it; release it
        // only after a confirmed consumption ( bounded wait ).
        WaitAndReleaseHiddenMap(
            pid,
            waitForConsumption: shimLoaded && !shimConsumed && ShimCanSelfBootstrap()
        );
        return allOk;
    }

    private void ReleaseStartupGate(PendingBootstrap entry)
    {
        IntPtr gate = entry.StartupGate;
        if (gate == IntPtr.Zero)
        {
            return;
        }
        entry.StartupGate = IntPtr.Zero;
        Native.SetEvent(gate);
        Native.CloseHandle(gate);
        _log.Detail($"Startup gate for '{entry.DllFile}' (PID {entry.Pid}) was signaled and closed.");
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
