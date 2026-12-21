using System.Security.Cryptography;
using System.Text.Json;

namespace SteamShim.Launcher.Library;

/// <summary>A library snapshot. LoadGames explicitly refreshes it. A stale writer must reload.</summary>
public sealed class GameLibrary : IDisposable
{
    private readonly object gate = new();
    private readonly string directory;
    private readonly string path;
    private readonly DirectoryInfo? temporary;
    private byte[]? snapshot;
    private LibraryDocument? cached;
    private GameRecord[]? sorted;
    private Dictionary<string, GameRecord>? folders;
    private string? folderBase;
    private readonly Dictionary<long, object> editStamps = [];
    private bool loaded;
    private bool disposed;

    public GameLibrary()
        : this(SteamShimPaths.LocalRoot) { }

    public GameLibrary(string directory)
    {
        this.directory = Path.GetFullPath(directory);
        path = Path.Combine(this.directory, "library.json");
    }

    private GameLibrary(DirectoryInfo temporary)
        : this(temporary.FullName) => this.temporary = temporary;

    public static GameLibrary CreateTemporary() => new(Directory.CreateTempSubdirectory("LibraryTest-"));

    internal string LibraryPath => path;
    internal string ProfileMovePath => path + ".profile-move";

    internal string RuntimeJournal(long id) => path + $".runtime-{id}";

    internal void RequireNoRuntimeUpdate(long id)
    {
        if (HasEntry(RuntimeJournal(id)))
            throw new IOException(
                "An interrupted SteamShim update needs recovery. Refresh the library first."
            );
    }

    internal void DiscardRuntimeUpdate(long id)
    {
        if (id <= 0)
            throw new ArgumentOutOfRangeException(nameof(id));
        RuntimeBundle.Discard(this, id);
    }

    internal bool HasPendingMove => HasEntry(ProfileMovePath);

    // Directories also occupy a profile name. Do not equate access errors with absence.
    internal static bool HasEntry(string candidate)
    {
        try
        {
            _ = File.GetAttributes(candidate);
            return true;
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal void RequireNoPendingMove()
    {
        if (HasPendingMove)
            throw new IOException("A settings change is pending. Refresh the library before editing.");
    }

    private string Previous => path + ".previous";

    private byte[]? ReadBytes(bool recovering = false, Action<string?>? observeDigest = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            observeDigest?.Invoke(null);
            if (!recovering && HasBackup)
            {
                throw new InvalidDataException(
                    "The library file is missing. Restore the previous version before editing.",
                    error
                );
            }
            return null;
        }
        // A monitor must compare against exactly the document being decoded,
        // including when decoding fails and a later repair should trigger a reload.
        observeDigest?.Invoke(Convert.ToHexString(SHA256.HashData(bytes)));
        return bytes;
    }

    private static LibraryDocument Decode(byte[]? bytes)
    {
        if (bytes is null)
        {
            return new();
        }

        ReadOnlySpan<byte> json = bytes;
        if (json.StartsWith(System.Text.Encoding.UTF8.Preamble))
        {
            json = json[3..];
        }
        // A newer schema may no longer contain the required fields of version 1.
        // Check the root version first so recovery cannot mistake it for a damaged file.
        CheckFormat(json);
        var doc = JsonSerializer.Deserialize(json, LibraryJsonContext.Default.LibraryDocument);
        if (doc is null || doc.Games is null || doc.Dlc is null)
        {
            throw new JsonException("Missing library data.");
        }
        Validate(doc);
        return doc;
    }

    private static void CheckFormat(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool version = reader.ValueTextEquals("Version"u8);
            if (!reader.Read())
                throw new JsonException();
            if (version)
            {
                if (
                    reader.TokenType != JsonTokenType.Number
                    || !reader.TryGetInt32(out var number)
                    || number != 1
                )
                    throw new NotSupportedException(
                        "Unsupported library version. The file was left unchanged."
                    );
                return;
            }
            reader.Skip();
        }
        throw new JsonException("The library file has no version.");
    }

    private static void Validate(LibraryDocument doc)
    {
        if (doc.Version != 1)
        {
            throw new NotSupportedException(
                $"Unsupported library version {doc.Version}. The file was left unchanged."
            );
        }
        var ids = new HashSet<long>();
        if (
            doc.NextId < 1
            || doc.Games.Any(g =>
                g is null
                || g.Id <= 0
                || !ids.Add(g.Id)
                || string.IsNullOrWhiteSpace(g.Folder)
                || g.Title is null
                || g.IniText is null
                || g.Exe is null
                || g.Arch is null
            )
            || doc.Dlc.Any(d => d is null || d.Name is null || !ids.Contains(d.GameId))
        )
        {
            throw new JsonException("The library contains invalid or unlinked records.");
        }
        // A newer profile mode is incompatible, not evidence that the file is corrupt.
        // Apply the same decision to the active file, preview and restore candidate.
        foreach (var game in doc.Games)
        {
            if (game.ProfileMode is not (null or "Managed" or "Standalone"))
                throw new NotSupportedException(
                    $"Unsupported settings mode for “{game.Title}” (entry {game.Id}). The file was left unchanged."
                );
        }
    }

    private bool MatchesSnapshot(byte[]? bytes) =>
        (bytes is null) == (snapshot is null) && bytes.AsSpan().SequenceEqual(snapshot);

    // Keep the decoded snapshot private. Callers only receive detached copies.
    private LibraryDocument Read(bool refresh = false, Action<string?>? observeDigest = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var bytes = refresh || !loaded ? ReadBytes(observeDigest: observeDigest) : snapshot;
        if (cached != null && (!refresh || MatchesSnapshot(bytes)))
            return cached;
        try
        {
            var doc = Decode(bytes);
            if (refresh && loaded && !MatchesSnapshot(bytes))
            {
                editStamps.Clear();
            }
            foreach (var game in doc.Games)
            {
                if (!editStamps.TryGetValue(game.Id, out var stamp))
                {
                    editStamps[game.Id] = stamp = new object();
                }
                game.EditStamp = stamp;
            }
            snapshot = bytes;
            loaded = true;
            sorted = null;
            folders = null;
            return cached = doc;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Cannot read {path}. The original is unchanged.", error);
        }
    }

    internal FileStream AcquireWriter()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Directory.CreateDirectory(directory);
        // Keep a stable lock file. The data file is replaced on each commit.
        return File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private void Change(
        Action<LibraryDocument> change,
        GameRecord? edited = null,
        long? removed = null,
        ActiveProfileMove? move = null,
        bool allowRuntimeRecovery = false
    )
    {
        lock (gate)
        {
            using var writer = AcquireWriter();
            // The move is still recoverable after a crash. Only its own commit
            // or rollback may change the library until the journal is cleared.
            if (move == null)
                RequireNoPendingMove();
            else if (edited == null || !move.Owns(this, edited.Id) || !HasPendingMove)
                throw new IOException("The settings change is no longer active.");
            if (!allowRuntimeRecovery && (edited?.Id ?? removed) is long gameId && gameId > 0)
                RequireNoRuntimeUpdate(gameId);
            var source = Read();
            var current = ReadBytes();
            if (!MatchesSnapshot(current))
            {
                throw new IOException("The library changed in another window. Reload it before saving.");
            }
            // A failed commit must never mutate the object used by readers.
            var doc = new LibraryDocument
            {
                Version = source.Version,
                NextId = source.NextId,
                Extra = source.Extra,
                Games = [.. source.Games],
                Dlc = [.. source.Dlc],
            };

            // Preserve the high-water mark even when a change deletes the
            // highest existing ID.
            if (doc.Games.Count > 0)
            {
                doc.NextId = Math.Max(doc.NextId, checked(doc.Games.Max(g => g.Id) + 1));
            }
            change(doc);
            Validate(doc);
            var next = JsonSerializer.SerializeToUtf8Bytes(doc, LibraryJsonContext.Default.LibraryDocument);
            if (current is not null)
            {
                AtomicFile.ReplaceWithBackup(path, next, Previous);
            }
            else
            {
                AtomicFile.Create(path, next);
            }
            snapshot = next;
            cached = null;
            sorted = null;
            folders = null;
            if (edited is not null)
            {
                editStamps[edited.Id] = edited.EditStamp = new object();
            }
            if (removed is long id)
            {
                editStamps.Remove(id);
            }
        }
    }

    public bool HasBackup => File.Exists(Previous);

    internal sealed record BackupPreview(int Count, byte[] Bytes);

    internal BackupPreview PreviewPrevious()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var bytes = File.ReadAllBytes(Previous);
            return new(Decode(bytes).Games.Count, bytes);
        }
    }

    /// <summary>Explicit recovery only. Keep the invalid file and never replace a valid one.</summary>
    public string? RestorePrevious() => RestorePrevious(null);

    internal string? RestorePrevious(BackupPreview? expected)
    {
        lock (gate)
        {
            using var writer = AcquireWriter();
            var previous = File.ReadAllBytes(Previous);
            if (expected != null && !previous.AsSpan().SequenceEqual(expected.Bytes))
                throw new IOException("The backup changed. Review it again before restoring.");
            Decode(previous);
            var current = ReadBytes(recovering: true);
            string? copy = null;
            if (current is null)
            {
                AtomicFile.Create(path, previous);
            }
            else
            {
                try
                {
                    Decode(current);
                    throw new InvalidOperationException("The library is readable again. Reload it instead.");
                }
                catch (JsonException)
                {
                    copy = path + $".damaged-{Guid.NewGuid():N}";
                    AtomicFile.Create(copy, current);
                    AtomicFile.Write(path, previous, flushToDisk: true);
                }
            }
            editStamps.Clear();
            snapshot = previous;
            cached = null;
            sorted = null;
            folders = null;
            loaded = true;
            return copy;
        }
    }

    public IList<GameRecord> LoadGames() => LoadGames(null);

    internal IList<GameRecord> LoadGames(Action<string?>? observeDigest)
    {
        lock (gate)
        {
            var doc = Read(refresh: true, observeDigest);
            sorted ??= doc.Games.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase).ToArray();
            return sorted.Select(game => game.Copy()).ToList();
        }
    }

    private static string FolderKey(string folder) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    // Keep a malformed path editable. It cannot match a new, valid selection.
    internal static string? ExistingFolderKey(string folder)
    {
        try
        {
            return FolderKey(folder);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool MatchesFolder(GameRecord game, string key) =>
        string.Equals(ExistingFolderKey(game.Folder), key, StringComparison.OrdinalIgnoreCase);

    private static void CheckFolder(LibraryDocument doc, string folder, GameRecord? previous = null)
    {
        // Duplicates in older libraries remain individually editable.
        if (previous?.Folder == folder)
            return;
        var key = FolderKey(folder);
        if (previous is not null && MatchesFolder(previous, key))
            return;
        if (doc.Games.Any(g => MatchesFolder(g, key)))
        {
            throw new InvalidOperationException(
                "This game folder is already in the library - open its settings instead of adding it again."
            );
        }
    }

    public GameRecord? FindByFolder(string folder) => FindByFolder(folder, refresh: false);

    internal GameRecord? FindByFolder(string folder, bool refresh)
    {
        lock (gate)
        {
            var key = FolderKey(folder);
            var doc = Read(refresh);
            // Older records may use relative paths. Rebuild if their base changes.
            if (folders == null || (folderBase != null && folderBase != Environment.CurrentDirectory))
            {
                var index = new Dictionary<string, GameRecord>(
                    doc.Games.Count,
                    StringComparer.OrdinalIgnoreCase
                );
                folderBase = null;
                foreach (var record in doc.Games)
                {
                    if (!Path.IsPathFullyQualified(record.Folder))
                        folderBase ??= Environment.CurrentDirectory;
                    if (ExistingFolderKey(record.Folder) is { } existing)
                        index.TryAdd(existing, record); // Preserve first-match behavior for duplicates.
                }
                folders = index;
            }
            return folders.GetValueOrDefault(key)?.Copy();
        }
    }

    public long Insert(GameRecord game, IEnumerable<DlcRecord>? entries = null)
    {
        var copy = game.Copy();
        LibraryImport.ValidateGameId(copy.AppId);
        Change(
            doc =>
            {
                CheckFolder(doc, copy.Folder);
                copy.Id = doc.NextId;
                doc.NextId = checked(copy.Id + 1);
                doc.Games.Add(copy);
                UpdateDlcIndex(doc, copy, fallback: entries);
            },
            edited: copy
        );
        game.EditStamp = copy.EditStamp;
        return game.Id = copy.Id;
    }

    private static GameRecord Existing(LibraryDocument doc, long id) =>
        doc.Games.Find(g => g.Id == id)
        ?? throw new InvalidOperationException("This game is no longer in the library.");

    // Each change owns its lists. Clone just the record that is going to be mutated.
    private static GameRecord ForWrite(LibraryDocument doc, long id)
    {
        var record = Existing(doc, id);
        return doc.Games[doc.Games.IndexOf(record)] = record.Copy();
    }

    // Keep the library writer from the last snapshot check through the file changes
    // and receipt commit. Only the affected game's runtime metadata changes.
    internal void UpdateRuntime(GameRecord game, Guid ticket, Action applyFiles) =>
        Change(
            doc =>
            {
                var existing = ForWrite(doc, game.Id);
                if (game.EditStamp == null || !ReferenceEquals(existing.EditStamp, game.EditStamp))
                    throw new AtomicFile.DocumentChangedException();
                applyFiles();
                // A manual editor may have ignored the lock during a long file copy.
                if (!MatchesSnapshot(ReadBytes()))
                    throw new AtomicFile.DocumentChangedException();
                existing.RuntimeUpdateId = ticket;
                existing.FileHashes = new(game.FileHashes!, StringComparer.OrdinalIgnoreCase);
            },
            edited: game
        );

    internal void ReconcileRuntime(GameRecord game, Action<GameRecord> reconcile) =>
        Change(
            doc =>
            {
                var existing = ForWrite(doc, game.Id);
                if (game.EditStamp == null || !ReferenceEquals(existing.EditStamp, game.EditStamp))
                    throw new AtomicFile.DocumentChangedException();
                reconcile(existing);
            },
            edited: game,
            allowRuntimeRecovery: true
        );

    // Saving a GUI profile must not rebuild the separate DLC index or change installation data.
    internal void UpdateDesktopProfile(GameRecord game, ActiveProfileMove? move = null) =>
        Change(
            doc =>
            {
                var existing = ForWrite(doc, game.Id);
                if (game.EditStamp is null || !ReferenceEquals(existing.EditStamp, game.EditStamp))
                    throw new IOException("The game has changed. Reopen its settings.");
                existing.ProfileMode = game.ProfileMode;
                existing.GuiSettings = game.GuiSettings;
                existing.PreferredMode = game.PreferredMode;
                existing.IniText = game.IniText;
                existing.Standalone = game.Standalone;
                existing.FileHashes = game.FileHashes is null
                    ? null
                    : new Dictionary<string, string>(game.FileHashes, StringComparer.OrdinalIgnoreCase);
            },
            edited: game,
            move: move
        );

    /// <summary>
    /// Saves an entry loaded or inserted by this library, or its GameRecord.Copy().
    /// Apply imported changes to a current entry so concurrent edits can be detected.
    /// </summary>
    public void Update(GameRecord game) =>
        Change(
            doc =>
            {
                var old = Existing(doc, game.Id);
                if (game.EditStamp is null || !ReferenceEquals(old.EditStamp, game.EditStamp))
                {
                    throw new IOException("This game has changed since editing began. Reopen its settings.");
                }
                var copy = game.Copy();
                // Preserve unknown values on unrelated edits. Check all new values.
                if (old.AppId != copy.AppId)
                    LibraryImport.ValidateGameId(copy.AppId);
                CheckFolder(doc, copy.Folder, old);
                copy.Extra = old.Extra;
                copy.LastPlayed = old.LastPlayed;
                if (old.IniText != copy.IniText)
                {
                    UpdateDlcIndex(doc, copy, old.IniText);
                }
                doc.Games[doc.Games.IndexOf(old)] = copy;
            },
            edited: game
        );

    public void Delete(long gameId) => Delete(gameId, null);

    internal void Delete(GameRecord confirmed) => Delete(confirmed.Id, confirmed);

    private void Delete(long gameId, GameRecord? confirmed) =>
        Change(
            doc =>
            {
                var current = Existing(doc, gameId);
                if (
                    confirmed != null
                    && (
                        confirmed.EditStamp == null
                        || !ReferenceEquals(current.EditStamp, confirmed.EditStamp)
                    )
                )
                    throw new IOException("This game has changed. Review it before removing it.");
                doc.Games.Remove(current);
                doc.Dlc.RemoveAll(d => d.GameId == gameId);
            },
            removed: gameId
        );

    public DateTime MarkPlayed(long gameId)
    {
        var played = DateTime.UtcNow;
        Change(doc => ForWrite(doc, gameId).LastPlayed = played);
        return played;
    }

    public IList<DlcRecord> LoadDlc(long gameId)
    {
        lock (gate)
        {
            return Read()
                .Dlc.Where(d => d.GameId == gameId)
                .OrderBy(d => d.AppId)
                .Select(d => new DlcRecord
                {
                    GameId = d.GameId,
                    AppId = d.AppId,
                    Name = d.Name,
                    Extra = d.Extra == null ? null : new(d.Extra),
                })
                .ToList();
        }
    }

    // The edited document is authoritative. Older games may only have a separate list.
    private static void UpdateDlcIndex(
        LibraryDocument doc,
        GameRecord game,
        string? oldText = null,
        IEnumerable<DlcRecord>? fallback = null
    )
    {
        var ini = IniFile.Parse(game.IniText);
        if (!ini.HasSection("DLC"))
        {
            if (oldText is not null && IniFile.Parse(oldText).HasSection("DLC"))
            {
                doc.Dlc.RemoveAll(d => d.GameId == game.Id);
            }
            else if (fallback is not null)
            {
                ReplaceDlc(doc, game.Id, fallback);
            }
            return;
        }

        ini.ValidateForEditing();
        ReplaceDlc(doc, game.Id, LibraryImport.ReadCatalog(ini).Values);
    }

    private static void ReplaceDlc(LibraryDocument doc, long id, IEnumerable<DlcRecord> entries)
    {
        var previous = doc.Dlc.Where(d => d.GameId == id).ToLookup(d => d.AppId);
        var seen = new HashSet<long>();
        doc.Dlc.RemoveAll(d => d.GameId == id);
        foreach (var entry in entries)
        {
            LibraryImport.ValidateEntry(entry);
            if (!seen.Add(entry.AppId) || previous[entry.AppId].Skip(1).Any())
            {
                throw new InvalidDataException($"Duplicate [DLC] entry '{entry.AppId}'.");
            }
            doc.Dlc.Add(
                new DlcRecord
                {
                    GameId = id,
                    AppId = entry.AppId,
                    Name = entry.Name,
                    Extra = previous[entry.AppId].FirstOrDefault()?.Extra ?? entry.Extra,
                }
            );
        }
    }

    public void SaveDlc(long gameId, IEnumerable<DlcRecord> entries) =>
        Change(doc => ReplaceDlc(doc, Existing(doc, gameId).Id, entries));

    public void Dispose()
    {
        lock (gate)
        {
            if (!disposed)
            {
                disposed = true;
                temporary?.Delete(recursive: true);
            }
        }
    }
}
