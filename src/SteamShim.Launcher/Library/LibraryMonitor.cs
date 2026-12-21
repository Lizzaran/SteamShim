namespace SteamShim.Launcher.Library;

internal sealed class LibraryChanges
{
    internal bool Full { get; set; }
    internal bool Library { get; set; }
    internal bool Folders { get; set; }
    internal HashSet<long> Games { get; } = [];
}

// One consumer drains coalesced notifications. Watch only the library, standalone
// profiles and the names of game directories, never a recursive game tree.
internal sealed class LibraryMonitor : IDisposable
{
    private const int MaxWatchers = 512;
    private const NotifyFilters Files =
        NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName;
    private readonly object gate = new();
    private readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> retryAt = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Target(bool directory)
    {
        internal bool Directory { get; } = directory;
        internal List<long> Ids { get; } = [];
    }

    private Dictionary<string, Target> targets = new(StringComparer.OrdinalIgnoreCase);
    private LibraryChanges pending = new();
    private TaskCompletionSource signal = NewSignal();
    private readonly long interval;
    private long nextCheck;
    private bool disposed;

    internal LibraryMonitor(TimeSpan? interval = null)
    {
        this.interval = (long)(interval ?? TimeSpan.FromMinutes(2)).TotalMilliseconds;
        nextCheck = Environment.TickCount64 + this.interval;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void RequestFull()
    {
        lock (gate)
        {
            pending.Full = true;
            signal.TrySetResult();
        }
    }

    internal async Task<LibraryChanges> NextAsync(CancellationToken token)
    {
        Task ready;
        lock (gate)
            ready = signal.Task;
        var remaining = nextCheck - Environment.TickCount64;
        var due = remaining <= 0;
        if (!due)
        {
            try
            {
                await ready.WaitAsync(TimeSpan.FromMilliseconds(remaining), token).ConfigureAwait(false);
                // Editors often emit several writes and a rename for one save.
                await Task.Delay(200, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                due = true;
            }
        }
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            var changes = pending;
            pending = new();
            signal = NewSignal();
            changes.Full |= due || Environment.TickCount64 >= nextCheck;
            if (changes.Full)
                nextCheck = Environment.TickCount64 + interval;
            return changes;
        }
    }

    // Called on the read worker before reading any of the watched files. Keep
    // existing handles across reloads. Unavailable paths use the periodic check.
    internal void Configure(string libraryPath, IEnumerable<GameRecord> records, CancellationToken token)
    {
        var paths = new Dictionary<string, Target>(StringComparer.OrdinalIgnoreCase);
        var directories = new Dictionary<string, NotifyFilters>(StringComparer.OrdinalIgnoreCase);
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Track(string path, long id, NotifyFilters filter)
        {
            if (Path.GetDirectoryName(path) is not { } folder)
                return;
            if (!paths.TryGetValue(path, out var target))
                paths[path] = target = new Target(filter == NotifyFilters.DirectoryName);
            target.Ids.Add(id);
            directories[folder] = directories.GetValueOrDefault(folder) | filter;
            if (target.Directory)
                parents.Add(folder);
        }

        Track(libraryPath, 0, Files);
        Track(libraryPath + ".profile-move", 0, Files);
        var libraryFolder = Path.GetDirectoryName(libraryPath)!;
        if (!Directory.Exists(libraryFolder))
            Track(libraryFolder, 0, NotifyFilters.DirectoryName);
        foreach (var game in records)
        {
            token.ThrowIfCancellationRequested();
            if (
                !Path.IsPathFullyQualified(game.Folder)
                || GameLibrary.ExistingFolderKey(game.Folder) is not { } folder
            )
                continue;
            if (GameProfiles.UsesGameIni(game))
                Track(Path.Combine(folder, "SteamShim.ini"), game.Id, Files);
            Track(folder, game.Id, NotifyFilters.DirectoryName);
        }

        string Filter(string folder) =>
            parents.Contains(folder)
            || string.Equals(folder, libraryFolder, StringComparison.OrdinalIgnoreCase)
                ? "*"
                : "SteamShim.ini";

        lock (gate)
        {
            if (disposed)
                return;
            targets = paths;
            foreach (var (folder, watcher) in watchers.ToArray())
            {
                if (
                    retryAt.ContainsKey(folder)
                    || directories.GetValueOrDefault(folder) != watcher.NotifyFilter
                )
                {
                    watchers.Remove(folder);
                    watcher.Dispose();
                }
                else
                    watcher.Filter = Filter(folder);
            }
            foreach (var (folder, time) in retryAt.ToArray())
                if (!directories.ContainsKey(folder) || time <= Environment.TickCount64)
                    retryAt.Remove(folder);
        }
        foreach (var (folder, filter) in directories)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (disposed || watchers.Count >= MaxWatchers)
                    return;
                if (watchers.ContainsKey(folder) || retryAt.ContainsKey(folder))
                    continue;
            }
            FileSystemWatcher? watcher = null;
            try
            {
                if (!Directory.Exists(folder))
                    continue;
                watcher = new FileSystemWatcher(folder, Filter(folder))
                {
                    NotifyFilter = filter,
                    InternalBufferSize = 65536,
                };
                watcher.Changed += Changed;
                watcher.Created += Changed;
                watcher.Deleted += Changed;
                watcher.Renamed += Renamed;
                watcher.Error += Failed;
                watcher.EnableRaisingEvents = true;
                lock (gate)
                {
                    if (disposed)
                        return;
                    watchers.Add(folder, watcher);
                    watcher = null;
                }
            }
            catch (Exception e)
                when (e
                        is IOException
                            or UnauthorizedAccessException
                            or ArgumentException
                            or NotSupportedException
                            or System.ComponentModel.Win32Exception
                )
            {
                // Retry on the next full check, e.g. after reconnecting a drive.
            }
            finally
            {
                watcher?.Dispose();
            }
        }
    }

    private void Changed(object sender, FileSystemEventArgs e) => Mark(e.FullPath, e.ChangeType);

    private void Renamed(object sender, RenamedEventArgs e)
    {
        Mark(e.OldFullPath, e.ChangeType);
        Mark(e.FullPath, e.ChangeType);
    }

    private void Mark(string path, WatcherChangeTypes kind)
    {
        lock (gate)
        {
            if (disposed || !targets.TryGetValue(path, out var target))
                return;
            if (target.Directory)
            {
                if (kind == WatcherChangeTypes.Changed)
                    return;
                retryAt[path] = 0;
                pending.Folders = true;
            }
            foreach (var id in target.Ids)
                if (id == 0)
                    pending.Library = true;
                else
                    pending.Games.Add(id);
            signal.TrySetResult();
        }
    }

    private void Failed(object sender, ErrorEventArgs e)
    {
        lock (gate)
        {
            if (disposed)
                return;
            // A drive can accept a handle but repeatedly reject notifications.
            // Check for missed changes now and retry this handle on the next timed pass.
            retryAt[((FileSystemWatcher)sender).Path] = Environment.TickCount64 + interval;
            pending.Full = true;
            signal.TrySetResult();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var watcher in watchers.Values)
                watcher.Dispose();
            watchers.Clear();
        }
    }
}
