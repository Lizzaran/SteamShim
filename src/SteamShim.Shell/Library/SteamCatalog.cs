using System.Globalization;
using System.Text.Json;
using static SteamShim.Shell.Library.PublicStoreClient;

namespace SteamShim.Shell.Library;

/// <summary>A Steam store search hit used as an AppID suggestion.</summary>
public sealed record AppIdSuggestion(long AppId, string Name);

/// <summary>A DLC entry resolved from the public Steam store API.</summary>
public sealed record DlcEntry(long AppId, string Name);

/// <summary>
/// Keyless Steam store lookups for the launcher helpers: AppID suggestions
/// via the store search endpoint and DLC lists via the appdetails endpoint
/// ( both are public JSON endpoints, no developer key required ).
/// </summary>
public sealed class SteamCatalog : IDisposable
{
    private readonly HttpClient client;

    private readonly PublicStoreClient store;

    public SteamCatalog()
        : this(null) { }

    internal SteamCatalog(HttpMessageHandler? handler, TimeSpan? lifetime = null)
    {
        client = CreateClient(handler);
        store = new PublicStoreClient(client, lifetime);
    }

    private async Task<JsonElement> RequestAsync(string query, CancellationToken cancel)
    {
        try
        {
            return await store
                .GetAsync($"https://store.steampowered.com/api/{query}&l=english&cc=US", cancel)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (error.StatusCode != null)
        {
            return default;
        }
    }

    private static bool TryData(JsonElement root, string id, out JsonElement data)
    {
        data = default;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(id, out var app)
            && app.ValueKind == JsonValueKind.Object
            && app.TryGetProperty("data"u8, out data)
            && data.ValueKind == JsonValueKind.Object;
    }

    public async Task<IList<AppIdSuggestion>> SearchAppIdAsync(string term, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(term))
            return [];
        var doc = await RequestAsync($"storesearch/?term={Uri.EscapeDataString(term.Trim())}", cancel)
            .ConfigureAwait(false);
        if (
            doc.ValueKind != JsonValueKind.Object
            || !doc.TryGetProperty("items"u8, out var items)
            || items.ValueKind != JsonValueKind.Array
        )
            return [];

        var seen = new HashSet<uint>();
        var suggestions = new List<AppIdSuggestion>();
        foreach (var item in items.EnumerateArray())
        {
            cancel.ThrowIfCancellationRequested();
            if (
                item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id"u8, out var field)
                || !TryId(field, out var id)
                || Name(item) is not { Length: > 0 } name
                || !seen.Add(id)
            )
                continue;
            suggestions.Add(new AppIdSuggestion(id, name));
            if (suggestions.Count == 20)
                break;
        }
        return suggestions;
    }

    /// <summary>Return catalog IDs in store order. Missing display names stay empty.</summary>
    public async Task<IList<DlcEntry>> FetchDlcAsync(long appId, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (appId is <= 0 or > uint.MaxValue)
            return [];

        var entries = new List<DlcEntry>();
        var appKey = appId.ToString(CultureInfo.InvariantCulture);
        {
            var doc = await RequestAsync("appdetails?appids=" + appKey, cancel).ConfigureAwait(false);
            if (
                !TryData(doc, appKey, out var data)
                || !data.TryGetProperty("dlc"u8, out var list)
                || list.ValueKind != JsonValueKind.Array
            )
                return [];
            var seen = new HashSet<uint>();
            foreach (var item in list.EnumerateArray())
            {
                cancel.ThrowIfCancellationRequested();
                if (TryId(item, out var id) && id != appId && seen.Add(id))
                    entries.Add(new DlcEntry(id, ""));
            }
        }

        // Release the original response before resolving optional display names.
        const int batchSize = 20;
        for (int first = 0; first < entries.Count; first += batchSize)
        {
            cancel.ThrowIfCancellationRequested();
            int end = Math.Min(entries.Count, first + batchSize);
            var ids = new string[end - first];
            for (int i = first; i < end; i++)
                ids[i - first] = entries[i].AppId.ToString(CultureInfo.InvariantCulture);
            try
            {
                var names = await RequestAsync(
                        $"appdetails?appids={string.Join(',', ids)}&filters=basic",
                        cancel
                    )
                    .ConfigureAwait(false);
                if (names.ValueKind != JsonValueKind.Object)
                    continue;
                for (int i = first; i < end; i++)
                    if (TryData(names, ids[i - first], out var data) && Name(data) is { Length: > 0 } name)
                        entries[i] = entries[i] with { Name = name };
            }
            catch (JsonException)
            {
                // A malformed name batch does not invalidate the original IDs.
            }
            catch (HttpRequestException)
            {
                // Keep the IDs and any names already resolved if the connection drops.
                break;
            }
        }

        cancel.ThrowIfCancellationRequested();
        return entries;
    }

    public void Dispose() => client.Dispose();
}
