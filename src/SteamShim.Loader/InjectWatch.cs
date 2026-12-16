using System.Threading;

namespace SteamShim.Loader;

/// <summary>
/// Watches via Toolhelp32 polling whether a process matching the '--inject'
/// pattern appears (typically: the launcher starts the real game exe) and
/// injects only into that one. The BASELINE of already running processes is
/// taken by the caller BEFORE the target is started, so a launcher that has
/// already brought the game up before the watcher loop spins up is still
/// detected. The '--skip' list and the built-in default skip patterns are
/// honored here as well ( previously they only applied to the debug loop ).
/// Injections run as background tasks so the poll loop stays responsive.
/// </summary>
internal sealed class InjectWatch
{
    private readonly Options _o;
    private readonly Logger _log;
    private readonly InjectionService _inject;
    private readonly int _rootPid;
    private readonly IntPtr _rootHandle;
    private readonly string _workDir;
    private readonly HashSet<string> _selfNames;
    private readonly HashSet<int> _known = new();
    private readonly HashSet<int> _injectedOrMatched = new();
    private bool _rootExited;
    private uint _rootExitCode;
    private DateTime _deadSince = DateTime.MinValue;
    private volatile bool _cancel;

    // Injection outcome ( maintained with Interlocked - the tasks run in the
    // background, the loop reads the counters at exit ):
    // Exit 4 when injections were ATTEMPTED and ALL attempts failed ( L6 ).
    private int _attempts;
    private int _failures;
    private int _completed;
    private int _outstanding;

    public InjectWatch(
        Options o,
        Logger log,
        InjectionService inject,
        int rootPid,
        IntPtr rootHandle,
        string workDir,
        HashSet<string> selfNames,
        IReadOnlyCollection<int> baselinePids
    )
    {
        _o = o;
        _log = log;
        _inject = inject;
        _rootPid = rootPid;
        _rootHandle = rootHandle;
        _workDir = workDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _selfNames = selfNames;
        // Baseline from the caller: captured BEFORE CreateProcessW, not here -
        // a game the launcher started in the meantime must not count as 'known'.
        foreach (int pid in baselinePids)
        {
            _known.Add(pid);
        }
        _known.Remove(_rootPid);
    }

    public int Run()
    {
        int selfPid = Environment.ProcessId;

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
                    _log.Info("Cancelled by user - the loader exits; running game processes stay alive.");
                    return 0;
                }

                if (
                    !_rootExited
                    && _rootHandle != IntPtr.Zero
                    && Native.WaitForSingleObject(_rootHandle, 0) == 0
                )
                {
                    _rootExited = true;
                    Native.GetExitCodeProcess(_rootHandle, out _rootExitCode);
                    _log.Detail($"Launched process (PID {_rootPid}) exited (exit code {_rootExitCode}).");
                }

                List<ProcessList.ProcEntry> snapshot = ProcessList.Snapshot();
                var current = new HashSet<int>(snapshot.Count);
                foreach (ProcessList.ProcEntry p in snapshot)
                {
                    current.Add(p.Pid);
                    // The root PID is only reserved while the root is alive: once
                    // it exited, Windows may reuse the PID for a process that IS
                    // a valid injection target ( e.g. the game after its launcher ).
                    if (p.Pid == selfPid || (p.Pid == _rootPid && !_rootExited) || _known.Contains(p.Pid))
                    {
                        continue;
                    }
                    _known.Add(p.Pid);

                    bool skipped =
                        Wildcard.AnyMatch(_o.SkipNames, p.Name)
                        || Wildcard.AnyMatch(Options.DefaultSkipPatterns, p.Name);
                    if (skipped)
                    {
                        // Positive trace for the skip decision ( an absence
                        // check alone cannot tell 'seen and skipped' apart
                        // from 'never matched' ).
                        if (MatchesInjectTarget(p))
                        {
                            _log.Info(
                                $"Skip target detected: '{p.Name}' (PID {p.Pid}) - it matches the inject "
                                    + "pattern but is on the skip list."
                            );
                        }
                        continue;
                    }
                    if (!MatchesInjectTarget(p))
                    {
                        continue;
                    }

                    _injectedOrMatched.Add(p.Pid);
                    _log.Info($"Injection target detected: '{p.Name}' (PID {p.Pid}).");
                    StartInjection(p);
                }

                // PID hygiene: dead PIDs leave _known so a PID REUSED by the
                // game later is evaluated again instead of being skipped as
                // 'already known'. ( The loop itself skips self and root. )
                _known.IntersectWith(current);

                if (ShouldExit(current))
                {
                    break;
                }

                Thread.Sleep(_o.PollMs);
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }

        // Give injection tasks that are still running a bounded chance to finish
        // so their outcome can still be reflected in the exit code. The bound
        // covers the slowest legitimate step - a sibling run that hits its
        // 30 s timeout - without delaying the normal case at all ( tasks
        // usually finish in well under a second ).
        WaitForOutstanding(TimeSpan.FromSeconds(45));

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

    /// <summary>
    /// Fire-and-forget: the injection ( remote thread, bootstrap, possibly a
    /// sibling run with its 30 s timeout, verification series ) must not block
    /// the poll loop - processes starting/ending in the meantime stay visible,
    /// root exit, linger and Ctrl+C stay responsive. Failures are logged and
    /// counted; _known/_injectedOrMatched are only touched on the loop thread.
    /// </summary>
    private void StartInjection(ProcessList.ProcEntry p)
    {
        Interlocked.Increment(ref _attempts);
        Interlocked.Increment(ref _outstanding);
        _ = Task.Run(() =>
        {
            try
            {
                // The watch path honors the configured Verify ( the previous
                // default 'true' ignored Verify=false from INI/CLI ).
                if (!_inject.TryInjectPid(p.Pid, p.Name, IntPtr.Zero, 0, _o.Verify))
                {
                    Interlocked.Increment(ref _failures);
                    _log.Warn($"Injection into '{p.Name}' (PID {p.Pid}) failed (see messages above).");
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _failures);
                _log.Warn($"Injection into '{p.Name}' (PID {p.Pid}) failed unexpectedly: {ex.Message}");
            }
            finally
            {
                Interlocked.Increment(ref _completed);
                Interlocked.Decrement(ref _outstanding);
            }
        });
    }

    private void WaitForOutstanding(TimeSpan limit)
    {
        long deadline = DateTime.UtcNow.Add(limit).Ticks;
        while (Volatile.Read(ref _outstanding) > 0 && DateTime.UtcNow.Ticks < deadline)
        {
            Thread.Sleep(50);
        }
    }

    private bool MatchesInjectTarget(ProcessList.ProcEntry p)
    {
        if (_selfNames.Contains(p.Name))
        {
            return false;
        }
        // NOTE: the skip list is evaluated by the CALLER ( with the positive
        // 'Skip target detected' trace ) - this method only answers whether an
        // INJECT pattern matches.
        if (Wildcard.AnyMatch(_o.InjectNames, p.Name))
        {
            return true;
        }

        // Patterns containing a path: check against the path relative to the game folder.
        foreach (string pattern in _o.InjectNames)
        {
            if (pattern.IndexOf(Path.DirectorySeparatorChar) < 0)
            {
                continue;
            }
            string? img = ProcessList.GetImagePath(p.Pid);
            if (img is null)
            {
                continue;
            }
            string? dir = Path.GetDirectoryName(img);
            // Only strict subdirectories carry a relative path to compare against
            // ( for an exe directly in the game folder the pattern would need a
            // separator, which a bare filename never matches anyway ).
            if (string.IsNullOrEmpty(dir) || dir.Length <= _workDir.Length || !IsUnderWorkDir(dir))
            {
                continue;
            }
            string rel = img[(_workDir.Length + 1)..];
            if (Wildcard.Matches(pattern, rel))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Separator-firm 'under the working directory' check: 'D:\game' must NOT
    /// match 'D:\games2' - the next character after the prefix has to be a
    /// directory separator ( or the directory itself must be the game folder ).
    /// </summary>
    private bool IsUnderWorkDir(string dir)
    {
        if (!dir.StartsWith(_workDir, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (dir.Length == _workDir.Length)
        {
            return true;
        }
        char c = dir[_workDir.Length];
        return c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;
    }

    /// <summary>
    /// True when the loader may exit: the root is gone AND all injected (or
    /// matching) processes are no longer in the alive set of the same snapshot.
    /// After the last death it waits for LingerSec more.
    /// </summary>
    private bool ShouldExit(HashSet<int> current)
    {
        if (!_rootExited)
        {
            return false;
        }
        foreach (int pid in _injectedOrMatched)
        {
            if (current.Contains(pid))
            {
                // Still alive (contained in the same process snapshot).
                _deadSince = DateTime.MinValue;
                return false;
            }
        }
        if (_deadSince == DateTime.MinValue)
        {
            _deadSince = DateTime.UtcNow;
        }
        return (DateTime.UtcNow - _deadSince).TotalSeconds >= _o.LingerSec;
    }
}
