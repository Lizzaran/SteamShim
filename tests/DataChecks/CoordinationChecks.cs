using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

public sealed partial class DataChecks
{
    [TestMethod]
    public void CheckConcurrentStats()
    {
        var dir = root.CreateSubdirectory("competing-stats").FullName;
        var first = new LocalStats(dir);
        var second = new LocalStats(dir);
        first.SetInt("score", 10);
        first.StoreIfChanged();
        second.SetInt("score", 5);
        second.StoreIfChanged();
        Check(
            second.LastSaveError != null && new LocalStats(dir).GetInt("score") == 10,
            "a newly created file cannot be overwritten by a stale session"
        );
        var other = new LocalStats(dir);
        first.SetInt("score", 11);
        first.Store();
        other.SetInt("score", 12);
        other.SetAchievement("notes", true, 123);
        other.Store();
        var saved = new LocalStats(dir);
        Check(
            other.LastSaveError?.Contains("Stats.ini") == true && saved.GetInt("score") == 11,
            "edited document conflict is visible and the first write survives"
        );
        Check(saved.GetAchievement("notes") == (true, 123u), "separate document can still be saved");
        other.StoreIfChanged();
        Check(
            other.LastSaveError != null && new LocalStats(dir).GetInt("score") == 11,
            "retry alone cannot discard an external change"
        );
    }

    [TestMethod]
    public void CheckCachedLibrary()
    {
        var dir = root.CreateSubdirectory("cache-views").FullName;
        using var library = new GameLibrary(dir);
        var game = new GameRecord
        {
            Folder = dir,
            Title = "Original",
            FileHashes = new() { ["sample"] = "kept" },
            Extra = new() { ["custom"] = JsonSerializer.SerializeToElement("safe") },
        };
        library.Insert(
            game,
            [
                new DlcRecord
                {
                    AppId = 99,
                    Name = "Note",
                    Extra = new() { ["extra"] = JsonSerializer.SerializeToElement(true) },
                },
            ]
        );
        var read = library.LoadGames().Single();
        read.Title = "changed";
        read.FileHashes!.Clear();
        read.Extra!.Clear();
        var child = library.LoadDlc(game.Id).Single();
        child.Name = "lost";
        child.Extra!.Clear();
        var fresh = library.FindByFolder(dir)!;
        Check(
            fresh.Title == "Original" && fresh.FileHashes!.Count == 1 && fresh.Extra!.Count == 1,
            "cache protects nested metadata"
        );
        Check(library.LoadDlc(game.Id).Single() is { Name: "Note", Extra.Count: 1 }, "DLC cache detached");
        Throws<InvalidDataException>(
            () => library.SaveDlc(game.Id, [new() { AppId = 7 }, new() { AppId = 7 }]),
            "duplicate data rejected"
        );
        Check(library.LoadDlc(game.Id).Single().Name == "Note", "failed edit does not poison cache");
        using var competing = new GameLibrary(dir);
        var changed = competing.LoadGames().Single();
        changed.Title = "New";
        competing.Update(changed);
        Check(library.LoadGames().Single().Title == "New", "fresh bytes invalidate the cache");
        Throws<IOException>(() => library.Update(fresh), "old editor remains stale after cache refresh");
    }

    [TestMethod]
    public void CheckInterruptedMoves()
    {
        var directory = root.CreateSubdirectory("move-journal").FullName;
        var folder = root.CreateSubdirectory("move-folder").FullName;
        var path = Path.Combine(folder, "SteamShim.ini");
        using var library = new GameLibrary(directory);
        library.Insert(new GameRecord { Folder = folder, Title = "Recovery" });
        GameRecord Current() => library.LoadGames().Single();
        var values = Profile.ForGame(Current(), library).Saved;
        var original = Encoding.UTF8.GetBytes("; previous\n[Main]\nLanguage=italian\n");
        var exported = Encoding.UTF8.GetBytes("[Main]\nLanguage=english\n");
        string journal = library.LibraryPath + ".profile-move";
        void Restart()
        {
            using var next = new GameLibrary(directory);
            Profile.RecoverInterruptedMove(next);
            Profile.RecoverInterruptedMove(next);
        }
        foreach (var withFile in new[] { false, true })
        {
            if (withFile)
                File.WriteAllBytes(path, original);
            using (
                Profile.BeginMove(
                    library,
                    Current(),
                    values,
                    withFile ? original : null,
                    exported,
                    out var held
                )
            )
            {
                if (withFile)
                    File.Move(path, held);
                File.WriteAllBytes(path, exported);
            }
            Restart();
            Check(
                (withFile ? File.ReadAllBytes(path).SequenceEqual(original) : !File.Exists(path))
                    && !File.Exists(journal),
                "interrupted export is reversed before the library commit"
            );
        }

        string stage;
        using (Profile.BeginMove(library, Current(), values, original, exported, out stage))
        {
            File.Move(path, stage);
            File.WriteAllBytes(path, exported);
            var active = Current();
            active.ProfileMode = "Standalone";
            library.UpdateDesktopProfile(active);
        }
        Restart();
        Check(
            !File.Exists(stage) && File.ReadAllBytes(path).SequenceEqual(exported),
            "committed export completed"
        );
        var activeValues = Profile.ForGame(Current(), library).Saved;
        using (Profile.BeginMove(library, Current(), activeValues, exported, null, out stage))
        {
            var active = Current();
            active.ProfileMode = "Managed";
            active.GuiSettings = JsonSerializer.SerializeToElement(
                activeValues,
                ProfileJsonContext.Default.Preferences
            );
            library.UpdateDesktopProfile(active);
        }
        File.WriteAllText(path, "changed by user");
        Throws<IOException>(Restart, "recovery refuses a file edited after interruption");
        Check(
            File.ReadAllText(path) == "changed by user" && File.Exists(journal),
            "unrecognized content is left intact"
        );
        File.WriteAllBytes(path, exported);
        Restart();
        Check(
            !File.Exists(path) && !File.Exists(journal) && !File.Exists(stage),
            "committed import completed exactly once"
        );
    }

    [TestMethod]
    public void CheckIncompleteMove()
    {
        var directory = root.CreateSubdirectory("incomplete-move").FullName;
        var folder = root.CreateSubdirectory("incomplete-folder").FullName;
        var path = Path.Combine(folder, "SteamShim.ini");
        using var library = new GameLibrary(directory);
        library.Insert(new GameRecord { Folder = folder, Title = "Interrupted export" });
        var game = library.LoadGames().Single();
        var values = Profile.ForGame(game, library).Saved;
        var original = Encoding.UTF8.GetBytes("[Main]\nLanguage=italian\n");
        var exported = Encoding.UTF8.GetBytes("[Main]\nLanguage=english\n");
        var journal = library.LibraryPath + ".profile-move";
        File.WriteAllBytes(path, original);
        var before = File.ReadAllBytes(library.LibraryPath);
        Profile.BeginMove(library, game, values, original, exported, out var held).Dispose();
        var complete = File.ReadAllText(journal);
        var incomplete = System.Text.Json.Nodes.JsonNode.Parse(complete)!.AsObject();
        Check(incomplete.Remove("Exported"), "simulate missing export field");
        File.WriteAllText(journal, incomplete.ToJsonString());
        Throws<IOException>(
            () => Profile.RecoverInterruptedMove(library),
            "a missing export field must never be treated as an import"
        );
        File.WriteAllText(journal, complete[..^1] + ",\"Exported\":null}");
        Throws<IOException>(
            () => Profile.RecoverInterruptedMove(library),
            "duplicate journal fields cannot change transfer direction"
        );
        incomplete["Exported"] = "broken";
        File.WriteAllText(journal, incomplete.ToJsonString());
        Throws<IOException>(
            () => Profile.RecoverInterruptedMove(library),
            "invalid fingerprints block recovery"
        );
        Check(
            File.ReadAllBytes(path).SequenceEqual(original)
                && File.ReadAllBytes(library.LibraryPath).SequenceEqual(before)
                && !File.Exists(held)
                && File.Exists(journal),
            "incomplete journal leaves the original files intact"
        );
        File.WriteAllText(journal, complete);
        Profile.RecoverInterruptedMove(library);
        Check(!File.Exists(journal) && File.ReadAllBytes(path).SequenceEqual(original), "retry is safe");
    }

    [TestMethod]
    public async Task CheckMoveDuringSave()
    {
        using var library = GameLibrary.CreateTemporary();
        var folder = root.CreateSubdirectory("move-during-save").FullName;
        var path = Path.Combine(folder, "SteamShim.ini");
        library.Insert(new GameRecord { Folder = folder, Title = "Concurrent editing" });
        var game = library.LoadGames().Single();
        var values = Profile.ForGame(game, library).Saved;
        var bytes = Encoding.UTF8.GetBytes("[Main]\nLanguage=italian\n");
        File.WriteAllBytes(path, bytes);
        var before = File.ReadAllBytes(library.LibraryPath);
        var journal = library.LibraryPath + ".profile-move";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var saving = Task.Run(() =>
        {
            using var editor = AtomicFile.AcquireDocumentWriter(path);
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Profile editor did not finish.");
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Throws<IOException>(
                () => Profile.MoveSettings(library, game, true),
                "busy INI blocks mode change"
            );
            Check(!File.Exists(journal), "blocked move creates no journal");
            Profile.BeginMove(library, game, values, null, bytes, out _).Dispose();
            Throws<IOException>(() => Profile.RecoverInterruptedMove(library), "busy INI blocks recovery");
            Check(
                File.Exists(journal)
                    && File.ReadAllBytes(path).SequenceEqual(bytes)
                    && File.ReadAllBytes(library.LibraryPath).SequenceEqual(before),
                "editor keeps both files until saving completes"
            );
        }
        finally
        {
            release.Set();
            await saving;
        }
        Profile.RecoverInterruptedMove(library);
        Check(
            !File.Exists(journal) && !File.Exists(path),
            "recovery retries after the editor releases the file"
        );
        Profile.MoveSettings(library, game, true);
        Check(Profile.UsesGameIni(library.LoadGames().Single()), "switch succeeds after the conflict");
    }

    private sealed class Clock : TimeProvider
    {
        public long Elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed;
    }

    private sealed class RequestStub : HttpMessageHandler
    {
        internal int Calls;
        internal readonly TaskCompletionSource Ready = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        internal readonly TaskCompletionSource Stopped = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        internal HttpStatusCode? First;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req,
            CancellationToken token
        )
        {
            int call = Interlocked.Increment(ref Calls);
            try
            {
                await Ready.Task.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                Stopped.TrySetResult();
                throw;
            }
            return new HttpResponseMessage(call == 1 ? First ?? HttpStatusCode.OK : HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":7}"""),
            };
        }
    }

    [TestMethod]
    public async Task CheckStoreTransport()
    {
        var time = new Clock();
        const string url = "https://example.invalid/items";
        var stub = new RequestStub();
        using var http = new HttpClient(stub);
        var store = new PublicStoreClient(http, TimeSpan.FromSeconds(10), time);
        using var stop = new CancellationTokenSource();
        var waiter = store.GetAsync(url, stop.Token);
        var requests = Enumerable.Range(0, 20).Select(_ => store.GetAsync(url, default)).ToArray();
        stop.Cancel();
        try
        {
            await waiter;
        }
        catch (OperationCanceledException) { }
        Check(
            waiter.IsCanceled && !stub.Stopped.Task.IsCompleted && stub.Calls == 1,
            "one caller can cancel independently"
        );
        stub.Ready.SetResult();
        var result = await Task.WhenAll(requests);
        Check(
            result.All(row => row.GetProperty("value").GetInt32() == 7) && stub.Calls == 1,
            "concurrent requests are combined"
        );
        await store.GetAsync(url, default);
        Check(stub.Calls == 1, "fresh public result reused");
        time.Elapsed = TimeSpan.FromSeconds(11).Ticks;
        await store.GetAsync(url, default);
        Check(stub.Calls == 2, "expired result reloaded");
        for (int i = 0; i < 34; i++)
        {
            time.Elapsed++;
            await store.GetAsync(url + "/" + i, default);
        }
        await store.GetAsync(url, default);
        Check(stub.Calls == 37, "bounded cache evicts old entries");
        var retry = new RequestStub { First = HttpStatusCode.ServiceUnavailable };
        retry.Ready.SetResult();
        using var retryHttp = new HttpClient(retry);
        await new PublicStoreClient(retryHttp).GetAsync(url, default);
        Check(retry.Calls == 2, "transient server failure retried once");
        var canceled = new RequestStub();
        using var pendingClient = new HttpClient(canceled);
        using var cancelLast = new CancellationTokenSource();
        var pending = new PublicStoreClient(pendingClient).GetAsync(url, cancelLast.Token);
        cancelLast.Cancel();
        try
        {
            await pending;
        }
        catch (OperationCanceledException) { }
        await canceled.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(pending.IsCanceled, "last canceled consumer stops the outgoing request");
    }
}
