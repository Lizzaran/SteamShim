using System.Net;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.DesktopUI;

public sealed partial class DataChecks
{
    private sealed class StoreStub : HttpMessageHandler
    {
        public readonly Queue<string> Replies = new();
        public readonly List<Uri> Requests = [];
        public HttpStatusCode Code = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req,
            CancellationToken cancel
        )
        {
            cancel.ThrowIfCancellationRequested();
            Requests.Add(req.RequestUri!);
            return Task.FromResult(
                new HttpResponseMessage(Code) { Content = new StringContent(Replies.Dequeue()) }
            );
        }
    }

    [TestMethod]
    public async Task CheckStoreSearch()
    {
        var stub = new StoreStub();
        using var http = new HttpClient(stub);
        var store = new StoreSearch(http, TimeSpan.Zero);
        var token = CancellationToken.None;
        Check(
            (await store.SearchGamesAsync("  ", token)).Count == 0 && stub.Requests.Count == 0,
            "no empty store request"
        );
        Check(
            (await store.SearchGamesAsync("4294967296", token)).Count == 0 && stub.Requests.Count == 0,
            "reject oversized numeric ID"
        );
        const string mixed = """
            {"response":{"store_items":[
              {"success":1,"visible":true,"item_type":0,"type":0,"appid":13,"name":"A & B"},
              {"success":1,"visible":true,"item_type":0,"type":0,"appid":13,"name":"Duplicate"},
              {"success":1,"visible":true,"item_type":0,"type":1,"appid":14,"name":"Demo"},
              {"success":1,"visible":true,"item_type":0,"type":4,"appid":15,"name":"Extension"},
              {"success":1,"visible":true,"item_type":0,"type":4,"appid":15,"name":"Duplicate DLC"},
              {"success":1,"visible":true,"item_type":0,"type":11,"appid":16,"name":"Soundtrack"},
              {"success":1,"visible":true,"item_type":0,"type":3,"appid":17,"name":"Software"},
              {"success":1,"visible":true,"item_type":0,"appid":18,"name":"No product type"},
              {"success":1,"visible":true,"item_type":1,"type":0,"appid":19,"name":"Package"},
              {"success":1,"visible":false,"item_type":0,"type":0,"appid":20,"name":"Hidden"},
              {"success":1,"visible":true,"item_type":0,"type":0,"appid":0,"name":"Broken"}
            ]}}
            """;
        stub.Replies.Enqueue(mixed);
        var result = await store.SearchGamesAsync(" A & B ", token);
        Check(result.Single() == new StoreItem(13, "A & B"), "only visible games with unique IDs");
        var url = stub.Requests.Single();
        using var request = JsonDocument.Parse(Uri.UnescapeDataString(url.Query.Split('=', 2)[1]));
        var payload = request.RootElement;
        Check(
            url.Scheme == "https"
                && url.Host == "api.steampowered.com"
                && payload.GetProperty("search_term").GetString() == "A & B"
                && payload.GetProperty("context").GetProperty("country_code").GetString()?.Length == 2
                && !payload
                    .GetProperty("filters")
                    .GetProperty("type_filters")
                    .GetProperty("include_dlc")
                    .GetBoolean(),
            "encoded search requests games only with region"
        );
        stub.Replies.Enqueue(mixed);
        var dlc = await store.SearchDlcAsync("Extension", token);
        Check(
            dlc.Items.Single() == new StoreItem(15, "Extension"),
            "DLC name search hides games and duplicate IDs"
        );
        stub.Replies.Enqueue(mixed);
        stub.Replies.Enqueue(
            """{"status":1,"appid":"13","name":"A & B","dlc":[{"id":13,"name":"Base"},{"id":15,"name":"Extension"},{"id":21,"name":"Another"}]}"""
        );
        var catalog = await store.SearchDlcAsync("a & b", token);
        Check(
            catalog.Items.Select(row => row.Id).SequenceEqual(new uint[] { 15, 21 }),
            "exact title expands catalog excluding base game"
        );
        stub.Replies.Enqueue("""{"response":{"metadata":{"total_matching_records":0}}}""");
        Check((await store.SearchGamesAsync("none", token)).Count == 0, "empty game results");
        stub.Replies.Enqueue("""{"response":{"metadata":{"total_matching_records":0}}}""");
        Check((await store.SearchDlcAsync("none", token)).Items.Count == 0, "empty DLC results");
        foreach (var type in new[] { "dlc", "demo", "music", "application", "" })
        {
            stub.Replies.Enqueue(
                JsonSerializer.Serialize(
                    new Dictionary<string, object>
                    {
                        ["15"] = new
                        {
                            success = true,
                            data = new
                            {
                                steam_appid = 15,
                                name = "Other",
                                type,
                            },
                        },
                    }
                )
            );
            Check((await store.SearchGamesAsync("15", token)).Count == 0, "reject non-game ID " + type);
        }
        stub.Replies.Enqueue(
            """{"13":{"success":true,"data":{"name":"A & B","steam_appid":13,"type":"game"}}}"""
        );
        Check((await store.SearchGamesAsync("0013", token)).Single().Id == 13, "direct number lookup");
        stub.Replies.Enqueue("""{"14":{"success":false}}""");
        Check((await store.SearchGamesAsync("14", token)).Count == 0, "unknown ID");
        stub.Replies.Enqueue(
            """{"status":1,"appid":"13","name":"Game","dlc":[{"id":42,"name":"Two Words"},{"id":"42","name":"Duplicate"},{"id":43,"name":"Example\nline"},{"name":"oops"}]}"""
        );
        var list = await store.AddOnsAsync(13, token);
        Check(
            list.Title == "Game" && list.Items.Count == 2 && list.Items[1].Name == "Example line",
            "DLC metadata with string parent ID"
        );
        Check(
            StoreSearch.Matches(list.Items[0], StoreSearch.FilterWords("wor TWO 42"))
                && !StoreSearch.Matches(list.Items[0], StoreSearch.FilterWords("two 43")),
            "all filter words match independently"
        );
        stub.Replies.Enqueue("""{"status":1,"appid":15,"dlc":[{"id":99,"name":"unrelated"}]}""");
        Check((await store.AddOnsAsync(13, token)).Items.Count == 0, "never accept another game's results");
        stub.Replies.Enqueue("""{"status":1,"appid":"42","name":"Two Words","dlc":[]}""");
        stub.Replies.Enqueue("""{"42":{"data":{"type":"dlc","steam_appid":42,"name":"Two Words"}}}""");
        Check((await store.AddOnsAsync(42, token)).Items.Single().Id == 42, "direct DLC lookup");
        stub.Replies.Enqueue(
            """{"status":1,"appid":"13","name":"Game","dlc":[{"id":"13","name":"Base"},{"id":"00042","name":"First"},{"id":42,"name":"Again"},{"id":43,"name":"First"}]}"""
        );
        var all = await store.AddOnsAsync(13, token, allowDirectDlc: false);
        Check(
            all.Items.Select(item => item.Id).SequenceEqual(new uint[] { 42, 43 }),
            "bulk lookup excludes the base game and keeps one row per numeric DLC ID"
        );
        Check(all.Items.First().Name == "First", "first name wins when store IDs repeat");
        stub.Replies.Enqueue("""{"status":1,"appid":13,"dlc":[{"id":42,"name":"First"},{"id":43}]}""");
        var incomplete = false;
        try
        {
            await store.AddOnsAsync(13, token, allowDirectDlc: false);
        }
        catch (JsonException)
        {
            incomplete = true;
        }
        Check(incomplete, "incomplete store data cannot replace a profile list");
        stub.Replies.Enqueue("""{"status":1,"appid":42,"name":"One DLC","dlc":[]}""");
        var calls = stub.Requests.Count;
        var noChildren = await store.AddOnsAsync(42, token, allowDirectDlc: false);
        Check(
            noChildren.Items.Count == 0 && stub.Requests.Count == calls + 1,
            "bulk lookup never imports the requested ID as a single DLC"
        );
        stub.Replies.Enqueue("""{"status":1,"appid":"12","name":"Base","dlc":[]}""");
        stub.Replies.Enqueue("""{"12":{"data":{"type":"game","steam_appid":12,"name":"Base"}}}""");
        Check((await store.AddOnsAsync(12, token)).Items.Count == 0, "base game not misidentified as DLC");
        stub.Replies.Enqueue("invalid");
        var bad = false;
        try
        {
            await store.SearchGamesAsync("test", token);
        }
        catch (JsonException)
        {
            bad = true;
        }
        Check(bad, "invalid response reported");
        stub.Code = HttpStatusCode.TooManyRequests;
        stub.Replies.Enqueue("retry later");
        var throttled = false;
        try
        {
            await store.SearchGamesAsync("test", token);
        }
        catch (HttpRequestException)
        {
            throttled = true;
        }
        Check(throttled, "HTTP error distinguished from no results");
        var canceled = false;
        try
        {
            await store.SearchGamesAsync("cancel", new CancellationToken(true));
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        Check(canceled, "cancellation");
    }
}
