using System.Text;

namespace SteamShim.Loader;

/// <summary>
/// --debug mode: the target is started with DEBUG_PROCESS; every
/// CREATE_PROCESS_DEBUG_EVENT (root + all child processes) delivers the process
/// BEFORE its first instruction. Exactly what matches the inject pattern is
/// injected (by default only the started exe itself, in the launcher case the
/// named game exe).
/// </summary>
internal sealed unsafe partial class DebugLoop
{
    private readonly Options _o;
    private readonly Logger _log;
    private readonly InjectionService _inject;
    private readonly IReadOnlyList<string> _dllPaths;
    private readonly HashSet<string> _selfNames;
    private readonly Dictionary<uint, string> _members = new();
    private readonly List<PendingInject> _pending = new();
    private readonly List<(uint Pid, string Name)> _deferredSibling = new();
    private bool _cancel;
    private bool _rootExited;
    private uint _rootExitCode;
    private uint _rootPid;

    public DebugLoop(
        Options o,
        Logger log,
        InjectionService inject,
        IReadOnlyList<string> dllAbsPaths,
        HashSet<string> selfNames
    )
    {
        _o = o;
        _log = log;
        _inject = inject;
        _dllPaths = dllAbsPaths;
        _selfNames = selfNames;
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

        return _cancel ? 0 : unchecked((int)_rootExitCode);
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
        string name = GetProcessName(pid);
        _members[pid] = name;
        Native.CloseHandle(ev.ReadPtr(0)); // hFile belongs to the debugger and is not needed.
        IntPtr hProcess = ev.ReadPtr(IntPtr.Size);

        _log.Detail($"CREATE_PROCESS: '{name}' (PID {pid}).");
        HideDebuggerTraces(hProcess);

        bool isRoot = pid == _rootPid;
        if (!FilterOk(name, isRoot))
        {
            _log.Detail($"- '{name}' (PID {pid}) is not an injection target.");
            Native.CloseHandle(hProcess);
            return;
        }

        if (isRoot)
        {
            _log.Info(
                $"Target ready: '{name}' (PID {pid}) - injecting {string.Join(", ", _dllPaths.Select(d => Path.GetFileName(d)))} ..."
            );
        }

        // Bitness filter per DLL: skip mismatched DLLs (warning), inject the rest
        // either directly or - if the target bitness does not match our own -
        // delegate the whole list to the sibling loader.
        PeMachine? targetArch = GetArchByPid(pid);
        var injectable = new List<string>(_dllPaths.Count);
        foreach (string dll in _dllPaths)
        {
            PeMachine? dllArch = PeInfo.TryReadMachine(dll);
            if (_inject.Decide(dllArch, targetArch) == InjectionService.InjectMode.SkipBitness)
            {
                _log.Warn(
                    $"Skipping '{name}' (PID {pid}) for '{Path.GetFileName(dll)}': bitness mismatch "
                        + $"({PeInfo.Describe(dllArch)} vs. {PeInfo.Describe(targetArch)})."
                );
                continue;
            }
            injectable.Add(dll);
        }
        if (injectable.Count == 0)
        {
            Native.CloseHandle(hProcess);
            return;
        }

        // The target process is stopped while the event is being handled; the
        // sibling loader would block here. Run it only AFTER ContinueDebugEvent.
        if (
            _inject.Decide(PeInfo.TryReadMachine(injectable[0]), targetArch)
            == InjectionService.InjectMode.Sibling
        )
        {
            Native.CloseHandle(hProcess);
            _deferredSibling.Add((pid, name));
            return;
        }

        StartRemoteInjectNow(hProcess, pid, name, injectable); // takes over hProcess
    }

    // Injected: the started exe (if no inject pattern is set, or if it matches the
    // pattern itself) plus child processes matching the inject pattern.
    private bool FilterOk(string name, bool isRoot)
    {
        if (_selfNames.Contains(name))
        {
            return false;
        }
        if (isRoot)
        {
            return _o.InjectsStartedExe();
        }
        if (_o.InjectNames.Count == 0)
        {
            return false;
        }
        if (!Wildcard.AnyMatch(_o.InjectNames, name))
        {
            return false;
        }
        return !Wildcard.AnyMatch(_o.SkipNames, name)
            && !Wildcard.AnyMatch(Options.DefaultSkipPatterns, name);
    }
}
