using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SteamShim.Shell.Library;

namespace SteamShim.DesktopUI;

public sealed record StoreItem(uint Id, string Name)
{
    public string IdText { get; } = Id.ToString(CultureInfo.InvariantCulture);
}

internal sealed record AddOnList(string Title, IReadOnlyList<StoreItem> Items);

// Public store metadata only. No account data or authentication is needed.
internal sealed class StoreSearch(HttpClient http, TimeSpan? lifetime = null)
{
    private const int GameType = 0;
    private const int DlcType = 4;
    private readonly PublicStoreClient store = new(http, lifetime);
    public static StoreSearch Default { get; } = new(PublicStoreClient.CreateClient());

    private static string Country()
    {
        var country = RegionInfo.CurrentRegion.TwoLetterISORegionName;
        return country.Length == 2 && country.All(char.IsAsciiLetter) ? country : "US";
    }

    private Task<JsonElement> GetStoreAsync(string query, CancellationToken token) =>
        store.GetAsync("https://store.steampowered.com/api/" + query + "&l=english&cc=" + Country(), token);

    private static string Text(JsonElement entry, string field) =>
        entry.ValueKind == JsonValueKind.Object
        && entry.TryGetProperty(field, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Replace('\r', ' ').Replace('\n', ' ').Trim()
            : "";

    private static uint Id(JsonElement entry, string field)
    {
        if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty(field, out var value))
            return 0;
        if (PublicStoreClient.TryId(value, out var number))
            return number;
        return value.ValueKind == JsonValueKind.String && IsId(value.GetString()!, out var id) ? id : 0;
    }

    private static IReadOnlyList<StoreItem> ReadAddOns(JsonElement list, bool requireComplete)
    {
        if (list.ValueKind != JsonValueKind.Array)
            throw new JsonException();
        var seen = new HashSet<uint>();
        var result = new List<StoreItem>();
        foreach (var row in list.EnumerateArray())
        {
            var id = Id(row, "id");
            var name = PublicStoreClient.Name(row);
            if (requireComplete && (id == 0 || name.Length == 0))
                throw new JsonException("Incomplete DLC list.");
            if (id > 0 && name.Length > 0 && seen.Add(id))
                result.Add(new StoreItem(id, name));
        }
        return result;
    }

    private async Task<StoreItem?> Details(uint id, string expectedType, CancellationToken token)
    {
        var doc = await GetStoreAsync($"appdetails?appids={id}&filters=basic", token);
        if (
            !doc.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out var app)
            || !app.TryGetProperty("data", out var data)
            || Id(data, "steam_appid") != id
            || Text(data, "type") != expectedType
            || PublicStoreClient.Name(data) is not { Length: > 0 } name
        )
            return null;
        return new StoreItem(id, name);
    }

    internal static bool IsId(string query, out uint id) =>
        uint.TryParse(query.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    internal static bool IsLookupError(Exception error) =>
        error
            is HttpRequestException
                or OperationCanceledException
                or JsonException
                or InvalidOperationException
                or FormatException
                or IOException;

    public async Task<IReadOnlyList<StoreItem>> SearchGamesAsync(string query, CancellationToken token)
    {
        query = query.Trim();
        if (IsId(query, out var id))
        {
            var game = await Details(id, "game", token);
            return game == null ? [] : [game];
        }
        return (await SuggestionsAsync(query, false, token)).Items;
    }

    public async Task<AddOnList> SearchDlcAsync(string query, CancellationToken token)
    {
        query = query.Trim();
        if (IsId(query, out var id))
            return await AddOnsAsync(id, token);
        var matches = await SuggestionsAsync(query, true, token);
        // A game title can locate its catalog, but the game is never a selectable row.
        if (matches.ExactGame is uint gameId)
            return await AddOnsAsync(gameId, token, allowDirectDlc: false);
        return new("DLC results", matches.Items);
    }

    private async Task<(IReadOnlyList<StoreItem> Items, uint? ExactGame)> SuggestionsAsync(
        string query,
        bool dlc,
        CancellationToken token
    )
    {
        if (query.Length == 0 || query.All(char.IsAsciiDigit))
            return ([], null);
        var input = new JsonObject
        {
            ["query_name"] = "GameSearch",
            ["context"] = new JsonObject { ["country_code"] = Country(), ["language"] = "english" },
            ["search_term"] = query,
            ["max_results"] = 50,
            ["filters"] = new JsonObject
            {
                ["type_filters"] = new JsonObject
                {
                    ["include_apps"] = true,
                    ["include_games"] = true,
                    ["include_dlc"] = dlc,
                },
            },
            ["data_request"] = new JsonObject(),
        }.ToJsonString();
        const string endpoint =
            "https://api.steampowered.com/IStoreQueryService/SearchSuggestions/v1/?input_json=";
        var doc = await store.GetAsync(endpoint + Uri.EscapeDataString(input), token);
        if (!doc.TryGetProperty("response", out var response))
            throw new JsonException();
        if (!response.TryGetProperty("store_items", out var rows))
        {
            if (
                response.TryGetProperty("metadata", out var meta)
                && meta.TryGetProperty("total_matching_records", out var count)
                && count.GetInt32() == 0
            )
                return ([], null);
            throw new JsonException();
        }
        var seen = new HashSet<uint>();
        var items = new List<StoreItem>();
        uint? exactGame = null;
        foreach (var row in rows.EnumerateArray())
        {
            // Steam may also return demos, soundtracks, packages or non-game applications.
            if (
                row.ValueKind != JsonValueKind.Object
                || !row.TryGetProperty("item_type", out var kind)
                || kind.ValueKind != JsonValueKind.Number
                || !kind.TryGetInt32(out var kindId)
                || kindId != 0
                || !row.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.Number
                || !type.TryGetInt32(out var product)
                || Id(row, "success") != 1
                || !row.TryGetProperty("visible", out var visible)
                || visible.ValueKind != JsonValueKind.True
            )
                continue;
            var id = Id(row, "appid");
            var name = PublicStoreClient.Name(row);
            if (id == 0 || name.Length == 0)
                continue;
            if (dlc && product == GameType && name.Equals(query, StringComparison.OrdinalIgnoreCase))
                exactGame ??= id;
            if (product == (dlc ? DlcType : GameType) && seen.Add(id))
                items.Add(new StoreItem(id, name));
        }
        return (items, exactGame);
    }

    public async Task<AddOnList> AddOnsAsync(uint id, CancellationToken token, bool allowDirectDlc = true)
    {
        var doc = await GetStoreAsync($"dlcforapp/?appid={id}", token);
        var root = doc;
        if (Id(root, "status") != 1 || Id(root, "appid") != id)
            return new("", []);
        var title = PublicStoreClient.Name(root);
        if (root.TryGetProperty("dlc", out var dlc) && dlc.ValueKind == JsonValueKind.Array)
        {
            var items = ReadAddOns(dlc, requireComplete: !allowDirectDlc)
                .Where(item => item.Id != id)
                .ToArray();
            if (items.Length > 0)
                return new(title, items);
        }
        if (!allowDirectDlc)
            return new(title, []);
        // A direct lookup can be the add-on itself, even when it has no children.
        var match = await Details(id, "dlc", token);
        return match != null ? new("DLC result", [match]) : new(title, []);
    }

    public static string[] FilterWords(string filter) =>
        filter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public static bool Matches(StoreItem item, string[] words)
    {
        foreach (var word in words)
            if (
                !item.Name.Contains(word, StringComparison.OrdinalIgnoreCase)
                && !item.IdText.Contains(word, StringComparison.Ordinal)
            )
                return false;
        return true;
    }
}
