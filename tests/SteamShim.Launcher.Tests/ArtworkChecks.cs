using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;

public sealed partial class LauncherTests
{
    [TestMethod]
    public async Task CheckArtworkArrivalDuringFetch()
    {
        var dir = root.CreateSubdirectory("arriving-artwork").FullName;
        var path = Path.Combine(dir, "23.hero.jpg");
        byte[] manual = [255, 216, 255, 79, 255, 217];
        var handler = new CoverHandler { OnRequest = () => File.WriteAllBytes(path, manual) };
        using var http = new HttpClient(handler);
        var store = new CoverStore(http, directory: dir);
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
        var store = new CoverStore(http, directory: dir);
        var file = Path.Combine(dir, "42.hero.jpg");
        File.WriteAllBytes(file, [255, 216, 255, 73, 255, 217]);
        await store.LoadAsync("42", true, default);
        File.WriteAllText(Path.Combine(dir, ".steamshim-artwork-v1"), "unrelated file");
        var updated = await store.LoadAsync("42", true, default, refresh: true);
        Check(
            updated?[3] == 1
                && File.ReadAllBytes(file)[3] == 1
                && (await store.LoadAsync("42", true, default))?[3] == 1,
            "a receipt failure after a successful refresh cannot leave stale data in memory"
        );
        Check(
            File.ReadAllText(Path.Combine(dir, ".steamshim-artwork-v1")) == "unrelated file",
            "conflicting metadata path is preserved"
        );
    }

    [TestMethod]
    public async Task CheckArtworkOwnership()
    {
        var dir = root.CreateSubdirectory("mixed-artwork").FullName;
        using var http = new HttpClient(new CoverHandler());
        var store = new CoverStore(http, directory: dir, diskBudget: 12);
        foreach (
            var name in new[] { "0.cover.jpg", "00042.hero.jpg", "+7.cover.jpg", "91.cover.jpg", "notes.jpg" }
        )
            File.WriteAllText(Path.Combine(dir, name), "keep");
        await store.LoadAsync("1", false, default);
        var edited = Path.Combine(dir, "1.cover.jpg");
        File.WriteAllBytes(edited, [255, 216, 255, 42, 255, 217]);
        File.SetLastWriteTimeUtc(edited, DateTime.UtcNow.AddDays(-3));
        await store.LoadAsync("2", false, default);
        var restart = new CoverStore(http, directory: dir, diskBudget: 12);
        await restart.LoadAsync("3", false, default);
        Check(File.ReadAllBytes(edited)[3] == 42, "externally replaced image is preserved");
        Check(!File.Exists(Path.Combine(dir, "2.cover.jpg")), "old owned image can be evicted after restart");
        foreach (
            var name in new[] { "0.cover.jpg", "00042.hero.jpg", "+7.cover.jpg", "91.cover.jpg", "notes.jpg" }
        )
            Check(File.ReadAllText(Path.Combine(dir, name)) == "keep", "preserve foreign artwork " + name);
    }

    [TestMethod]
    public async Task CheckBusyArtworkCache()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var dir = root.CreateSubdirectory("busy-art").FullName;
        using var http = new HttpClient(new CoverHandler());
        var store = new CoverStore(http, directory: dir, diskBudget: 12);
        var oldest = Path.Combine(dir, "1.cover.jpg");
        var other = Path.Combine(dir, "2.cover.jpg");
        await store.LoadAsync("1", false, default);
        await store.LoadAsync("2", false, default);
        File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddDays(-1));
        using var reading = File.OpenRead(oldest);
        var added = await store.LoadAsync("3", false, default, refresh: true);
        Check(
            added != null && File.Exists(Path.Combine(dir, "3.cover.jpg")),
            "locked neighbor does not break manual refresh"
        );
        Check(!File.Exists(other) && File.Exists(oldest), "locked oldest skipped to enforce budget");
    }

    private sealed class CoverHandler : HttpMessageHandler
    {
        internal int Calls;
        internal Action? OnRequest;
        internal byte Marker = 1;
        internal bool Fail;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req,
            CancellationToken cancel
        )
        {
            Interlocked.Increment(ref Calls);
            OnRequest?.Invoke();
            var result = new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([255, 216, 255, Marker, 255, 217]),
            };
            result.Content.Headers.ContentType = new("image/jpeg");
            return Task.FromResult(result);
        }
    }

    [TestMethod]
    public async Task CheckArtworkCache()
    {
        var dir = root.CreateSubdirectory("artwork").FullName;
        var handler = new CoverHandler();
        using var http = new HttpClient(handler);
        CoverStore NewStore() => new(http, directory: dir, decodable: b => b[3] != 99, diskBudget: 20);
        var store = NewStore();
        Check(
            await store.LoadAsync("bad", true, default) == null && handler.Calls == 0,
            "invalid IDs never start downloads"
        );
        var batch = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => store.LoadAsync("42", true, default))
        );
        Check(batch.All(v => v?[3] == 1) && handler.Calls == 1, "one cover request for overlapping readers");
        var file = Path.Combine(dir, "42.hero.jpg");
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
        var keep = Path.Combine(dir, "unrelated.jpg");
        File.WriteAllText(keep, "untouched");
        for (int i = 1; i <= 110; i++)
            await store.LoadAsync(i.ToString(), false, default);
        Check(store.Count <= 96 && store.Size <= CoverStore.Budget, "bounded memory cache");
        Check(
            Directory.GetFiles(dir, "*.jpg").Length <= 4 && File.ReadAllText(keep) == "untouched",
            "eviction respects disk budget and unrelated files"
        );
    }
}
