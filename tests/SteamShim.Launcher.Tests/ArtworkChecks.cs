using System.Net;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;

public sealed partial class LauncherTests
{
    [TestMethod]
    public async Task CheckArtworkArrivalDuringFetch()
    {
        var dir = root.CreateSubdirectory("arriving-artwork").FullName;
        var previews = Directory.CreateDirectory(Path.Combine(dir, "23", "Artwork")).FullName;
        var path = Path.Combine(previews, "hero.jpg");
        byte[] manual = [255, 216, 255, 79, 255, 217];
        var handler = new CoverHandler { OnRequest = () => File.WriteAllBytes(path, manual) };
        using var http = new HttpClient(handler);
        var store = new CoverStore(http, gamesRoot: dir);
        var shown = await store.LoadAsync("23", true, default);
        Check(
            File.ReadAllBytes(path).SequenceEqual(manual) && shown?.SequenceEqual(manual) == true,
            "artwork placed during a download must win on disk and in memory"
        );
        handler.OnRequest = null;
        Check(
            (await store.LoadAsync("23", true, default))?[3] == 79 && handler.Calls == 1,
            "the inserted image stays cached"
        );
        Check(
            (await store.LoadAsync("23", true, default, refresh: true))?[3] == 1
                && File.ReadAllBytes(path)[3] == 1,
            "explicit refresh can replace the image"
        );
    }

    [TestMethod]
    public async Task CheckArtworkReceiptFailure()
    {
        var dir = root.CreateSubdirectory("artwork-receipts-busy").FullName;
        var handler = new CoverHandler();
        using var http = new HttpClient(handler);
        var store = new CoverStore(http, gamesRoot: dir);
        var previews = Directory.CreateDirectory(Path.Combine(dir, "42", "Artwork")).FullName;
        var file = Path.Combine(previews, "hero.jpg");
        File.WriteAllBytes(file, [255, 216, 255, 73, 255, 217]);
        await store.LoadAsync("42", true, default);
        var receiptFolder = Path.Combine(previews, ".steamshim-artwork-v1");
        File.WriteAllText(receiptFolder, "unrelated file");
        var updated = await store.LoadAsync("42", true, default, refresh: true);
        Check(
            updated?[3] == 1
                && File.ReadAllBytes(file)[3] == 1
                && (await store.LoadAsync("42", true, default))?[3] == 1,
            "a receipt failure after a successful refresh cannot leave stale data in memory"
        );
        Check(File.ReadAllText(receiptFolder) == "unrelated file", "conflicting metadata path is preserved");
    }

    [TestMethod]
    public async Task CheckArtworkOwnership()
    {
        var dir = root.CreateSubdirectory("mixed-artwork").FullName;
        using var http = new HttpClient(new CoverHandler());
        var store = new CoverStore(http, gamesRoot: dir, diskBudget: 12);
        var previews = Directory.CreateDirectory(Path.Combine(dir, "1", "Artwork")).FullName;
        foreach (
            var name in new[] { "0.cover.jpg", "00042.hero.jpg", "+7.cover.jpg", "91.cover.jpg", "notes.jpg" }
        )
            File.WriteAllText(Path.Combine(previews, name), "keep");
        await store.LoadAsync("1", false, default);
        var edited = Path.Combine(previews, "cover.jpg");
        File.WriteAllBytes(edited, [255, 216, 255, 42, 255, 217]);
        File.SetLastWriteTimeUtc(edited, DateTime.UtcNow.AddDays(-3));
        await store.LoadAsync("2", false, default);
        var restart = new CoverStore(http, gamesRoot: dir, diskBudget: 12);
        await restart.LoadAsync("3", false, default);
        Check(File.ReadAllBytes(edited)[3] == 42, "externally replaced image is preserved");
        Check(
            !File.Exists(Path.Combine(dir, "2", "Artwork", "cover.jpg")),
            "old owned image can be evicted after restart"
        );
        foreach (
            var name in new[] { "0.cover.jpg", "00042.hero.jpg", "+7.cover.jpg", "91.cover.jpg", "notes.jpg" }
        )
            Check(
                File.ReadAllText(Path.Combine(previews, name)) == "keep",
                "preserve foreign artwork " + name
            );
    }

    [TestMethod]
    public async Task CheckBusyArtworkCache()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var dir = root.CreateSubdirectory("busy-art").FullName;
        using var http = new HttpClient(new CoverHandler());
        var store = new CoverStore(http, gamesRoot: dir, diskBudget: 12);
        var oldest = Path.Combine(dir, "1", "Artwork", "cover.jpg");
        var other = Path.Combine(dir, "2", "Artwork", "cover.jpg");
        await store.LoadAsync("1", false, default);
        await store.LoadAsync("2", false, default);
        File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddDays(-1));
        using var reading = File.OpenRead(oldest);
        var added = await store.LoadAsync("3", false, default, refresh: true);
        Check(
            added != null && File.Exists(Path.Combine(dir, "3", "Artwork", "cover.jpg")),
            "locked neighbor does not break manual refresh"
        );
        Check(!File.Exists(other) && File.Exists(oldest), "locked oldest skipped to enforce budget");
    }

    private sealed class CoverHandler : HttpMessageHandler
    {
        internal int Calls;
        internal readonly List<Uri> Requests = [];
        internal string? ItemResponse;
        internal Action? OnRequest;
        internal byte Marker = 1;
        internal bool Fail;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req,
            CancellationToken cancel
        )
        {
            Interlocked.Increment(ref Calls);
            Requests.Add(req.RequestUri!);
            OnRequest?.Invoke();
            if (req.RequestUri!.Host == "api.steampowered.com" && ItemResponse != null)
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ItemResponse) }
                );
            var result = new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([255, 216, 255, Marker, 255, 217]),
            };
            result.Content.Headers.ContentType = new("image/jpeg");
            return Task.FromResult(result);
        }
    }

    private static string IconResponse(uint id, string hash) => $$$"""
        {"response":{"store_items":[{"success":1,"appid":{{{id}}},"assets":{"community_icon":"{{{hash}}}"}}]}}
        """;

    [TestMethod]
    public async Task CommunityIconCacheAndManualRefresh()
    {
        var dir = root.CreateSubdirectory("icons").FullName;
        const string first = "95be6d131fc61f145797317ca437c9765f24b41c";
        var handler = new CoverHandler { ItemResponse = IconResponse(70, first) };
        using var http = new HttpClient(handler);
        CoverStore NewStore() => new(http, gamesRoot: dir, decodable: b => b[3] != 99);
        var store = NewStore();
        const ArtworkKind icon = ArtworkKind.Icon;
        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => store.LoadAsync("070", icon, default))
        );
        Check(
            results.All(result => result?[3] == 1) && handler.Calls == 2,
            "one lookup and JPEG for concurrent icon requests"
        );
        var request = handler.Requests[0];
        using var doc = JsonDocument.Parse(Uri.UnescapeDataString(request.Query.Split('=')[1]));
        Check(
            request.GetLeftPart(UriPartial.Path)
                == "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/"
                && doc.RootElement.GetProperty("ids")[0].GetProperty("appid").GetUInt32() == 70
                && doc.RootElement.GetProperty("data_request").GetProperty("include_assets").GetBoolean(),
            "lookup asks for the active game's assets"
        );
        Check(
            handler.Requests[1].AbsoluteUri
                == $"https://shared.fastly.steamstatic.com/community_assets/images/apps/70/{first}.jpg",
            "community image uses the app-specific hash"
        );
        var path = Path.Combine(dir, "70", "Artwork", "icon.jpg");
        Check(
            File.Exists(path)
                && (await NewStore().LoadAsync("70", icon, default))?[3] == 1
                && handler.Calls == 2,
            "icon cache works across restarts without a network request"
        );
        handler.Marker = 2;
        await store.LoadAsync("70", ArtworkKind.Cover, default);
        await store.LoadAsync("70", ArtworkKind.Hero, default);
        Check(
            store.Count == 3 && (await store.LoadAsync("70", icon, default))?[3] == 1,
            "the three artwork types keep independent cache entries"
        );
        var updated = new string('b', 40);
        handler.ItemResponse = IconResponse(70, updated);
        handler.Marker = 3;
        Check(
            (await store.LoadAsync("70", icon, default, refresh: true))?[3] == 3
                && handler.Requests[^1].AbsolutePath.EndsWith(updated + ".jpg", StringComparison.Ordinal)
                && File.ReadAllBytes(path)[3] == 3
                && File.ReadAllBytes(Path.Combine(dir, "70", "Artwork", "cover.jpg"))[3] == 2,
            "explicit refresh fetches the new hash and replaces only the icon"
        );
        handler.Marker = 99;
        Check(
            await store.LoadAsync("70", icon, default, refresh: true) == null
                && (await store.LoadAsync("70", icon, default))?[3] == 3
                && File.ReadAllBytes(path)[3] == 3,
            "a bad replacement cannot erase the last good icon"
        );
    }

    [TestMethod]
    public async Task MissingCommunityIconLeavesFallbackAvailable()
    {
        var handler = new CoverHandler();
        using var http = new HttpClient(handler);
        var store = new CoverStore(http);
        Check(
            await store.LoadAsync("0", ArtworkKind.Icon, default) == null && handler.Calls == 0,
            "no icon requests without a valid App ID"
        );
        foreach (
            var reply in new[]
            {
                "invalid json",
                "{}",
                IconResponse(71, new string('a', 40)),
                IconResponse(70, ""),
                IconResponse(70, new string('z', 40)),
            }
        )
        {
            handler.ItemResponse = reply;
            var before = handler.Calls;
            Check(
                await store.LoadAsync("70", ArtworkKind.Icon, default, refresh: true) == null
                    && handler.Calls == before + 1,
                "invalid asset metadata cannot start an image download"
            );
        }
        handler.ItemResponse = "{}";
        var count = handler.Calls;
        await store.LoadAsync("70", ArtworkKind.Icon, default);
        await store.LoadAsync("70", ArtworkKind.Icon, default);
        Check(handler.Calls == count + 1, "cache a missing icon briefly");
        Check(
            await store.LoadAsync("70", ArtworkKind.Cover, default) != null,
            "a missing icon does not block the cover fallback"
        );
    }

    [TestMethod]
    public async Task CheckArtworkCache()
    {
        var dir = root.CreateSubdirectory("artwork").FullName;
        var handler = new CoverHandler();
        using var http = new HttpClient(handler);
        CoverStore NewStore() => new(http, gamesRoot: dir, decodable: b => b[3] != 99, diskBudget: 20);
        var store = NewStore();
        foreach (var invalid in new[] { "bad", "42\0", "+42", "4294967296", "0" })
            Check(
                await store.LoadAsync(invalid, true, default) == null && handler.Calls == 0,
                "invalid IDs never start downloads or use a cached image"
            );
        var batch = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => store.LoadAsync("42", true, default))
        );
        Check(batch.All(v => v?[3] == 1) && handler.Calls == 1, "one cover request for overlapping readers");
        var file = Path.Combine(dir, "42", "Artwork", "hero.jpg");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddYears(-1));
        handler.Marker = 2;
        store = NewStore();
        Check(
            (await store.LoadAsync("42", true, default))?[3] == 1 && handler.Calls == 1,
            "disk hit across restart, no automatic refresh"
        );
        Check(
            (await store.LoadAsync("42", true, default, true))?[3] == 2 && File.ReadAllBytes(file)[3] == 2,
            "explicit refresh replaces file"
        );
        handler.Fail = true;
        Check(
            await store.LoadAsync("42", true, default, true) == null && File.ReadAllBytes(file)[3] == 2,
            "outage preserves disk cache"
        );
        handler.Fail = false;
        handler.Marker = 99;
        Check(
            await store.LoadAsync("42", true, default, true) == null
                && (await NewStore().LoadAsync("42", true, default))?[3] == 2,
            "undecodable replacement preserves earlier image"
        );
        handler.Marker = 3;
        var keep = Path.Combine(dir, "42", "Artwork", "unrelated.jpg");
        File.WriteAllText(keep, "untouched");
        for (int i = 1; i <= 110; i++)
            await store.LoadAsync(i.ToString(), false, default);
        Check(store.Count <= 96 && store.Size <= CoverStore.Budget, "bounded memory cache");
        Check(
            Directory.GetFiles(dir, "*.jpg", SearchOption.AllDirectories).Length <= 4
                && File.ReadAllText(keep) == "untouched",
            "eviction respects disk budget and unrelated files"
        );
    }
}
