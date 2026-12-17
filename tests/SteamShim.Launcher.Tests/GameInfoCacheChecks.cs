using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;

public sealed partial class LauncherTests
{
    private static void QueueGameInfo(StoreStub stub)
    {
        stub.Replies.Enqueue("""{"70":{"data":{"steam_appid":70,"short_description":"Saved"}}}""");
        stub.Replies.Enqueue("""<div class="app_tag">Classic</div>""");
    }

    [TestMethod]
    public async Task GameInfoRejectsBrokenCacheAndRecoversAfterRefresh()
    {
        var stub = new StoreStub();
        using var http = new HttpClient(stub);
        QueueGameInfo(stub);
        await new GameInfoStore(http, root.FullName).LoadAsync(70, default);
        var path = root.GetFiles("*.json", SearchOption.AllDirectories).Single().FullName;
        var valid = File.ReadAllText(path);

        foreach (
            var (reason, data) in new[]
            {
                ("truncated", valid[..^1]),
                ("oversized", valid.PadRight(32 * 1024 + 1)),
                ("empty description", valid.Replace("Saved", "")),
                ("too many tags", valid.Replace("\"Classic\"", "\"a\",\"b\",\"c\",\"d\",\"e\"")),
                ("null tag", valid.Replace("\"Classic\"", "null")),
            }
        )
        {
            File.WriteAllText(path, data);
            var cached = await new GameInfoStore(http, root.FullName).ReadCachedAsync(70, default);
            Check(
                cached == null && File.ReadAllText(path) == data,
                $"ignore {reason} without editing the cache"
            );
        }
        Check(stub.Requests.Count == 2, "reading the cache alone does not fetch metadata");

        QueueGameInfo(stub);
        await new GameInfoStore(http, root.FullName).LoadAsync(70, default);
        var reopened = await new GameInfoStore(http, root.FullName).ReadCachedAsync(70, default);
        Check(
            reopened?.Info is { Description: "Saved", Tags: ["Classic"] } && stub.Requests.Count == 4,
            "a valid response replaces the broken entry and survives a restart"
        );
    }

    [TestMethod]
    public async Task CanceledGameInfoRefreshPreservesLastGoodEntry()
    {
        var stub = new StoreStub();
        using var seed = new HttpClient(stub);
        QueueGameInfo(stub);
        await new GameInfoStore(seed, root.FullName).LoadAsync(70, default);
        var path = root.GetFiles("*.json", SearchOption.AllDirectories).Single().FullName;
        var before = File.ReadAllBytes(path);

        var paused = new PausedInfo();
        using var http = new HttpClient(paused);
        using var stop = new CancellationTokenSource();
        var store = new GameInfoStore(http, root.FullName);
        var request = store.LoadAsync(70, stop.Token, refresh: true);
        try
        {
            await paused.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop.Cancel();
            await request.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            paused.Resume.TrySetResult();
        }
        var cached = await store.ReadCachedAsync(70, default);
        Check(request.IsCanceled, "cancellation reaches the caller during refresh");
        Check(
            cached?.Info is { Description: "Saved", Tags: ["Classic"] }
                && File.ReadAllBytes(path).AsSpan().SequenceEqual(before),
            "cancellation preserves memory and disk contents"
        );
    }

    [TestMethod]
    public async Task GameInfoRemainsInMemoryWhenCacheDirectoryIsBlocked()
    {
        var blocked = Path.Combine(root.FullName, "cache");
        File.WriteAllText(blocked, "keep");
        var stub = new StoreStub();
        using var http = new HttpClient(stub);
        QueueGameInfo(stub);
        var store = new GameInfoStore(http, blocked);
        var fresh = await store.LoadAsync(70, default);
        var cached = await store.LoadAsync(70, default);
        Check(
            fresh.Updated == 2 && cached.Updated == 0 && cached.Info?.Description == "Saved",
            "a disk error still allows in-memory reuse"
        );
        Check(stub.Requests.Count == 2 && File.ReadAllText(blocked) == "keep", "preserve the blocking file");
    }
}
