using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SteamShim.Shell.Store;

namespace SteamShim.Launcher.Library;

internal sealed record GameInfo(string Description, string[] Tags);

[JsonSerializable(typeof(GameInfo))]
internal sealed partial class GameInfoJson : JsonSerializerContext;

// Only cache the plain text displayed in the launcher, never the full store responses.
internal sealed partial class GameInfoStore(HttpClient http, string gamesRoot)
{
    // The local cache owns freshness. Explicit refresh bypasses the store's two-minute cache.
    private readonly PublicStoreClient store = new(http, TimeSpan.Zero);
    private readonly string country = StoreSearch.Country();
    private readonly Dictionary<uint, Entry> memory = [];

    internal sealed record Entry(GameInfo Info, DateTime Written)
    {
        internal bool IsFresh => DateTime.UtcNow - Written < TimeSpan.FromDays(7);
    }

    private string CachePath(uint id) =>
        Path.Combine(
            gamesRoot,
            id.ToString(CultureInfo.InvariantCulture),
            SteamShimPaths.MetadataDirectoryName,
            $"{country}.json"
        );

    private Entry Remember(uint id, Entry entry, bool fromDisk = false)
    {
        lock (memory)
        {
            // A manual refresh may have finished while the file was being read.
            if (fromDisk && memory.TryGetValue(id, out var newer))
                return newer;
            if (memory.Count >= 256 && !memory.ContainsKey(id))
                memory.Remove(memory.MinBy(pair => pair.Value.Written).Key);
            return memory[id] = entry;
        }
    }

    // A hit completes synchronously so changing the selection needs no intermediate UI state.
    internal async Task<Entry?> ReadCachedAsync(uint id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (id == 0)
            return null;
        lock (memory)
            if (memory.TryGetValue(id, out var hit))
                return hit;

        var entry = await Task.Run(() => ReadFile(CachePath(id)), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return entry == null ? null : Remember(id, entry, fromDisk: true);
    }

    private static Entry? ReadFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length <= 32 * 1024)
            {
                var bytes = File.ReadAllBytes(path);
                var info = JsonSerializer.Deserialize(bytes, GameInfoJson.Default.GameInfo);
                if (
                    info is { Description.Length: > 0 and <= 2048, Tags.Length: <= 4 }
                    && info.Tags.All(t => t is { Length: > 0 and <= 48 })
                )
                {
                    return new Entry(info, file.LastWriteTimeUtc);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // A missing or unreadable cache does not prevent an online lookup.
        }
        return null;
    }

    internal async Task<(GameInfo? Info, int Updated)> LoadAsync(
        uint id,
        CancellationToken token,
        bool refresh = false
    )
    {
        var entry = await ReadCachedAsync(id, token).ConfigureAwait(false);
        if (!refresh && entry is { IsFresh: true })
            return (entry?.Info, 0);
        return await FetchAsync(id, entry?.Info, token).ConfigureAwait(false);
    }

    internal async Task<(GameInfo? Info, int Updated)> FetchAsync(
        uint id,
        GameInfo? cached,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        if (id == 0)
            return (null, 0);
        var key = id.ToString(CultureInfo.InvariantCulture);

        GameInfo infoFromStore;
        int updated;
        try
        {
            var doc = await store
                .GetStoreAsync($"appdetails?appids={key}&filters=basic,genres,categories", country, token)
                .ConfigureAwait(false);
            if (
                !PublicStoreClient.TryAppData(doc, key, out var data)
                || (
                    doc.GetProperty(key).TryGetProperty("success"u8, out var success)
                    && success.ValueKind != JsonValueKind.True
                )
                || !data.TryGetProperty("steam_appid"u8, out var field)
                || !PublicStoreClient.TryId(field, out var actual)
                || actual != id
            )
                return (cached, 0);
            var description = PlainText(PublicStoreClient.Text(data, "short_description"u8));
            if (description.Length is 0 or > 2048)
                return (cached, 0);

            var tags = await TagsAsync(key, token).ConfigureAwait(false);
            updated = tags.Length > 0 ? 2 : 1;
            if (tags.Length == 0)
                tags = cached is { Tags.Length: > 0 } ? cached.Tags : Labels(Features(data));
            infoFromStore = new(description, tags);
        }
        catch (Exception e) when (StoreSearch.IsLookupError(e) || e is RegexMatchTimeoutException)
        {
            token.ThrowIfCancellationRequested();
            return (cached, 0);
        }

        token.ThrowIfCancellationRequested();
        try
        {
            var path = CachePath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicFile.Write(
                path,
                JsonSerializer.SerializeToUtf8Bytes(infoFromStore, GameInfoJson.Default.GameInfo)
            );
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The description is still usable in a read-only session.
        }
        Remember(id, new Entry(infoFromStore, DateTime.UtcNow));
        return (infoFromStore, updated);
    }

    // The JSON endpoint exposes genres and features. Steam's small hover card also
    // includes the community's tags, in popularity order.
    private async Task<string[]> TagsAsync(string key, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var html = await http.GetStringAsync(
                    $"https://store.steampowered.com/apphoverpublic/{key}?l=english&cc={country}",
                    timeout.Token
                )
                .ConfigureAwait(false);
            if (html.Length > 256 * 1024)
                return [];
            return Labels(TagMarkup().Matches(html).Select(m => m.Groups[1].Value));
        }
        catch (Exception e) when (StoreSearch.IsLookupError(e) || e is RegexMatchTimeoutException)
        {
            token.ThrowIfCancellationRequested();
            return [];
        }
    }

    private static IEnumerable<string> Features(JsonElement data)
    {
        foreach (var name in new[] { "genres", "categories" })
            if (data.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                    yield return PublicStoreClient.Text(item, "description"u8);
    }

    private static string[] Labels(IEnumerable<string> source) =>
        source
            .Select(PlainText)
            .Where(s => s.Length is > 0 and <= 48)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToArray();

    private static string PlainText(string text) =>
        string.Join(
            ' ',
            WebUtility
                .HtmlDecode(Markup().Replace(text, " "))
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        );

    [GeneratedRegex(@"<[^>]{1,512}>", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Markup();

    [GeneratedRegex(
        """<div\s+class=["']app_tag["'][^>]*>([^<]+)</div>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex TagMarkup();
}
