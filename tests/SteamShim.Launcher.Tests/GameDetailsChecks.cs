using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;

public sealed partial class LauncherTests
{
    [TestMethod]
    public void DetailsShowSettingsLocationAndLocalPlayHistory()
    {
        var fresh = new GameCardViewModel(new GameRecord());
        Check(
            fresh.DetailsSummary == "In library · x64"
                && fresh.LastPlayedText == "Not played yet"
                && fresh.LastPlayedAt == null,
            "a new game has no play date"
        );
        var card = new GameCardViewModel(
            new GameRecord
            {
                Arch = "x86",
                ProfileMode = "Standalone",
                LastPlayed = new DateTime(2020, 5, 23, 0, 15, 0, DateTimeKind.Local).ToUniversalTime(),
            }
        );
        Check(
            card.DetailsSummary == "In game folder · x86"
                && card.LastPlayedText == "Last played 23 May 2020"
                && card.LastPlayedAt == "23 May 2020, 00:15",
            "the header and tooltip use the same local date"
        );
    }

    private sealed class PausedInfo : HttpMessageHandler
    {
        internal TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token
        )
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    request.RequestUri!.AbsolutePath.Contains("apphoverpublic")
                        ? """<div class="app_tag">Adventure</div>"""
                        : """{"70":{"data":{"steam_appid":70,"short_description":"Previous game"}}}"""
                ),
            };
        }
    }

    [TestMethod]
    public async Task ManualMetadataRefreshCannotReplaceAnotherSelection()
    {
        var stub = new PausedInfo();
        using var http = new HttpClient(stub);
        var store = new GameInfoStore(http, root.FullName);
        var about = new GameAbout(default, store);
        about.Select(new GameCardViewModel(new GameRecord { AppId = 70 }));
        var refreshing = about.RefreshAsync(70);
        await stub.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        about.Select(new GameCardViewModel(new GameRecord()));
        stub.Resume.TrySetResult();
        Check(
            await refreshing == 2
                && about.Description != "Previous game"
                && !about.HasId
                && about.Tags.Length == 0,
            "a late response never edits the current card"
        );
        var saved = await store.LoadAsync(70, default);
        Check(
            saved.Updated == 0 && saved.Info?.Description == "Previous game",
            "the requested game still receives the refresh"
        );
    }

    [TestMethod]
    public async Task GameInfoRefreshBypassesCachesAndKeepsLastGoodValues()
    {
        var stub = new StoreStub();
        using var http = new HttpClient(stub);
        var store = new GameInfoStore(http, root.FullName);
        Check(
            (await store.LoadAsync(0, default)).Info == null && stub.Requests.Count == 0,
            "skip invalid IDs"
        );
        stub.Replies.Enqueue(
            """
            {"70":{"success":true,"data":{"steam_appid":70,"short_description":" A &amp; B<br> C "}}}
            """
        );
        stub.Replies.Enqueue(
            """
            <div class="app_tag"> Action </div><div class="app_tag">ACTION</div>
            <div class="app_tag">A &amp; B</div><div class="app_tag">FPS</div>
            <div class="app_tag">Sci-fi</div><div class="app_tag">Extra</div>
            """
        );
        var first = await store.LoadAsync(70, default);
        Check(first.Info?.Description == "A & B C" && first.Updated == 2, "plain text and decoded entities");
        Check(
            first.Info!.Tags.SequenceEqual(["Action", "A & B", "FPS", "Sci-fi"]),
            "four unique tags in store order"
        );
        Check(
            stub.Requests.Count == 2
                && stub.Requests.All(u => u.Host == "store.steampowered.com" && u.Scheme == "https"),
            "only public Steam store requests"
        );
        var reopened = await new GameInfoStore(http, root.FullName).LoadAsync(70, default);
        Check(
            reopened.Info?.Description == "A & B C" && stub.Requests.Count == 2,
            "offline reuse across restarts"
        );

        stub.Replies.Enqueue("""{"70":{"data":{"steam_appid":70,"short_description":"Changed"}}}""");
        stub.Replies.Enqueue("""<div class="app_tag">Classic</div>""");
        var fresh = await store.LoadAsync(70, default, refresh: true);
        Check(
            fresh.Info is { Description: "Changed", Tags: ["Classic"] }
                && fresh.Updated == 2
                && stub.Requests.Count == 4,
            "manual refresh bypasses both caches"
        );

        stub.Replies.Enqueue("""{"70":{"data":{"steam_appid":70,"short_description":"Latest"}}}""");
        stub.Replies.Enqueue("No tags here");
        var partial = await store.LoadAsync(70, default, refresh: true);
        Check(
            partial.Info is { Description: "Latest", Tags: ["Classic"] } && partial.Updated == 1,
            "keep tags after a partial refresh"
        );
        stub.Replies.Enqueue("""{"70":{"data":{"steam_appid":71,"short_description":"Wrong game"}}}""");
        var wrong = await store.LoadAsync(70, default, refresh: true);
        Check(wrong.Info?.Description == "Latest" && wrong.Updated == 0, "reject a mismatched App ID");
        var file = root.GetFiles("*.json", SearchOption.AllDirectories).Single();
        File.SetLastWriteTimeUtc(file.FullName, DateTime.UtcNow.AddDays(-9));
        stub.Code = HttpStatusCode.ServiceUnavailable;
        stub.Replies.Enqueue("offline");
        stub.Replies.Enqueue("offline");
        var offline = await new GameInfoStore(http, root.FullName).LoadAsync(70, default);
        Check(
            offline.Info is { Description: "Latest", Tags: ["Classic"] } && offline.Updated == 0,
            "retain expired metadata offline"
        );
    }

    [TestMethod]
    public async Task CachedGameSwitchesSkipTheLoadingMessage()
    {
        var stub = new StoreStub();
        using var http = new HttpClient(stub);
        var initial = new GameInfoStore(http, root.FullName);
        stub.Replies.Enqueue("""{"70":{"data":{"steam_appid":70,"short_description":"First"}}}""");
        stub.Replies.Enqueue("""<div class="app_tag">Action</div>""");
        stub.Replies.Enqueue("""{"50":{"data":{"steam_appid":50,"short_description":"Second"}}}""");
        stub.Replies.Enqueue("""<div class="app_tag">Puzzle</div>""");
        await initial.LoadAsync(70, default);
        await initial.LoadAsync(50, default);

        var about = new GameAbout(default, new GameInfoStore(http, root.FullName));
        var first = new GameCardViewModel(new GameRecord { AppId = 70 });
        var second = new GameCardViewModel(new GameRecord { AppId = 50 });
        var showedLoading = false;
        about.PropertyChanged += (_, _) => showedLoading |= about.Description == "Loading game information…";
        about.Select(first);
        await about.LoadCompletion;
        Check(about.Description == "First" && about.Tags is ["Action"], "disk cache after a restart");
        about.Select(second);
        await about.LoadCompletion;
        Check(about.Description == "Second" && about.Tags is ["Puzzle"], "each game has its own metadata");
        about.Select(first);
        Check(
            about.LoadCompletion.IsCompletedSuccessfully
                && about.Description == "First"
                && about.Tags is ["Action"],
            "memory hits are ready before the selection returns"
        );
        Check(
            !showedLoading && stub.Requests.Count == 4,
            "no loading text or additional requests for cached games"
        );

        stub.Replies.Enqueue("""{"70":{"data":{"steam_appid":70,"short_description":"New"}}}""");
        stub.Replies.Enqueue("""<div class="app_tag">Updated</div>""");
        await about.RefreshAsync(70);
        about.Select(second);
        about.Select(first);
        Check(
            about.Description == "New" && about.Tags is ["Updated"] && stub.Requests.Count == 6,
            "manual refresh also updates the in-memory copy"
        );
    }

    [TestMethod]
    public async Task ExpiredGameInfoStaysVisibleDuringAutomaticRefresh()
    {
        var stub = new StoreStub();
        using var initial = new HttpClient(stub);
        stub.Replies.Enqueue("""{"70":{"data":{"steam_appid":70,"short_description":"Saved"}}}""");
        stub.Replies.Enqueue("""<div class="app_tag">Classic</div>""");
        await new GameInfoStore(initial, root.FullName).LoadAsync(70, default);
        File.SetLastWriteTimeUtc(
            root.GetFiles("*.json", SearchOption.AllDirectories).Single().FullName,
            DateTime.UtcNow.AddDays(-8)
        );

        var paused = new PausedInfo();
        using var http = new HttpClient(paused);
        var about = new GameAbout(default, new GameInfoStore(http, root.FullName));
        about.Select(new GameCardViewModel(new GameRecord { AppId = 70 }));
        await paused.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(
            about.Description == "Saved" && about.Tags is ["Classic"],
            "show saved data during the request"
        );
        paused.Resume.TrySetResult();
        await about.LoadCompletion;
        Check(
            about.Description == "Previous game" && about.Tags is ["Adventure"],
            "replace stale data after the response"
        );
    }

    [TestMethod]
    public async Task GameInfoFollowsTheProfileIdAndClearsOldLinks()
    {
        var stub = new StoreStub();
        using var http = new HttpClient(stub);
        var about = new GameAbout(default, new GameInfoStore(http, root.FullName));
        var game = new GameCardViewModel(new GameRecord { AppId = 70 });
        about.Select(game);
        Check(
            about.StoreUrl?.AbsoluteUri == "https://store.steampowered.com/app/70/"
                && about.GuidesUrl?.AbsoluteUri == "https://steamcommunity.com/app/70/guides/"
                && about.CommunityUrl?.AbsoluteUri == "https://steamcommunity.com/app/70/"
                && about.DatabaseUrl?.AbsoluteUri == "https://steamdb.info/app/70/",
            "links use the active profile ID"
        );
        stub.Replies.Enqueue(
            """
            {"70":{"data":{"steam_appid":70,"short_description":"First","genres":[{"description":"Action"}],
            "categories":[{"description":"Single-player"}]}}}
            """
        );
        stub.Replies.Enqueue("");
        await about.RefreshAsync(70);
        Check(
            about.Description == "First" && about.Tags.SequenceEqual(["Action", "Single-player"]),
            "fallback to store features"
        );
        game.ApplyDetails(new("0050", "new.exe", null));
        Check(
            about.StoreUrl?.AbsolutePath == "/app/50/"
                && about.Description != "First"
                && about.Tags.Length == 0,
            "an external App ID change removes the old description"
        );
        about.Select(null);
        game.ApplyDetails(new("77", "new.exe", null));
        Check(!about.HasId && about.GuidesUrl == null, "previously selected profiles cannot change links");
    }

    [TestMethod]
    public void QuickSettingsRoundTripBothModesAndPreserveUnrelatedData()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord
        {
            Title = "Quick settings",
            Folder = root.FullName,
            AppId = 70,
            Exe = "game.exe",
            IniText = "[Main]\nLanguage=custom\nBuildId=91\n[Loader]\nArgs=one\n",
        };
        library.Insert(game);
        var index = new ProfileIndex();
        var before = index.Read(library, game).Quick!;
        Check(before == new QuickValues("custom", true, "one"), "custom languages survive loading");
        var next = new QuickValues("german", true, "-windowed");
        GameProfiles.SaveQuick(library, game, before, next);
        game = library.LoadGames().Single();
        var values = GameProfiles.ForGame(game, library).Saved;
        Check(
            index.Read(library, game).Quick == next
                && values.BuildId == "91"
                && values.Executable == "game.exe"
                && values.AppId == "70",
            "managed edits reach the Configurator"
        );
        GameProfiles.MoveSettings(library, game, true);
        game = library.LoadGames().Single();
        var path = Path.Combine(root.FullName, "SteamShim.ini");
        File.AppendAllText(path, "\n[Unknown]\nNote=untouched\n");
        var baseline = File.ReadAllBytes(library.LibraryPath);
        var changed = new QuickValues("english", false, "");
        GameProfiles.SaveQuick(library, game, next, changed);
        Check(
            index.Read(library, game).Quick == changed
                && File.ReadAllText(path).Contains("Note=untouched")
                && baseline.AsSpan().SequenceEqual(File.ReadAllBytes(library.LibraryPath)),
            "standalone edit changes only the INI"
        );
        File.WriteAllText(path, "[Main]\nLanguage=french\n");
        Throws<IOException>(
            () => GameProfiles.SaveQuick(library, game, changed, next),
            "reject concurrent profile edits"
        );
        Check(
            File.ReadAllText(path) == "[Main]\nLanguage=french\n",
            "a conflict never overwrites the new language"
        );
    }
}
