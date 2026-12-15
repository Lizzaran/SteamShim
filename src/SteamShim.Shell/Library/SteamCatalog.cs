using System.Net.Http.Json;
using System.Text.Json;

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
    private readonly HttpClient client = new(new SocketsHttpHandler { UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    public async Task<IList<AppIdSuggestion>> SearchAppIdAsync(string term, CancellationToken cancel)
    {
        var url =
            $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(term)}&l=english&cc=US";
        using var response = await client.GetAsync(url, cancel);
        if (!response.IsSuccessStatusCode)
        {
            return Array.Empty<AppIdSuggestion>();
        }

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancel),
            cancellationToken: cancel
        );
        if (
            !document.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array
        )
        {
            return Array.Empty<AppIdSuggestion>();
        }

        var suggestions = new List<AppIdSuggestion>();
        foreach (var item in items.EnumerateArray().Take(20))
        {
            if (!item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            var name = item.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? "" : "";
            suggestions.Add(new AppIdSuggestion(id.GetInt64(), name));
        }

        return suggestions;
    }

    /// <summary>
    /// Fetches the DLC AppIDs attached to a game via the public appdetails
    /// endpoint and resolves their names. Unresolvable names stay empty - the
    /// INI only needs the IDs.
    /// </summary>
    public async Task<IList<DlcEntry>> FetchDlcAsync(long appId, CancellationToken cancel)
    {
        var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&l=english&cc=US";
        using var response = await client.GetAsync(url, cancel);
        if (!response.IsSuccessStatusCode)
        {
            return Array.Empty<DlcEntry>();
        }

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancel),
            cancellationToken: cancel
        );
        if (
            !document.RootElement.TryGetProperty(appId.ToString(), out var app)
            || !app.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("dlc", out var dlc)
            || dlc.ValueKind != JsonValueKind.Array
        )
        {
            return Array.Empty<DlcEntry>();
        }

        var ids = dlc.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.Number)
            .Select(e => e.GetInt64())
            .Distinct()
            .ToList();
        if (ids.Count == 0)
        {
            return Array.Empty<DlcEntry>();
        }

        // Resolve names in batches ( the endpoint accepts a comma separated list ).
        var names = new Dictionary<long, string>();
        foreach (var batch in ids.Chunk(20))
        {
            var batchUrl =
                $"https://store.steampowered.com/api/appdetails?appids={string.Join(',', batch.Select(i => i.ToString()))}&filters=basic&l=english&cc=US";
            using var batchResponse = await client.GetAsync(batchUrl, cancel);
            if (!batchResponse.IsSuccessStatusCode)
            {
                continue;
            }

            using var batchDocument = await JsonDocument.ParseAsync(
                await batchResponse.Content.ReadAsStreamAsync(cancel),
                cancellationToken: cancel
            );
            foreach (var property in batchDocument.RootElement.EnumerateObject())
            {
                if (
                    property.Value.TryGetProperty("data", out var entryData)
                    && entryData.ValueKind == JsonValueKind.Object
                    && entryData.TryGetProperty("name", out var entryName)
                    && long.TryParse(property.Name, out var entryId)
                )
                {
                    names[entryId] = entryName.GetString() ?? "";
                }
            }
        }

        return ids.Select(id => new DlcEntry(id, names.GetValueOrDefault(id, ""))).ToList();
    }

    public void Dispose() => client.Dispose();
}
