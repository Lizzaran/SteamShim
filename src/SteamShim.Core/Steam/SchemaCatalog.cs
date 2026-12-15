using System.Text;
using System.Text.Json;

namespace SteamShim;

public sealed record AchievementDefinition(string Name, string DisplayName, string Description, bool Hidden);

public sealed class SchemaCatalog
{
    private const int MaximumSchemaBytes = 4 * 1024 * 1024;
    private static readonly Lazy<HttpClient> Client = new(() =>
        new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        }
    );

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

    // Small local caches remain immediately available. Only network loading is
    // asynchronous. Existing getters retain their original wait-for-load contract;
    // polling callers can use TryGetSnapshot without blocking.
    public SchemaCatalog(FixConfiguration configuration)
    {
        var cache = configuration.SourceIni.Get("Reconstruction", "SchemaCache");
        if (cache.Length != 0)
        {
            try
            {
                var path = Path.GetFullPath(cache, configuration.SourceDirectory);
                using var stream = File.OpenRead(path);
                if (stream.Length > MaximumSchemaBytes)
                {
                    throw SchemaTooLarge();
                }
                using var reader = new StreamReader(
                    stream,
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: true
                );
                var bytes = Encoding.UTF8.GetBytes(reader.ReadToEnd());
                if (bytes.Length > MaximumSchemaBytes)
                {
                    throw SchemaTooLarge();
                }
                snapshot = Parse(bytes);
            }
            catch (Exception error) when (IsLoadFailure(error))
            {
                snapshot = Failed(error);
            }
            loadTask = Task.CompletedTask;
        }
        else
        {
            loadTask = LoadAsync(() => DownloadAsync(configuration));
        }
    }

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

    private static async Task<ReadOnlyMemory<byte>> DownloadAsync(FixConfiguration configuration)
    {
        var apiKey = configuration.SourceIni.Get("Main", "SteamWebApiKey");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new SchemaDataException("SteamWebApiKey is not configured.");
        }

        var url =
            $"https://api.steampowered.com/ISteamUserStats/GetSchemaForGame/v2/?key={Uri.EscapeDataString(apiKey)}&appid={configuration.RealAppId}&l=english";
        // ResponseHeadersRead ends HttpClient's header phase before the body is
        // consumed. One explicit deadline covers both headers and all body reads.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await Client
            .Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumSchemaBytes)
        {
            throw SchemaTooLarge();
        }
        await using var input = await response
            .Content.ReadAsStreamAsync(deadline.Token)
            .ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }
            if (output.Length + count > MaximumSchemaBytes)
            {
                throw SchemaTooLarge();
            }
            output.Write(buffer, 0, count);
        }
        return output.GetBuffer().AsMemory(0, checked((int)output.Length));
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
            !root.TryGetProperty("game", out var game)
            || !game.TryGetProperty("availableGameStats", out var available)
        )
        {
            return Snapshot.Empty;
        }
        var stats = available.TryGetProperty("stats", out var names)
            ? names.EnumerateArray().Select(value => ReadString(value, "name")).ToArray()
            : [];
        var achievements = available.TryGetProperty("achievements", out var definitions)
            ? definitions.EnumerateArray().Select(ReadAchievement).ToArray()
            : [];
        var index = new Dictionary<string, AchievementDefinition>(StringComparer.Ordinal);
        foreach (var achievement in achievements)
        {
            // Preserve the previous first-match behavior for duplicate names.
            index.TryAdd(achievement.Name, achievement);
        }
        return new(Array.AsReadOnly(achievements), Array.AsReadOnly(stats), index, null);
    }

    private static AchievementDefinition ReadAchievement(JsonElement value)
    {
        var hidden =
            value.TryGetProperty("hidden", out var field) && field.TryGetInt32(out var number) && number != 0;
        return new(
            ReadString(value, "name"),
            ReadString(value, "displayName"),
            ReadString(value, "description"),
            hidden
        );
    }

    private static string ReadString(JsonElement value, string name) =>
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
