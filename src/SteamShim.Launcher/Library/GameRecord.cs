using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Launcher.Library;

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

    /// <summary>Optional library display preference, independent of the installed mode.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreferredMode { get; set; }

    // Desktop settings storage is independent of the installation and file ownership records.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileMode { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? GuiSettings { get; set; }

    /// <summary>Full SteamShim.ini text for this game ( lossless IniFile round trip ).</summary>
    public string IniText { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastPlayed { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Favorite { get; set; }

    // Older records lack ownership evidence. They must never authorize removal.
    public Dictionary<string, string>? FileHashes { get; set; }

    // A repair can recreate missing files without changing any receipts.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid RuntimeUpdateId { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    // Detached editor copies keep the original version. Never persisted to JSON.
    internal object? EditStamp { get; set; }

    public GameRecord Copy()
    {
        var copy = (GameRecord)MemberwiseClone();
        copy.FileHashes = FileHashes is null ? null : new(FileHashes);
        copy.Extra = Extra is null ? null : new(Extra);
        return copy;
    }
}

/// <summary>A DLC entry attached to a game ( written into the INI [DLC] section ).</summary>
public sealed class DlcRecord
{
    public long GameId { get; set; }
    public long AppId { get; set; }
    public string Name { get; set; } = "";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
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
    public long NextId { get; set; } = 1;

    [JsonRequired]
    public List<GameRecord> Games { get; set; } = [];

    [JsonRequired]
    public List<DlcRecord> Dlc { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// Source-generated JSON contracts ( reflection-free, NativeAOT-clean ).
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(LibraryDocument))]
internal sealed partial class LibraryJsonContext : JsonSerializerContext;
