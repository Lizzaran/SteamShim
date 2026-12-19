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

        // Deferred ( suspended-start ) APC/hijack identity baseline: captured
        // for the EXACT injected path BEFORE the load was queued. Only a NEW
        // module instance at that path AND the completion marker of the
        // queued call prove the queued load; a pre-existing same-named module
        // ( main EXE/import ) from another directory, the pre-existing instance
        // at the same path, or a target self-load / late auto-stage load that
        // appeared before the queued call completed must neither count as load
        // success nor let the path block be released while the queued APC may
        // still read it.
        public IntPtr BaselineBase;
        public bool BaselineKnown;

        // The module initializer bootstraps itself and reports through the
        // loader's readiness event; no export lookup (which needs the loader
        // lists) is possible for this entry.
        public bool SelfBootstrap;

        // Loader-side startup-gate event for THIS DLL ( apc/hijack on the
        // suspended startup thread ). The target thread blocks on the duplicated
        // handle after LoadLibraryW until this entry's bootstrap completed.
        public IntPtr StartupGate;

        // Method that queued the deferred load ( APC or hijack ). The completion
        // marker of the queued call is required before the entry may be
        // accepted and its path block released.
        public InjectionMethod Method;

        // In-target completion stub of the queued startup APC. The flag is set
        // only after the queued APC's LoadLibraryW returned; a new module
        // instance at the exact path that appeared independently ( target
        // self-load, an earlier loadlib/nt stage that loaded late ) never
        // counts before this completion.
        public Injector.ApcCleanup? ApcLoadCleanup;

        // Completion flag of the queued hijack stub. The stub sets it right
        // after its LoadLibraryW returned, before the optional startup gate.
        public Injector.HijackCleanup? HijackCompletion;

        // Avoids repeating the "module visible but completion marker missing"
        // detail line on every 50 ms poll.
        public bool CompletionWaitLogged;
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
    private readonly HashSet<int> _hiddenMapMonitors = new();
    private readonly Dictionary<int, PendingErrorMode> _pendingErrorModes = new();
    private readonly object _pendingErrorModesSync = new();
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

    // Previous target error mode captured for a deferred ( suspended-start
    // APC / hijack ) load. It is restored after RunPendingBootstrap observed the
    // load / bootstrap, or from Dispose if that path is never reached.
    private readonly record struct PendingErrorMode(Injector.TargetErrorMode State, long CreationTime);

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

    internal bool IsVerified(int pid, string dllFile)
    {
        lock (_verified)
        {
            return _verified.Contains(VerifiedKey(pid, dllFile));
        }
    }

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

            // Test-only hook: lets the E2E suite deterministically collide the
            // per-process mapping with a pre-created one ( the real name is
            // derived from the target PID and therefore not predictable before
            // CreateProcess ). It never relaxes the trust policy.
            string? testName = LoaderTestHooks.Get("STEAMSHIM_LOADER_TEST_HIDDEN_MAP_NAME");
            _hiddenMaps[pid] = string.IsNullOrEmpty(testName)
                ? IniMap.CreateForProcess(pid, _hiddenIniText)
                : IniMap.Create(testName, _hiddenIniText);
            _log.Detail($"HideModule: per-process configuration mapping created for PID {pid}.");
        }
    }

    internal bool HiddenMapEnabled => _hiddenIniText is not null;

    /// <summary>
    /// Error-handled variant used by the debug loop ( root and children ):
    /// a failed per-process mapping must never escape as an unhandled
    /// exception ( the old debug-root path ended in exit 99 with an
    /// uncontrolled debuggee ). The caller decides how to terminate the
    /// affected target; the process is never left half-initialized.
    /// </summary>
    internal bool TryEnsureHiddenMapFor(int pid, out string? error)
    {
        try
        {
            EnsureHiddenMap(pid);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            _log.Error(
                $"HideModule: the per-process configuration mapping for PID {pid} could not be created: "
                    + ex.Message
            );
            error = ex.Message;
            return false;
        }
    }

    internal void ReleaseHiddenMap(int pid)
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

    // Debug path only: the debug loop keeps the target alive after the
    // injection and used to hold the per-process configuration mapping until
    // EXIT_PROCESS - for a long-running game that means the named section stays
    // open for the whole process lifetime. This monitor releases the mapping as
    // soon as the shim itself marked it consumed ( the shim writes the consumed
    // byte only after it has read the complete configuration ). It never
    // removes a mapping before that mark, and it checks the map and removes it
    // under the same lock so ReleaseHiddenMap / Dispose / EXIT_PROCESS cannot
    // dispose a map while the monitor is reading it. If the shim never consumes
    // it ( injection failed, target not injected ) the mapping still goes away
    // with EXIT_PROCESS or Dispose.
    private const int HiddenMapMonitorPollMs = 20;

    internal void BeginHiddenMapReleaseMonitor(int pid)
    {
        lock (_hiddenMapsSync)
        {
            if (!_hiddenMaps.ContainsKey(pid) || !_hiddenMapMonitors.Add(pid))
            {
                return;
            }
        }
        _ = Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    IniMap? consumedMap;
                    lock (_hiddenMapsSync)
                    {
                        if (!_hiddenMaps.TryGetValue(pid, out IniMap? map))
                        {
                            _hiddenMapMonitors.Remove(pid);
                            return;
                        }
                        if (!map.IsConsumed)
                        {
                            consumedMap = null;
                        }
                        else
                        {
                            _hiddenMaps.Remove(pid);
                            _hiddenMapMonitors.Remove(pid);
                            consumedMap = map;
                        }
                    }
                    if (consumedMap is not null)
                    {
                        consumedMap.Dispose();
                        _log.Detail(
                            $"HideModule: per-process configuration mapping for PID {pid} was released "
                                + "after the shim marked it consumed."
                        );
                        return;
                    }
                    Thread.Sleep(HiddenMapMonitorPollMs);
                }
            }
            catch (Exception ex)
            {
                _log.Detail($"HideModule: consumption monitor for PID {pid} stopped: {ex.Message}");
                lock (_hiddenMapsSync)
                {
                    _hiddenMapMonitors.Remove(pid);
                }
            }
        });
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

    // A deferred ( suspended-start APC / hijack ) load runs only after
    // ResumeThread, which is after TryInjectPid returned. The previous target
    // error mode therefore travels with the pending bootstrap and is restored
    // in RunPendingBootstrap once the load/bootstrap actually completed. If that
    // path is never reached ( unexpected exception, loader teardown ) Dispose
    // makes a last bounded attempt using the process identity captured here.
    private void StoreDeferredErrorMode(int pid, Injector.TargetErrorMode state)
    {
        if (!state.Suppressed)
        {
            return;
        }
        long created = ProcessList.TryGetCreationTime(pid, out long c) ? c : 0;
        lock (_pendingErrorModesSync)
        {
            _pendingErrorModes[pid] = new PendingErrorMode(state, created);
        }
    }

    private void RestoreDeferredErrorMode(IntPtr hProcess, int pid)
    {
        PendingErrorMode pending;
        lock (_pendingErrorModesSync)
        {
            if (!_pendingErrorModes.Remove(pid, out pending))
            {
                return;
            }
        }
        Injector.RestoreTargetErrorMode(hProcess, pending.State, _log);
    }

    private void RestorePendingErrorModesOnDispose()
    {
        KeyValuePair<int, PendingErrorMode>[] pending;
        lock (_pendingErrorModesSync)
        {
            if (_pendingErrorModes.Count == 0)
            {
                return;
            }
            pending = _pendingErrorModes.ToArray();
            _pendingErrorModes.Clear();
        }
        foreach (KeyValuePair<int, PendingErrorMode> entry in pending)
        {
            IntPtr hProcess = Native.OpenProcess(ProcessList.InjectRights, false, (uint)entry.Key);
            if (hProcess == IntPtr.Zero)
            {
                continue;
            }
            try
            {
                if (
                    ProcessList.TryGetCreationTime(hProcess, out long created)
                    && (entry.Value.CreationTime == 0 || created == entry.Value.CreationTime)
                )
                {
                    Injector.RestoreTargetErrorMode(hProcess, entry.Value.State, _log);
                }
            }
            finally
            {
                Native.CloseHandle(hProcess);
            }
        }
    }

    // Bounded wait for the completion flags of EVERY running-thread APC stub
    // queued in this target pass ( 3 s ). The process-wide error mode must stay
    // suppressed until all queued loads returned from LoadLibraryW, so a later
    // DLL's load never runs under the restored 'Bad Image' dialog mode. A stub
    // that does not complete inside this window is NOT treated as absent: the
    // loader keeps the suppression and hands the restore to the target-side
    // completion guard, which restores only after the last queued load.
    private const int ApcCompletionWaitMs = 3000;

    // Extra bounded window in which the loader still polls for the late
    // completions so it can clean the stubs itself. If it expires, the target
    // side guard remains responsible for the restore and the stubs stay mapped
    // until the target exits ( they are never freed under a pending call ).
    private const int ApcDeferredCleanupWaitMs = 20000;

    private static int CountPendingApcStubs(IntPtr hProcess, IReadOnlyList<Injector.ApcCleanup> stubs)
    {
        int pending = 0;
        foreach (Injector.ApcCleanup stub in stubs)
        {
            if (!Injector.IsApcStubComplete(hProcess, stub))
            {
                pending++;
            }
        }
        return pending;
    }

    private static int WaitForQueuedApcCompletions(
        IntPtr hProcess,
        IReadOnlyList<Injector.ApcCleanup> stubs,
        int timeoutMs
    )
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        int pending;
        while (true)
        {
            pending = CountPendingApcStubs(hProcess, stubs);
            if (pending == 0 || waited.ElapsedMilliseconds >= timeoutMs)
            {
                return pending;
            }
            Thread.Sleep(25);
        }
    }

    // Polls a late completion until the deadline. Returns false when the target
    // exited first or the window expired; the caller then leaves the stubs and
    // the target-side restore in place.
    private const uint StillActiveExitCode = 259;

    private static bool TargetExited(IntPtr hProcess) =>
        Native.GetExitCodeProcess(hProcess, out uint exitCode) && exitCode != StillActiveExitCode;

    private static bool WaitForDeferredApcCleanup(
        IntPtr hProcess,
        IReadOnlyList<Injector.ApcCleanup> stubs,
        int timeoutMs
    )
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (CountPendingApcStubs(hProcess, stubs) == 0)
            {
                return true;
            }
            if (TargetExited(hProcess))
            {
                return false;
            }
            if (waited.ElapsedMilliseconds >= timeoutMs)
            {
                return false;
            }
            Thread.Sleep(25);
        }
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
            _hiddenMapMonitors.Clear();
        }
        // A deferred load handoff that never reached RunPendingBootstrap must not
        // leave the target's hard-error mode suppressed silently.
        RestorePendingErrorModesOnDispose();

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
    private void GuardProcessAppId(IntPtr hProcess)
    {
        if (!_guardSteamAppId)
            return;
        string? image = ProcessList.GetImagePath(hProcess);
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
        bool verify = true,
        long expectedCreationTime = 0
    ) => TryInjectPid(pid, procName, knownHandle, knownThreadId, verify, out _, expectedCreationTime);

    public bool TryInjectPid(
        int pid,
        string procName,
        IntPtr knownHandle,
        uint knownThreadId,
        bool verify,
        out IReadOnlyList<string> injectableDlls,
        long expectedCreationTime = 0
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
            // bind all later PID-based work to the process instance
            // now. A known handle already guarantees the instance; an
            // expected creation time ( passed by watch/debug/sibling code )
            // is verified on the handle before anything is injected.
            long targetCreationTime = 0;
            bool creationKnown = ProcessList.TryGetCreationTime(hProcess, out targetCreationTime);
            if (expectedCreationTime != 0 && (!creationKnown || targetCreationTime != expectedCreationTime))
            {
                _log.Warn(
                    $"Refusing to inject into '{procName}' (PID {pid}): the process creation time does not "
                        + $"match the expected identity (expected {expectedCreationTime}, actual "
                        + $"{(creationKnown ? targetCreationTime : 0)}) - the PID was reused."
                );
                return false;
            }
            if (expectedCreationTime != 0)
            {
                _log.Detail(
                    $"Process identity for '{procName}' (PID {pid}) verified (creation time "
                        + $"{targetCreationTime})."
                );
            }
            if (!creationKnown)
            {
                _log.Detail(
                    $"The creation time of '{procName}' (PID {pid}) could not be read - continuing with the "
                        + "already opened process handle (no identity can be passed to a sibling)."
                );
            }

            PeMachine? targetArch = ProcessList.GetArchByHandle(hProcess);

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
            GuardProcessAppId(hProcess);

            // 2) Target bitness does not match our own: inject the whole (filtered)
            //    list through the sibling loader - which decides again, DLL by DLL.
            //    The mixed-list case reaches this delegation now ( no 'allOk &&'
            //    short-circuit anymore ).
            if (
                injectable.Count > 0
                && Decide(PeInfo.TryReadMachine(injectable[0]), targetArch) == InjectMode.Sibling
            )
            {
                return TryInjectViaSibling(
                    pid,
                    procName,
                    injectable,
                    forX86: !SelfIs32,
                    verify,
                    expectedCreationTime: targetCreationTime
                );
            }

            bool injectsShim = injectable.Any(d =>
                string.Equals(Path.GetFileName(d), "SteamShim.dll", StringComparison.OrdinalIgnoreCase)
            );
            if (injectsShim)
            {
                if (!TryEnsureHiddenMapFor(pid, out _))
                {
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
            // Suppress the target's modal hard-error dialogs ONCE for the whole
            // per-process injection pass and capture the previous process-wide
            // error mode. It is restored after the load has actually finished:
            // synchronous loadlib/nt loads in the finally below, suspended-start
            // apc/hijack loads in RunPendingBootstrap, running-thread APC loads
            // only after every queued completion stub of the pass reported
            // LoadLibraryW returned. While any running-thread stub is still
            // outstanding the suppression stays active; the shared target-side
            // guard restores the captured mode after the last queued load, even
            // if the loader has already left its bounded wait. A single stub
            // must never restore the mode while later loads are pending.
            Injector.TargetErrorMode errorMode = Injector.SuppressTargetHardErrors(hProcess, _log);
            bool restoreErrorModeInFinally = errorMode.Suppressed;
            bool deferredErrorModeHandoff = false;
            var apcRestoreCleanups = new List<Injector.ApcCleanup>();
            Injector.ApcGuard? apcGuard = null;
            if (
                errorMode.Suppressed
                && knownThreadId == 0
                && (Method == InjectionMethod.Auto || Method == InjectionMethod.Apc)
            )
            {
                if (
                    !Injector.TryCreateApcGuard(
                        hProcess,
                        errorMode.PreviousMode,
                        out apcGuard,
                        out string? guardError
                    )
                )
                {
                    _log.Detail(
                        $"APC: target-side error-mode completion guard could not be prepared ({guardError}) - "
                            + "the loader keeps the captured mode suppressed on its own until every completion "
                            + "stub reported."
                    );
                    apcGuard = null;
                }
            }
            try
            {
                foreach (string dllAbs in injectable)
                {
                    string dllFile = Path.GetFileName(dllAbs);
                    bool isShim = string.Equals(dllFile, "SteamShim.dll", StringComparison.OrdinalIgnoreCase);
                    // Running-thread APC has no waitable handle: its path block
                    // may only be freed after the queued completion marker AND a
                    // matching module instance at the exact path. Capture the
                    // baseline before queueing the APC.
                    IntPtr apcBaselineBase = IntPtr.Zero;
                    bool apcBaselineKnown = false;
                    if (
                        knownThreadId == 0
                        && (Method == InjectionMethod.Auto || Method == InjectionMethod.Apc)
                    )
                    {
                        // the baseline is the identity of the EXACT injected
                        // file path, not of a same-named module from any directory.
                        ProcessList.TryGetModuleBaseByPathDetailed(
                            pid,
                            dllAbs,
                            out apcBaselineBase,
                            out apcBaselineKnown
                        );
                    }
                    // Deferred ( suspended-start ) APC/hijack loads run only after
                    // ResumeThread. Also capture the identity baseline of the EXACT
                    // injected path before the load is queued: a NEW module instance
                    // at that path plus the queued completion marker proves the
                    // queued load ( the self-bootstrap path uses the readiness
                    // handshake instead ).
                    IntPtr deferredBaselineBase = IntPtr.Zero;
                    bool deferredBaselineKnown = false;
                    if (
                        knownThreadId != 0
                        && (
                            Method == InjectionMethod.Auto
                            || Method == InjectionMethod.Apc
                            || Method == InjectionMethod.Hijack
                        )
                    )
                    {
                        ProcessList.TryGetModuleBaseByPathDetailed(
                            pid,
                            dllAbs,
                            out deferredBaselineBase,
                            out deferredBaselineKnown
                        );
                    }
                    if (
                        !Injector.TryInjectRemote(
                            hProcess,
                            pid,
                            knownThreadId,
                            dllAbs,
                            Method,
                            apcGuard,
                            _log,
                            out IntPtr moduleBase,
                            out InjectionMethod usedMethod,
                            out string? label,
                            out string? err,
                            out Injector.HijackCleanup? hijack,
                            out IntPtr startupGateLoader,
                            out IntPtr apcPathBlock,
                            out Injector.ApcCleanup? apcLoadCleanup,
                            out Injector.ApcCleanup? apcWaitCleanup,
                            out bool apcCompletionStub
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
                    if (apcLoadCleanup is not null && !deferredLoad)
                    {
                        // Running-thread APC completion stub: its memory is
                        // released once the stub demonstrably ran ( guarded by
                        // its completion flag ). The stub does not restore the
                        // error mode; the pass waits for ALL queued stubs before
                        // restoring the captured mode below.
                        apcRestoreCleanups.Add(apcLoadCleanup);
                    }
                    // Classic APC on a RUNNING thread reports success already at
                    // enqueueing - the call runs only at the next alertable wait.
                    bool apcUncertain =
                        usedMethod == InjectionMethod.Apc && knownThreadId == 0 && label != null;
                    // Running-thread APCs execute asynchronously: give verification
                    // a longer adaptive window ( 5 s instead of ~600 ms ).
                    int verifyAttempts = apcUncertain ? 50 : 6;
                    string basis = moduleBase != IntPtr.Zero ? $" (base 0x{moduleBase:X})" : "";
                    if (deferredLoad)
                    {
                        // The load itself runs only after ResumeThread; the captured
                        // error mode must stay suppressed until RunPendingBootstrap
                        // saw the load/bootstrap and restores it there.
                        deferredErrorModeHandoff = true;
                        if (isShim)
                        {
                            holdHiddenMap = true;
                            deferredHiddenMap = true;
                        }
                        if (apcWaitCleanup is not null)
                        {
                            lock (_pendingSync)
                            {
                                _pendingApcWait.Add(
                                    new PendingApcWait { Pid = pid, Cleanup = apcWaitCleanup }
                                );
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
                                    RemotePath =
                                        usedMethod == InjectionMethod.Apc ? apcPathBlock : IntPtr.Zero,
                                    BaselineBase = deferredBaselineBase,
                                    BaselineKnown = deferredBaselineKnown,
                                    SelfBootstrap = selfBootstrap,
                                    StartupGate = startupGateLoader,
                                    Method = usedMethod,
                                    ApcLoadCleanup =
                                        usedMethod == InjectionMethod.Apc ? apcLoadCleanup : null,
                                    HijackCompletion = usedMethod == InjectionMethod.Hijack ? hijack : null,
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
                        // Running-thread APC: has the queued call confirmed its
                        // completion and is the module listed at the exact path?
                        bool apcLoadConfirmed = false;
                        IntPtr apcConfirmedBase = IntPtr.Zero;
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

                            if (apcUncertain)
                            {
                                // A running-thread APC is asynchronous. Success
                                // requires the queued call's completion marker AND
                                // the module at the EXACT injected path; a
                                // same-named decoy never counts, and a target
                                // self-load that appeared before the queued call
                                // completed is not accepted on its own.
                                if (
                                    !VerifyRunningApcLoad(
                                        hProcess,
                                        pid,
                                        dllFile,
                                        dllAbs,
                                        apcBaselineBase,
                                        apcBaselineKnown,
                                        apcCompletionStub,
                                        apcLoadCleanup,
                                        attempts: verifyAttempts,
                                        out apcConfirmedBase,
                                        out apcLoadConfirmed
                                    )
                                )
                                {
                                    dllOk = false;
                                    allOk = false;
                                }
                            }
                            else if (
                                verify
                                && !(
                                    IsVerified(pid, dllFile)
                                    || VerifyModule(pid, dllFile, attempts: verifyAttempts)
                                )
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
                            if (apcUncertain)
                            {
                                if (
                                    !VerifyRunningApcLoad(
                                        hProcess,
                                        pid,
                                        dllFile,
                                        dllAbs,
                                        apcBaselineBase,
                                        apcBaselineKnown,
                                        apcCompletionStub,
                                        apcLoadCleanup,
                                        attempts: verifyAttempts,
                                        out apcConfirmedBase,
                                        out apcLoadConfirmed
                                    )
                                )
                                {
                                    dllOk = false;
                                    allOk = false;
                                }
                            }
                            else if (verify && !VerifyModule(pid, dllFile, attempts: verifyAttempts))
                            {
                                dllOk = false;
                                allOk = false;
                            }

                            // never call the bootstrap export of a bad
                            // module. For a running-thread APC the bootstrap only
                            // runs after the path identity was confirmed.
                            if (BootstrapEnabled() && (!apcUncertain || dllOk))
                            {
                                boot = Injector.TryCallBootstrap(
                                    hProcess,
                                    pid,
                                    dllAbs,
                                    dllFile,
                                    _bootstrapName,
                                    _log,
                                    knownModuleBase: apcConfirmedBase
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

                        // A running-thread APC's UTF-16 path block may only be
                        // freed after the queued call confirmed completion ( flag
                        // set after LoadLibraryW returned ) AND the module is
                        // listed at the exact injected path. A target self-load
                        // or a cached verification alone is NOT proof. Without
                        // both, retain the block: the APC may still run at a
                        // later alertable wait and would read a freed pointer.
                        if (!deferredLoad && usedMethod == InjectionMethod.Apc && apcPathBlock != IntPtr.Zero)
                        {
                            if (apcLoadConfirmed)
                            {
                                if (
                                    Native.VirtualFreeEx(
                                        hProcess,
                                        apcPathBlock,
                                        UIntPtr.Zero,
                                        Native.MEM_RELEASE
                                    )
                                )
                                {
                                    _log.Detail(
                                        $"Running-thread APC DLL path block (0x{apcPathBlock.ToInt64():X}) in PID {pid} "
                                            + "was released after the module load was confirmed."
                                    );
                                }
                                else
                                {
                                    _log.Warn(
                                        $"Running-thread APC DLL path block (0x{apcPathBlock.ToInt64():X}) in PID {pid} "
                                            + $"could not be released: {Injector.Describe(Injector.Err(), "VirtualFreeEx")} "
                                            + "- retained."
                                    );
                                }
                            }
                            else
                            {
                                _log.Detail(
                                    $"Running-thread APC DLL path block (0x{apcPathBlock.ToInt64():X}) in PID {pid} "
                                        + "is retained because execution of the APC was not confirmed."
                                );
                            }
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
                // Seal the target-side completion guard after the LAST load stub
                // of this pass was queued: only a sealed pass lets the last
                // completing stub restore the captured error mode.
                bool apcGuardSealed = false;
                if (apcGuard is not null && apcGuard.Queued > 0)
                {
                    apcGuardSealed = Injector.SealApcGuard(hProcess, apcGuard, _log);
                }
                if (errorMode.Suppressed)
                {
                    if (deferredErrorModeHandoff && allOk)
                    {
                        // The suspended startup thread has not run the queued
                        // APC/hijack yet: hand the captured mode over to
                        // RunPendingBootstrap, which restores it once the deferred
                        // load/bootstrap completed ( success or idle timeout ).
                        StoreDeferredErrorMode(pid, errorMode);
                        restoreErrorModeInFinally = false;
                        _log.Detail(
                            "SetErrorMode: the target's previous hard-error mode will be restored after the "
                                + "deferred APC/hijack load has completed."
                        );
                    }
                    else
                    {
                        // Running-thread APC stubs never restore the error mode
                        // individually. Wait ( bounded ) for every queued stub of
                        // this pass; the finally restores only once every stub
                        // confirmed completion. While a stub is still
                        // outstanding the suppression stays active and the
                        // target-side guard takes over the restore after the last
                        // queued load - a timeout never re-enables the modal
                        // 'Bad Image' dialog mode for a pending load.
                        if (apcRestoreCleanups.Count > 0)
                        {
                            int pending = WaitForQueuedApcCompletions(
                                hProcess,
                                apcRestoreCleanups,
                                ApcCompletionWaitMs
                            );
                            if (pending == 0)
                            {
                                _log.Detail(
                                    $"SetErrorMode: all {apcRestoreCleanups.Count} queued APC load(s) in PID {pid} "
                                        + "completed - the loader restores the target's previous hard-error mode "
                                        + $"(0x{errorMode.PreviousMode:X}) after LoadLibraryW."
                                );
                            }
                            else
                            {
                                string guardNote =
                                    apcGuard is not null && apcGuardSealed
                                        ? "the target-side completion guard restores it after the last queued load"
                                        : "no target-side completion guard is armed, so the mode stays suppressed until every queued APC completed or the target exits";
                                _log.Warn(
                                    $"SetErrorMode: {pending} of {apcRestoreCleanups.Count} queued APC load(s) in "
                                        + $"PID {pid} did not confirm completion within {ApcCompletionWaitMs} ms - "
                                        + $"keeping the target's previous hard-error mode (0x{errorMode.PreviousMode:X}) "
                                        + $"suppressed until every queued APC completed; {guardNote}."
                                );
                                var deferred = System.Diagnostics.Stopwatch.StartNew();
                                if (
                                    WaitForDeferredApcCleanup(
                                        hProcess,
                                        apcRestoreCleanups,
                                        ApcDeferredCleanupWaitMs
                                    )
                                )
                                {
                                    _log.Detail(
                                        $"SetErrorMode: all {apcRestoreCleanups.Count} queued APC load(s) in PID "
                                            + $"{pid} confirmed completion after {deferred.ElapsedMilliseconds} ms - "
                                            + "cleaning up the completion stubs and restoring the target's previous "
                                            + $"hard-error mode (0x{errorMode.PreviousMode:X})."
                                    );
                                    restoreErrorModeInFinally = true;
                                }
                                else if (TargetExited(hProcess))
                                {
                                    // The target is gone; there is nothing left
                                    // to restore and no stub to free.
                                    restoreErrorModeInFinally = false;
                                    _log.Detail(
                                        $"SetErrorMode: the target in PID {pid} exited before every queued APC "
                                            + "confirmed completion - nothing to restore."
                                    );
                                }
                                else
                                {
                                    restoreErrorModeInFinally = false;
                                    int still = CountPendingApcStubs(hProcess, apcRestoreCleanups);
                                    _log.Warn(
                                        $"SetErrorMode: {still} of {apcRestoreCleanups.Count} queued APC load(s) in "
                                            + $"PID {pid} still did not confirm completion after "
                                            + $"{deferred.ElapsedMilliseconds} ms - keeping the target's previous "
                                            + $"hard-error mode (0x{errorMode.PreviousMode:X}) suppressed and leaving "
                                            + "the completion stub(s) in the target; the guard restores the mode "
                                            + "after the last queued load."
                                    );
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                if (restoreErrorModeInFinally)
                {
                    Injector.RestoreTargetErrorMode(hProcess, errorMode, _log);
                }
            }
            bool allApcStubsComplete =
                apcRestoreCleanups.Count == 0
                || Injector.AreAllApcStubsComplete(hProcess, apcRestoreCleanups);
            foreach (Injector.ApcCleanup cleanup in apcRestoreCleanups)
            {
                // Release only load stubs that reported completion ( and leave
                // the thread safely outside the stub page ); a stub that still
                // runs or whose flag is not set stays mapped.
                Injector.TryCompleteApcLoadCleanup(hProcess, cleanup, _log);
            }
            if (apcGuard is not null && allApcStubsComplete)
            {
                // The guard is no longer referenced once every queued stub wrote
                // its completion flag ( the flag write is the stub's last memory
                // access ). With a pending stub the guard stays for the
                // target-side restore after the last load.
                Injector.ReleaseApcGuard(hProcess, apcGuard, _log);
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
    /// The module wait uses a 20 s IDLE deadline ( + 50 ms polling ) that is
    /// restarted after every progress, so each deferred entry gets its own
    /// window ( serialized DLLs no longer share one global budget; the deadline
    /// is aligned with the per-DLL 20 s startup gate / bootstrap budget ).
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
        // Per-entry budget: the deadline is an IDLE timeout that restarts after
        // every progress ( a module became visible / its bootstrap completed ).
        // A single global stopwatch incorrectly failed the second of several
        // deferred DLLs when the cumulative load/bootstrap time exceeded the
        // budget even though each entry stayed inside its own 20 s startup
        // gate. The window matches that 20 s gate budget.
        var idle = System.Diagnostics.Stopwatch.StartNew();
        const int TimeoutMs = 20000;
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
                            if (TryConfirmDeferredCompletion(hProcess, b, out string? pendingReason))
                            {
                                moduleLoaded = true;
                                entryOk = true;
                                MarkVerified(pid, b.DllFile);
                                _log.Info(
                                    $"Bootstrap: '{b.DllFile}' module-initializer completed in the target (PID {pid})."
                                );
                            }
                            else if (!b.CompletionWaitLogged)
                            {
                                b.CompletionWaitLogged = true;
                                _log.Detail(
                                    $"Bootstrap: '{b.DllFile}' reported module-initializer readiness in PID {pid} "
                                        + $"but the queued {Injector.MethodToName(b.Method)} has not completed "
                                        + $"({pendingReason}) - waiting for the completion marker before accepting "
                                        + "the load or releasing its path block."
                                );
                            }
                        }
                    }
                    else if (
                        TryGetDeferredModuleInstance(
                            pid,
                            b.DllAbsPath,
                            b.BaselineBase,
                            b.BaselineKnown,
                            out IntPtr baseAddress
                        )
                    )
                    {
                        if (TryConfirmDeferredCompletion(hProcess, b, out string? pendingReason))
                        {
                            moduleLoaded = true;
                            entryOk = true;
                            // A NEW module instance at the EXACT injected path AND
                            // the queued APC/hijack completion marker are the load
                            // confirmation ( later the attach call may cloak the
                            // module away ). A same-named pre-existing module from
                            // the main EXE/another directory, the pre-existing
                            // instance at the same path, and a target self-load or
                            // late auto-stage load without the queued completion
                            // are never accepted.
                            MarkVerified(pid, b.DllFile);
                            _log.Detail(
                                $"Bootstrap: '{b.DllFile}' is loaded as a new module instance from the injected path "
                                    + $"in PID {pid} and the queued {Injector.MethodToName(b.Method)} confirmed "
                                    + "completion - running the bootstrap ..."
                            );
                            if (BootstrapEnabled())
                            {
                                boot = Injector.TryCallBootstrap(
                                    hProcess,
                                    pid,
                                    b.DllAbsPath,
                                    b.DllFile,
                                    _bootstrapName,
                                    _log,
                                    knownModuleBase: baseAddress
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
                        else if (!b.CompletionWaitLogged)
                        {
                            b.CompletionWaitLogged = true;
                            _log.Detail(
                                $"Bootstrap: '{b.DllFile}' appeared as a new module instance from the injected path "
                                    + $"in PID {pid} but the queued {Injector.MethodToName(b.Method)} has not "
                                    + $"completed ({pendingReason}) - waiting for the completion marker before "
                                    + "accepting the load or releasing its path block."
                            );
                        }
                    }
                    if (!moduleLoaded)
                    {
                        continue; // still waiting - let other entries make progress
                    }

                    if (entryOk)
                    {
                        if (b.ApcLoadCleanup is not null)
                        {
                            // The completion flag was observed above and the
                            // target thread is parked on the wait stub or the
                            // startup gate, so the load stub can be released.
                            Injector.TryCompleteApcLoadCleanup(hProcess, b.ApcLoadCleanup, _log);
                        }
                        if (b.RemotePath != IntPtr.Zero)
                        {
                            // Only a NEW module instance at the exact injected path
                            // AND the queued completion marker ( or the
                            // self-bootstrap readiness handshake plus that marker )
                            // reached here: the queued load has demonstrably
                            // consumed the UTF-16 path block, so releasing it cannot
                            // race a still-pending load.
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
                if (progressed)
                {
                    // Something completed: the next ( serialized ) DLL gets a
                    // fresh window instead of inheriting the elapsed time of
                    // its predecessor.
                    idle.Restart();
                    continue;
                }
                if (!progressed)
                {
                    if (idle.ElapsedMilliseconds < TimeoutMs)
                    {
                        Thread.Sleep(PollMs);
                        continue;
                    }
                    double seconds = idle.Elapsed.TotalSeconds;
                    foreach (PendingBootstrap b in remaining)
                    {
                        bool moduleVisible;
                        if (b.SelfBootstrap)
                        {
                            moduleVisible = WaitForReady(0);
                        }
                        else
                        {
                            moduleVisible = TryGetDeferredModuleInstance(
                                pid,
                                b.DllAbsPath,
                                b.BaselineBase,
                                b.BaselineKnown,
                                out _
                            );
                        }
                        if (b.SelfBootstrap)
                        {
                            _log.Error(
                                moduleVisible
                                    ? $"Bootstrap: '{b.DllFile}' module initializer reported readiness within "
                                        + $"{seconds:0.0} s but the queued {Injector.MethodToName(b.Method)} did "
                                        + "not confirm completion (idle limit "
                                        + $"{TimeoutMs / 1000} s, per-entry budget) - the injection failed."
                                    : $"Bootstrap: '{b.DllFile}' module initializer did not report readiness within "
                                        + $"{seconds:0.0} s without progress (idle limit {TimeoutMs / 1000} s, "
                                        + "per-entry budget) - the injection failed."
                            );
                        }
                        else
                        {
                            _log.Error(
                                moduleVisible
                                    ? $"Bootstrap: '{b.DllFile}' is loaded as a new module instance from the "
                                        + $"injected path '{b.DllAbsPath}' in PID {pid} but the queued "
                                        + $"{Injector.MethodToName(b.Method)} did not confirm completion within "
                                        + $"{seconds:0.0} s without progress (idle limit {TimeoutMs / 1000} s, "
                                        + "per-entry budget) - the injection failed; the path block stays retained."
                                    : $"Bootstrap: '{b.DllFile}' was not loaded as a new module instance from the "
                                        + $"injected path '{b.DllAbsPath}' in PID {pid} within {seconds:0.0} s without "
                                        + $"progress (idle limit {TimeoutMs / 1000} s, per-entry budget) - the "
                                        + "injection failed."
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
            // The deferred ( suspended-start APC / hijack ) load has finished
            // ( or the target is about to be terminated after a failure ):
            // restore the target's captured error mode here, before any
            // further waiting. A no-op when nothing was handed off.
            RestoreDeferredErrorMode(hProcess, pid);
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

    /// <summary>
    /// True only when the queued deferred call of this entry reported its own
    /// completion. That flag is written after the queued LoadLibraryW returned,
    /// so it proves the queued APC/hijack consumed the DLL path block. A module
    /// instance that appeared independently before this marker never counts.
    /// </summary>
    private static bool TryConfirmDeferredCompletion(
        IntPtr hProcess,
        PendingBootstrap b,
        out string? pendingReason
    )
    {
        if (b.Method == InjectionMethod.Apc)
        {
            if (b.ApcLoadCleanup is null)
            {
                pendingReason = "the queued APC has no completion marker";
                return false;
            }
            if (!Injector.IsApcStubComplete(hProcess, b.ApcLoadCleanup))
            {
                pendingReason = "the queued APC has not reported completion";
                return false;
            }
        }
        else if (b.Method == InjectionMethod.Hijack)
        {
            if (b.HijackCompletion is null)
            {
                pendingReason = "the queued hijack has no completion marker";
                return false;
            }
            if (!Injector.IsHijackStubComplete(hProcess, b.HijackCompletion))
            {
                pendingReason = "the queued hijack has not reported completion";
                return false;
            }
        }
        pendingReason = null;
        return true;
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

    /// <summary>
    /// Identity proof for a deferred ( suspended-start ) APC/hijack load: only a
    /// module listed under the EXACT injected path that is a NEW instance
    /// compared with the baseline captured before the load was queued can
    /// contribute to the proof; the queued call's own completion marker is
    /// required on top of it ( see TryConfirmDeferredCompletion ). A
    /// pre-existing same-named module from another directory ( the main
    /// EXE/import ) or the pre-existing instance at the same path proves
    /// nothing; without a usable baseline the load stays unconfirmed.
    /// </summary>
    private static bool TryGetDeferredModuleInstance(
        int pid,
        string dllAbsPath,
        IntPtr baselineBase,
        bool baselineKnown,
        out IntPtr baseAddress
    )
    {
        baseAddress = IntPtr.Zero;
        if (
            !ProcessList.TryGetModuleBaseByPathDetailed(
                pid,
                dllAbsPath,
                out IntPtr listedBase,
                out bool snapshotSucceeded
            )
            || !snapshotSucceeded
            || listedBase == IntPtr.Zero
        )
        {
            return false;
        }
        if (!baselineKnown || (baselineBase != IntPtr.Zero && baselineBase == listedBase))
        {
            return false;
        }
        baseAddress = listedBase;
        return true;
    }

    private bool VerifyRunningApcLoad(
        IntPtr hProcess,
        int pid,
        string dllFile,
        string dllAbsPath,
        IntPtr baselineBase,
        bool baselineKnown,
        bool completionExpected,
        Injector.ApcCleanup? completionStub,
        int attempts,
        out IntPtr confirmedBase,
        out bool loadConfirmed
    )
    {
        confirmedBase = IntPtr.Zero;
        loadConfirmed = false;
        bool identityConfirmed = false;
        bool newInstance = false;
        bool waitingLogged = false;
        IntPtr identifiedBase = IntPtr.Zero;
        bool markerAvailable = completionExpected && completionStub is not null;
        for (int i = 0; i < attempts; i++)
        {
            if (!identityConfirmed)
            {
                if (
                    ProcessList.TryGetModuleBaseByPathDetailed(
                        pid,
                        dllAbsPath,
                        out IntPtr listedBase,
                        out bool snapshotSucceeded
                    )
                    && snapshotSucceeded
                    && listedBase != IntPtr.Zero
                )
                {
                    identityConfirmed = true;
                    identifiedBase = listedBase;
                    newInstance =
                        baselineKnown && (baselineBase == IntPtr.Zero || baselineBase != listedBase);
                }
            }
            bool completed = markerAvailable && Injector.IsApcStubComplete(hProcess, completionStub!);
            if (identityConfirmed && completed)
            {
                confirmedBase = identifiedBase;
                loadConfirmed = true;
                _log.Info(
                    newInstance
                        ? $"Verified: '{dllFile}' was loaded as a new module instance from the injected path in PID {pid}."
                        : $"Verified: '{dllFile}' is already loaded from the injected path in PID {pid}."
                );
                return true;
            }
            if (identityConfirmed && !waitingLogged)
            {
                waitingLogged = true;
                if (markerAvailable)
                {
                    // The module is at the exact path, but the queued call has
                    // not confirmed that IT consumed the path block. This is
                    // exactly the target-self-load / late auto-stage window:
                    // neither accept nor release anything yet.
                    _log.Detail(
                        $"Verification: '{dllFile}' is listed at the injected path '{dllAbsPath}' in PID "
                            + $"{pid} but the queued APC has not confirmed completion yet - waiting for the "
                            + "queued call before accepting the load or releasing its path block."
                    );
                }
                else
                {
                    _log.Warn(
                        $"Verification: '{dllFile}' is listed at the injected path '{dllAbsPath}' in PID "
                            + $"{pid} but the queued APC has no completion marker - the load cannot be confirmed."
                    );
                }
            }
            if (identityConfirmed && !markerAvailable)
            {
                break;
            }
            if (i + 1 < attempts)
            {
                Thread.Sleep(100);
            }
        }
        if (identityConfirmed)
        {
            confirmedBase = identifiedBase;
            _log.Warn(
                markerAvailable
                    ? $"Verification: '{dllFile}' is loaded from the injected path '{dllAbsPath}' in PID {pid} "
                        + "but the queued APC did not confirm completion within the verification window (it may "
                        + "still run at a later alertable wait) - counted as a failed injection; the APC path "
                        + "block is retained."
                    : $"Verification: '{dllFile}' is loaded from the injected path '{dllAbsPath}' in PID {pid} "
                        + "but the queued APC has no completion marker - counted as a failed injection; the APC "
                        + "path block is retained."
            );
            return false;
        }
        _log.Warn(
            $"Verification: '{dllFile}' is not loaded from the injected path '{dllAbsPath}' in PID {pid} "
                + "(a pre-existing same-named module from another location does not count) - counted as a "
                + "failed injection."
        );
        return false;
    }
}
