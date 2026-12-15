using System.Text;
using System.Text.Json;

namespace SteamShim;

public sealed record AchievementDefinition(string Name, string DisplayName, string Description, bool Hidden);

public sealed partial class SchemaCatalog
{
    private const int MaximumSchemaBytes = 4 * 1024 * 1024;

    private sealed record Snapshot(
        IReadOnlyList<AchievementDefinition> Achievements,
        IReadOnlyList<string> Stats,
        Dictionary<string, AchievementDefinition> ByName,
        string? Error
    )
    {
        internal static readonly Snapshot Empty = new(
            Array.AsReadOnly(Array.Empty<AchievementDefinition>()),
            Array.AsReadOnly(Array.Empty<string>()),
            new(StringComparer.Ordinal),
            null
        );
    }

    private sealed class SchemaDataException(string message) : Exception(message) { }

    private static SchemaDataException SchemaTooLarge() => new("Schema exceeds the 4 MiB limit.");

    private Snapshot snapshot = Snapshot.Empty;
    private readonly Task loadTask;

    internal SchemaCatalog(Func<Task<ReadOnlyMemory<byte>>> load)
    {
        loadTask = LoadAsync(load);
    }

    public Task Completion => loadTask;
    public bool IsLoading => !loadTask.IsCompleted;
    public string? LastError => Volatile.Read(ref snapshot).Error;
    public IReadOnlyList<AchievementDefinition> Achievements => LoadedSnapshot().Achievements;
    public IReadOnlyList<string> Stats => LoadedSnapshot().Stats;

    private Snapshot LoadedSnapshot()
    {
        loadTask.GetAwaiter().GetResult();
        return Volatile.Read(ref snapshot);
    }

    public bool TryGetSnapshot(
        out IReadOnlyList<string> stats,
        out IReadOnlyList<AchievementDefinition> achievements
    )
    {
        // Check completion before reading the published snapshot. Reading these
        // in the opposite order could report a stale empty snapshot as ready.
        if (!loadTask.IsCompletedSuccessfully)
        {
            stats = Snapshot.Empty.Stats;
            achievements = Snapshot.Empty.Achievements;
            return false;
        }
        var current = Volatile.Read(ref snapshot);
        stats = current.Stats;
        achievements = current.Achievements;
        return current.Error is null;
    }

    private async Task LoadAsync(Func<Task<ReadOnlyMemory<byte>>> load)
    {
        try
        {
            var bytes = await load().ConfigureAwait(false);
            if (bytes.Length > MaximumSchemaBytes)
            {
                throw SchemaTooLarge();
            }
            Volatile.Write(ref snapshot, Parse(bytes));
        }
        catch (Exception error) when (IsLoadFailure(error))
        {
            Volatile.Write(ref snapshot, Failed(error));
        }
    }

    private static bool IsLoadFailure(Exception error) =>
        error
            is HttpRequestException
                or OperationCanceledException
                or IOException
                or UnauthorizedAccessException
                or JsonException
                or InvalidOperationException
                or ArgumentException
                or FormatException
                or OverflowException
                or NotSupportedException
                or SchemaDataException;

    private static Snapshot Failed(Exception error)
    {
        // Do not retain request URLs, API keys, JSON values or arbitrary exception messages.
        var message =
            error is SchemaDataException data ? data.Message
            : error is HttpRequestException { StatusCode: { } status }
                ? $"Schema request failed (HTTP {(int)status})."
            : $"Schema could not be loaded ({error.GetType().Name}).";
        return Snapshot.Empty with { Error = message };
    }

    // UTF-8 caches can be parsed directly. Keep StreamReader's BOM handling for older files.
    internal static ReadOnlyMemory<byte> ReadLocalBytes(string path)
    {
        using var stream = File.OpenRead(path);
        var length = stream.Length;
        if (length > MaximumSchemaBytes)
            throw SchemaTooLarge();
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        ReadOnlySpan<byte> prefix = bytes;
        if (
            !prefix.StartsWith(Encoding.Unicode.Preamble)
            && !prefix.StartsWith(Encoding.BigEndianUnicode.Preamble)
            && !prefix.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xfe, 0xff])
            && System.Text.Unicode.Utf8.IsValid(prefix)
        )
            return bytes;

        using var reader = new StreamReader(
            new MemoryStream(bytes),
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true
        );
        var text = reader.ReadToEnd();
        if (Encoding.UTF8.GetByteCount(text) > MaximumSchemaBytes)
            throw SchemaTooLarge();
        return Encoding.UTF8.GetBytes(text);
    }

    private static Snapshot Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Span.StartsWith(Encoding.UTF8.Preamble))
        {
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        }
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (
            !root.TryGetProperty("game"u8, out var game)
            || !game.TryGetProperty("availableGameStats"u8, out var available)
        )
        {
            return Snapshot.Empty;
        }
        string[] stats = [];
        if (available.TryGetProperty("stats"u8, out var names))
        {
            stats = new string[names.GetArrayLength()];
            int i = 0;
            foreach (var item in names.EnumerateArray())
                stats[i++] = ReadString(item, "name"u8);
        }

        AchievementDefinition[] achievements = [];
        var index = new Dictionary<string, AchievementDefinition>(StringComparer.Ordinal);
        if (available.TryGetProperty("achievements"u8, out var definitions))
        {
            achievements = new AchievementDefinition[definitions.GetArrayLength()];
            index.EnsureCapacity(achievements.Length);
            int i = 0;
            foreach (var item in definitions.EnumerateArray())
            {
                var achievement = ReadAchievement(item);
                achievements[i++] = achievement;
                // The first definition wins when names repeat.
                index.TryAdd(achievement.Name, achievement);
            }
        }
        return new(Array.AsReadOnly(achievements), Array.AsReadOnly(stats), index, null);
    }

    private static AchievementDefinition ReadAchievement(JsonElement value)
    {
        var hidden =
            value.TryGetProperty("hidden"u8, out var field)
            && field.TryGetInt32(out var number)
            && number != 0;
        return new(
            ReadString(value, "name"u8),
            ReadString(value, "displayName"u8),
            ReadString(value, "description"u8),
            hidden
        );
    }

    private static string ReadString(JsonElement value, ReadOnlySpan<byte> name) =>
        value.TryGetProperty(name, out var field) ? field.GetString() ?? "" : "steamshim";

    public string Attribute(string name, string key)
    {
        if (name is null || !LoadedSnapshot().ByName.TryGetValue(name, out var achievement))
        {
            return "";
        }
        return key switch
        {
            "name" => achievement.DisplayName,
            "desc" => achievement.Description,
            "hidden" => achievement.Hidden ? "1" : "0",
            _ => "",
        };
    }
}
