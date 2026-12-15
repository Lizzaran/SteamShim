using System.Threading;

namespace SteamShim.Loader;

/// <summary>
/// Watches via Toolhelp32 polling whether a process matching the '--inject'
/// pattern appears (typically: the launcher starts the real game exe) and
/// injects only into that one. Processes that already existed before the start
/// are ignored.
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
    private readonly Dictionary<int, string> _names = new();
    private bool _rootExited;
    private uint _rootExitCode;
    private DateTime _deadSince = DateTime.MinValue;
    private volatile bool _cancel;

    public InjectWatch(
        Options o,
        Logger log,
        InjectionService inject,
        int rootPid,
        IntPtr rootHandle,
        string workDir,
        HashSet<string> selfNames
    )
    {
        _o = o;
        _log = log;
        _inject = inject;
        _rootPid = rootPid;
        _rootHandle = rootHandle;
        _workDir = workDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _selfNames = selfNames;
    }

    public int Run()
    {
        int selfPid = Environment.ProcessId;
        foreach (ProcessList.ProcEntry p in ProcessList.Snapshot())
        {
            _known.Add(p.Pid);
        }
        _known.Remove(_rootPid);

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
                    if (p.Pid == selfPid || p.Pid == _rootPid || _known.Contains(p.Pid))
                    {
                        continue;
                    }
                    _known.Add(p.Pid);

                    if (!MatchesInjectTarget(p))
                    {
                        continue;
                    }

                    _injectedOrMatched.Add(p.Pid);
                    _names[p.Pid] = p.Name;
                    _log.Info($"Injection target detected: '{p.Name}' (PID {p.Pid}).");
                    _ = _inject.TryInjectPid(p.Pid, p.Name, IntPtr.Zero, 0);
                }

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

        return unchecked((int)_rootExitCode);
    }

    private bool MatchesInjectTarget(ProcessList.ProcEntry p)
    {
        if (_selfNames.Contains(p.Name))
        {
            return false;
        }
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
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }
            if (!dir.StartsWith(_workDir, StringComparison.OrdinalIgnoreCase))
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
