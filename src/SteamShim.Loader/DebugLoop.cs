using System.Text;

namespace SteamShim.Loader;

/// <summary>
/// --debug mode: the target is started with DEBUG_PROCESS; every
/// CREATE_PROCESS_DEBUG_EVENT (root + all child processes) delivers the process
/// BEFORE its first instruction. Exactly what matches the inject pattern is
/// injected (by default only the started exe itself, in the launcher case the
/// named game exe). The configured '--method' and the auto fallback chain are
/// honored here as well ( loadlib/nt via a pending remote thread, apc/hijack
/// via the stopped event thread ); all follow-up work ( sibling runs,
/// bootstrap calls, completion checks ) runs as background tasks so the debug
/// event loop stays responsive.
/// </summary>
internal sealed unsafe partial class DebugLoop
{
    private readonly Options _o;
    private readonly Logger _log;
    private readonly InjectionService _inject;
    private readonly IReadOnlyList<string> _dllPaths;
    private readonly HashSet<string> _selfNames;
    private readonly string _exePath;
    private readonly Dictionary<uint, string> _members = new();
    private readonly List<PendingInject> _pending = new();
    private readonly List<DeferredWork> _deferred = new();
    private bool _cancel;
    private bool _rootExited;
    private uint _rootExitCode;
    private uint _rootPid;

    // Injection outcome ( maintained with Interlocked - deferred work runs as
    // background tasks, the loop reads the counters at exit ):
    // Exit 4 when injections were ATTEMPTED and ALL attempts failed ( L6 ).
    private int _attempts;
    private int _failures;
    private int _completed;
    private int _outstanding;

    public DebugLoop(
        Options o,
        Logger log,
        InjectionService inject,
        IReadOnlyList<string> dllAbsPaths,
        HashSet<string> selfNames,
        string exePath
    )
    {
        _o = o;
        _log = log;
        _inject = inject;
        _dllPaths = dllAbsPaths;
        _selfNames = selfNames;
        _exePath = exePath;
    }

    public int Run(IntPtr rootProcessHandle, uint rootPid)
    {
        _rootPid = rootPid;
        _log.Info(
            "Debug mode active: all child processes are intercepted before their first instruction (DEBUG_PROCESS)."
        );
        ConsoleCancelEventHandler onCancel = (s, e) =>
        {
            e.Cancel = true;
            _cancel = true;
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            while (true)
            {
                if (_cancel)
                {
                    _log.Info("Cancelled by user - detaching the debug connection, the game keeps running.");
                    break;
                }

                if (Native.WaitForDebugEvent(out DebugEvent ev, 400))
                {
                    Dispatch(ev);
                }

                FinishPending(0);
                RunDeferred();

                if (_rootExited && _members.Count == 0)
                {
                    break;
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            DetachAll();
            CleanupPending();
            if (rootProcessHandle != IntPtr.Zero)
            {
                Native.CloseHandle(rootProcessHandle);
            }
        }

        // Give background work still running a bounded chance to finish so the
        // outcome can still be reflected in the exit code - the bound covers a
        // sibling run that hits its 30 s timeout.
        WaitForOutstanding(TimeSpan.FromSeconds(45));

        if (_cancel)
        {
            return 0;
        }
        int attempts = Volatile.Read(ref _attempts);
        int failures = Volatile.Read(ref _failures);
        int completed = Volatile.Read(ref _completed);
        if (attempts > 0 && completed == attempts && failures == attempts)
        {
            _log.Error($"All {attempts} injection attempt(s) failed - reporting exit code 4.");
            return ExitCodes.InjectError;
        }
        return unchecked((int)_rootExitCode);
    }

    private void Dispatch(DebugEvent ev)
    {
        uint status = Native.DBG_CONTINUE;
        switch (ev.dwDebugEventCode)
        {
            case Native.CREATE_PROCESS_DEBUG_EVENT:
                DispatchCreateProcess(ev);
                break;

            case Native.EXIT_PROCESS_DEBUG_EVENT:
            {
                uint code = ev.ReadU32(0);
                _log.Detail($"EXIT_PROCESS: PID {ev.dwProcessId} (exit code {code}).");
                _members.Remove(ev.dwProcessId);
                // Fallback release of this target's per-process HideModule
                // configuration mapping once the process is gone. The
                // consumption monitor normally released it right after the shim
                // read it; a no-op if the process never owned one
                // ( sibling-delegated children ) or the monitor already won.
                _inject.ReleaseHiddenMapFor((int)ev.dwProcessId);
                if (ev.dwProcessId == _rootPid)
                {
                    _rootExited = true;
                    _rootExitCode = code;
                }
                break;
            }

            case Native.EXCEPTION_DEBUG_EVENT:
            {
                uint exc = ev.ReadU32(0);
                int p = sizeof(IntPtr);
                uint firstChance = ev.ReadU32(8 + 2 * p + 4 + (p == 8 ? 4 : 0) + 15 * p);
                if (exc != Native.STATUS_BREAKPOINT && exc != Native.STATUS_SINGLE_STEP)
                {
                    _log.Detail($"Exception 0x{exc:X8} (firstChance={firstChance}) is passed through.");
                }
                status =
                    exc == Native.STATUS_BREAKPOINT || exc == Native.STATUS_SINGLE_STEP
                        ? Native.DBG_CONTINUE
                        : Native.DBG_EXCEPTION_NOT_HANDLED;
                break;
            }

            case Native.CREATE_THREAD_DEBUG_EVENT:
                Native.CloseHandle(ev.ReadPtr(0)); // hThread belongs to the debugger.
                break;

            case Native.LOAD_DLL_DEBUG_EVENT:
                Native.CloseHandle(ev.ReadPtr(0)); // hFile belongs to the debugger.
                break;

            default:
                // EXIT_THREAD, UNLOAD_DLL, OUTPUT_DEBUG_STRING, RIP: let them continue.
                break;
        }

        Native.ContinueDebugEvent(ev.dwProcessId, ev.dwThreadId, status);
    }

    private void DispatchCreateProcess(DebugEvent ev)
    {
        uint pid = ev.dwProcessId;
        Native.CloseHandle(ev.ReadPtr(0)); // hFile belongs to the debugger and is not needed.
        IntPtr hProcess = ev.ReadPtr(IntPtr.Size);
        // hThread from the event belongs to the debugger as well - it is needed
        // for apc/hijack below, and is closed on EVERY path ( previously it
        // leaked per debugged process ).
        IntPtr hThread = ev.ReadPtr(2 * IntPtr.Size);
        // Image name/architecture come from the handle the debug event handed
        // us - never from a fresh OpenProcess by PID.
        string? image = ProcessList.GetImagePath(hProcess);
        string name = image is null ? "?" : Path.GetFileName(image);
        _members[pid] = name;

        _log.Detail($"CREATE_PROCESS: '{name}' (PID {pid}).");
        HideDebuggerTraces(hProcess);

        bool isRoot = pid == _rootPid;
        if (!FilterOk(pid, name, isRoot, image))
        {
            _log.Detail($"- '{name}' (PID {pid}) is not an injection target.");
            // The debug root's per-process HideModule mapping is created by
            // Program before the loop starts. When the root is not injected,
            // nothing will ever consume it - do not leave it named for the
            // target's whole lifetime.
            _inject.ReleaseHiddenMapFor((int)pid);
            Native.CloseHandle(hProcess);
            Native.CloseHandle(hThread);
            return;
        }

        if (isRoot)
        {
            _log.Info(
                $"Target ready: '{name}' (PID {pid}) - injecting {string.Join(", ", _dllPaths.Select(d => Path.GetFileName(d)))} ..."
            );
        }

        // an elevated debugger intercepts children BEFORE their first
        // instruction. A child whose own image lives in a user-writable location
        // must not run with the inherited elevated token just because it matches
        // the inject pattern, and the trusted DLL must not be injected into it.
        // The trust decision is made directly after FilterOk - BEFORE the
        // creation-time lookup and the bitness/DLL filters - so neither a
        // missing GetProcessTimes value nor an ( almost ) empty injectable list
        // can let an untrusted child continue elevated. The root was already
        // preflighted via ResolveTargetExe, so only children are checked here.
        if (!isRoot && TrustPolicy.Elevated)
        {
            bool childImageTrusted = false;
            string childImageReason = "the image path could not be determined";
            if (image is not null)
            {
                childImageTrusted = TrustPolicy.IsTrustedFile(image, out childImageReason);
            }
            if (!childImageTrusted)
            {
                _log.Error(
                    $"Refusing to inject into child '{name}' (PID {pid}) while running elevated: "
                        + $"{childImageReason}. "
                        + "The child is terminated before its first instruction. "
                        + TrustPolicy.ElevatedGuidance
                );
                Native.TerminateProcess(hProcess, 1);
                // The refused target counts as one failed injection attempt even
                // when the DLL list would have been empty after the bitness
                // filter: the debug run must report exit 4, never a misleading
                // success, and the decision must not depend on that filter.
                BeginAttempt(out InjectionAttempt failedAttempt);
                FinishAttempt(failedAttempt, failed: true);
                Native.CloseHandle(hProcess);
                Native.CloseHandle(hThread);
                return;
            }
            _log.Detail($"Elevated trust policy: verified child image '{image}' (PID {pid}).");
        }

        // Bind every later PID-based reopen ( deferred sibling run, deferred
        // APC/hijack/bootstrap step ) to this process INSTANCE, not to the
        // recyclable PID.
        if (!ProcessList.TryGetCreationTime(hProcess, out long creationTime))
        {
            _log.Warn(
                $"The creation time of '{name}' (PID {pid}) could not be determined - refusing to inject "
                    + "without a process identity."
            );
            _inject.ReleaseHiddenMapFor((int)pid);
            Native.CloseHandle(hProcess);
            Native.CloseHandle(hThread);
            return;
        }

        // Bitness filter per DLL: mismatched entries are filtered out with a
        // warning ( mixed lists are legitimate ), the rest is injected either
        // directly or - if the target bitness does not match our own -
        // delegated to the sibling loader ( after ContinueDebugEvent ).
        PeMachine? targetArch = GetArchByHandle(hProcess);
        var injectable = new List<string>(_dllPaths.Count);
        foreach (string dll in _dllPaths)
        {
            PeMachine? dllArch = PeInfo.TryReadMachine(dll);
            if (_inject.Decide(dllArch, targetArch) == InjectionService.InjectMode.SkipBitness)
            {
                // Full path in the message: mixed lists regularly contain files
                // with the SAME name from different folders.
                _log.Warn(
                    $"Filtering '{dll}' out for '{name}' (PID {pid}): bitness mismatch "
                        + $"({PeInfo.Describe(dllArch)} vs. {PeInfo.Describe(targetArch)})."
                );
                continue;
            }
            injectable.Add(dll);
        }
        if (injectable.Count == 0)
        {
            _log.Warn(
                $"No DLL with matching bitness for '{name}' (PID {pid}, target {PeInfo.Describe(targetArch)}) "
                    + "remains in the list - nothing was injected."
            );
            _inject.ReleaseHiddenMapFor((int)pid);
            Native.CloseHandle(hProcess);
            Native.CloseHandle(hThread);
            return;
        }

        // The target process is stopped while the event is being handled; the
        // sibling loader would block here. Run it only AFTER ContinueDebugEvent.
        if (
            _inject.Decide(PeInfo.TryReadMachine(injectable[0]), targetArch)
            == InjectionService.InjectMode.Sibling
        )
        {
            _inject.ReleaseHiddenMapFor((int)pid);
            Native.CloseHandle(hProcess);
            Native.CloseHandle(hThread);
            BeginAttempt(out InjectionAttempt attempt);
            _deferred.Add(
                new DeferredWork
                {
                    Kind = DeferredKind.Sibling,
                    Pid = pid,
                    Name = name,
                    Attempt = attempt,
                    CreationTime = creationTime,
                }
            );
            return;
        }

        // every debug target that receives SteamShim.dll needs its own
        // per-process HideModule configuration mapping BEFORE the module
        // initializer reads it - children included. Cross-bitness targets are
        // delegated to the sibling loader, which creates the mapping itself.
        bool injectsShim = injectable.Any(d =>
            string.Equals(Path.GetFileName(d), "SteamShim.dll", StringComparison.OrdinalIgnoreCase)
        );
        if (_inject.HiddenMapEnabled && injectsShim && !_inject.TryEnsureHiddenMapFor((int)pid, out _))
        {
            _log.Error(
                $"HideModule: the injection into '{name}' (PID {pid}) is skipped because the per-process "
                    + "configuration mapping could not be created."
            );
            // Count the skipped target as failed attempts so a debug run whose
            // injections ALL failed still reports exit code 4 ( and never a
            // misleading success ).
            foreach (string _ in injectable)
            {
                BeginAttempt(out InjectionAttempt failedAttempt);
                FinishAttempt(failedAttempt, failed: true);
            }
            Native.CloseHandle(hProcess);
            Native.CloseHandle(hThread);
            return;
        }
        if (_inject.HiddenMapEnabled && injectsShim)
        {
            // Release the mapping as soon as the shim marks it consumed; the
            // debug loop keeps the target alive, so waiting for EXIT_PROCESS
            // would leave the named section open for the whole process lifetime.
            _inject.BeginHiddenMapReleaseMonitor((int)pid);
        }
        else
        {
            // No SteamShim.dll goes into this process ( possible only for the
            // root, whose mapping Program pre-creates ): nothing will consume it.
            _inject.ReleaseHiddenMapFor((int)pid);
        }

        StartRemoteInjectNow(
            hProcess,
            hThread,
            ev.dwThreadId,
            pid,
            name,
            injectable,
            creationTime,
            ev.ReadPtr(3 * IntPtr.Size)
        ); // takes over both handles
    }

    // Injected: the started exe (if no inject pattern is set, or if it matches the
    // pattern itself - path patterns included) plus child processes matching the
    // inject pattern.
    private bool FilterOk(uint pid, string name, bool isRoot, string? image)
    {
        if (isRoot && !string.IsNullOrEmpty(_exePath))
        {
            // The configured exe path is authoritative for the root process:
            // GetProcessName can fall back to a truncated name when the image
            // path cannot be queried, which would let a bare-name --inject
            // pattern miss the root.
            name = Path.GetFileName(_exePath);
        }
        if (_selfNames.Contains(name))
        {
            return false;
        }
        image = isRoot ? _exePath : image;
        if (isRoot)
        {
            // Root injection happens only if an inject pattern matches AND the
            // root is not on the skip list ( '--skip' applies to the started
            // exe as well - it is then debugged without being injected ).
            return (_o.InjectNames.Count == 0 || _o.MatchesInjectProcess(name, image))
                && !_o.SkipsProcess(name, image);
        }
        if (_o.InjectNames.Count == 0)
        {
            return false;
        }
        if (!_o.MatchesInjectProcess(name, image))
        {
            return false;
        }
        return !_o.SkipsProcess(name, image);
    }

    private void WaitForOutstanding(TimeSpan limit)
    {
        long deadline = DateTime.UtcNow.Add(limit).Ticks;
        while (Volatile.Read(ref _outstanding) > 0 && DateTime.UtcNow.Ticks < deadline)
        {
            Thread.Sleep(50);
        }
    }
}
