using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Shell.Library;

/// <summary>A game managed by the launcher.</summary>
public sealed class GameRecord
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Exe { get; set; } = "";
    public string Arch { get; set; } = "x64";

    /// <summary>Steam AppID this game is owned as ( RealAppId in the INI ).</summary>
    public long AppId { get; set; }

    /// <summary>True once the standalone bundle has been deployed into the game folder.</summary>
    public bool Standalone { get; set; }

    /// <summary>Full SteamShim.ini text for this game ( lossless IniFile round trip ).</summary>
    public string IniText { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastPlayed { get; set; }
}

/// <summary>A DLC entry attached to a game ( written into the INI [DLC] section ).</summary>
public sealed class DlcRecord
{
    public long GameId { get; set; }
    public long AppId { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>An executable candidate found while scanning a game folder.</summary>
public sealed class ExeCandidate
{
    public string Path { get; set; } = "";
    public string Arch { get; set; } = "x64";
    public long SizeBytes { get; set; }
    public bool HasIcon { get; set; }
    public int Score { get; set; }
}

/// <summary>Serialization root of library.json.</summary>
internal sealed class LibraryDocument
{
    public int Version { get; set; } = 1;
    public List<GameRecord> Games { get; set; } = [];
    public List<DlcRecord> Dlc { get; set; } = [];
}

/// <summary>
/// Source-generated JSON contracts ( reflection-free, NativeAOT-clean ).
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(LibraryDocument))]
internal sealed partial class LibraryJsonContext : JsonSerializerContext;

/// <summary>
/// JSON-backed game library. The data lives in
/// %LOCALAPPDATA%\SteamShim\library.json - a tiny, human-readable file for a
/// single-process UI workload ( one launcher, a handful of games, read at
/// startup, written on change ). The SteamShim.ini itself stays the
/// authoritative shim configuration ( the DLL reads it ), the library
/// stores the launcher's view: game entries, per-game INI text, DLC lists
/// and play state. Writes are atomic ( temp file + rename ).
/// </summary>
public sealed class GameLibrary : IDisposable
{
    private readonly object gate = new();
    private readonly string libraryPath;
    private readonly string legacyDatabasePath;
    private LibraryDocument document = new();

    public GameLibrary()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SteamShim"
        );
        Directory.CreateDirectory(directory);
        libraryPath = Path.Combine(directory, "library.json");
        legacyDatabasePath = Path.Combine(directory, "launcher.db");
        MigrateLegacyDatabase();
        Load();
    }

    /// <summary>
    /// The SQLite predecessor is not read ( the package is gone ); it is
    /// renamed away instead of silently overwriting history. Library entries
    /// are re-derivable from the game folders at any time - use the AddGame
    /// wizard or LauncherSmoke --seed.
    /// </summary>
    private void MigrateLegacyDatabase()
    {
        try
        {
            if (File.Exists(legacyDatabasePath))
            {
                File.Move(legacyDatabasePath, legacyDatabasePath + ".bak", overwrite: true);
            }
        }
        catch (IOException)
        {
            // Best effort - a locked legacy file must not break the launcher.
        }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(libraryPath))
            {
                using var stream = File.OpenRead(libraryPath);
                document = JsonSerializer.Deserialize(stream, LibraryJsonContext.Default.LibraryDocument)
                    ?? new();
            }
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            // A damaged library never blocks the launcher: it starts empty.
            document = new LibraryDocument();
        }
    }

    private void Save()
    {
        var temporary = libraryPath + ".tmp";
        using (var stream = File.Create(temporary))
        {
            JsonSerializer.Serialize(stream, document, LibraryJsonContext.Default.LibraryDocument);
        }

        File.Move(temporary, libraryPath, overwrite: true);
    }

    public IList<GameRecord> LoadGames()
    {
        lock (gate)
        {
            return document.Games.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public GameRecord? FindByFolder(string folder)
    {
        lock (gate)
        {
            return document.Games.FirstOrDefault(g =>
                g.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)
            );
        }
    }

    public long Insert(GameRecord game)
    {
        lock (gate)
        {
            if (FindByFolder(game.Folder) is not null)
            {
                throw new InvalidOperationException(
                    "This game folder is already in the library - open its settings instead of adding it again."
                );
            }

            game.Id = document.Games.Count == 0 ? 1 : document.Games.Max(g => g.Id) + 1;
            document.Games.Add(game);
            Save();
            return game.Id;
        }
    }

    public void Update(GameRecord game)
    {
        lock (gate)
        {
            var index = document.Games.FindIndex(g => g.Id == game.Id);
            if (index >= 0)
            {
                document.Games[index] = game;
            }
            else
            {
                document.Games.Add(game);
            }

            Save();
        }
    }

    public void Delete(long gameId)
    {
        lock (gate)
        {
            document.Games.RemoveAll(g => g.Id == gameId);
            document.Dlc.RemoveAll(d => d.GameId == gameId);
            Save();
        }
    }

    public void MarkPlayed(long gameId)
    {
        lock (gate)
        {
            var game = document.Games.FirstOrDefault(g => g.Id == gameId);
            if (game is not null)
            {
                game.LastPlayed = DateTime.UtcNow;
                Save();
            }
        }
    }

    public IList<DlcRecord> LoadDlc(long gameId)
    {
        lock (gate)
        {
            return document.Dlc.Where(d => d.GameId == gameId).OrderBy(d => d.AppId).ToList();
        }
    }

    public void SaveDlc(long gameId, IEnumerable<DlcRecord> entries)
    {
        lock (gate)
        {
            document.Dlc.RemoveAll(d => d.GameId == gameId);
            document.Dlc.AddRange(
                entries.Select(e => new DlcRecord
                {
                    GameId = gameId,
                    AppId = e.AppId,
                    Name = e.Name,
                })
            );
            Save();
        }
    }

    public void Dispose()
    {
        // The JSON library holds no unmanaged handles; the interface stays
        // for compatibility with existing using-scopes.
    }
}
