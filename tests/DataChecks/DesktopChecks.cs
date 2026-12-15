using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.DesktopUI;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

public sealed partial class DataChecks
{
    [TestMethod]
    public async Task CheckCompetingRenames()
    {
        using var first = GameLibrary.CreateTemporary();
        var folder = root.CreateSubdirectory("stable").FullName;
        first.Insert(new() { Title = "Before", Folder = folder });
        using var second = new GameLibrary(Path.GetDirectoryName(first.LibraryPath)!);
        var a = first.LoadGames().Single();
        var b = second.LoadGames().Single();
        using var start = new ManualResetEventSlim();
        bool Rename(GameLibrary database, GameRecord game, string name)
        {
            start.Wait();
            try
            {
                Profile.EditEntry(database, game, name, folder);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        var taskA = Task.Run(() => Rename(first, a, "One"));
        var taskB = Task.Run(() => Rename(second, b, "Two"));
        start.Set();
        var result = await Task.WhenAll(taskA, taskB);
        Check(result[0] != result[1], "only one competing title edit wins");
        var expected = result[0] ? "One" : "Two";
        Check(
            first.LoadGames().Single().Title == expected && second.LoadGames().Single().Title == expected,
            "both library snapshots refresh to the winner"
        );
    }

    [TestMethod]
    public void CheckInterruptedReplacement()
    {
        using var library = GameLibrary.CreateTemporary();
        var folder = root.CreateSubdirectory("holding").FullName;
        var ini = Path.Combine(folder, "SteamShim.ini");
        library.Insert(new() { Title = "Old", Folder = folder });
        var game = library.LoadGames().Single();
        var original = "[Main]\nLanguage=italian\n"u8.ToArray();
        var replacement = "[Main]\nLanguage=english\n"u8.ToArray();
        var saved = Profile.ForGame(game, library).Saved;
        File.WriteAllBytes(ini, original);
        Profile.BeginMove(library, game, saved, original, replacement, out var held).Dispose();
        File.Move(ini, held);
        // Simulate an interruption after moving the existing INI and before writing the new file.
        var journal = library.LibraryPath + ".profile-move";
        var bytes = File.ReadAllBytes(journal);
        File.WriteAllBytes(journal, bytes[..(bytes.Length / 2)]);
        Throws<IOException>(() => Profile.RecoverInterruptedMove(library), "truncated journal blocks a move");
        Check(
            File.ReadAllBytes(held).SequenceEqual(original) && !File.Exists(ini),
            "interrupted file retained"
        );
        File.WriteAllBytes(journal, bytes);
        Profile.RecoverInterruptedMove(library);
        Check(
            File.ReadAllBytes(ini).SequenceEqual(original) && !File.Exists(held) && !File.Exists(journal),
            "original restored after journal repair"
        );
        var index = new ProfileIndex();
        game.ProfileMode = "Standalone";
        File.WriteAllText(ini, "[Main");
        Check(index.Read(library, game).Warning != null, "truncated INI flagged");
        File.WriteAllText(ini, "[Main]\nLanguage=en\nLANGUAGE=de");
        Check(index.Read(library, game).Warning != null, "duplicate keys flagged");
    }

    [TestMethod]
    public void CheckRelocationAndIndex()
    {
        using var library = GameLibrary.CreateTemporary();
        var folder = root.CreateSubdirectory("original folder").FullName;
        var moved = root.CreateSubdirectory("relocated").FullName;
        var external = root.CreateSubdirectory("keep").FullName;
        library.Insert(
            new()
            {
                Folder = folder,
                Title = "Old",
                Exe = Path.Combine(folder, "test.exe"),
            }
        );
        GameRecord Current() => library.LoadGames().Single();
        var profile = Profile.ForGame(Current(), library);
        profile.Save(
            profile.Path!,
            profile.Saved with
            {
                WorkingFolder = Path.Combine(folder, "bin"),
                DataDirectory = external,
            }
        );
        var old = Current();
        Profile.EditEntry(library, old, "New", moved);
        var saved = Profile.ForGame(Current(), library).Saved;
        Check(
            Current().Title == "New"
                && Current().Folder == moved
                && saved.Executable == Path.Combine(moved, "test.exe")
                && saved.WorkingFolder == Path.Combine(moved, "bin")
                && saved.DataDirectory == external,
            "relocate only paths inside the original directory"
        );
        Throws<IOException>(
            () => Profile.EditEntry(library, old, "Stale", folder),
            "outdated relocation blocked"
        );
        Check(!Directory.EnumerateFiles(moved).Any(), "relocation does not write into the destination");
        var game = Current();
        game.ProfileMode = "Standalone";
        var index = new ProfileIndex();
        Check(index.Read(library, game).Warning != null, "missing file marked");
        var ini = Path.Combine(moved, "SteamShim.ini");
        File.WriteAllText(ini, "[Profile.Game]\nAppId=42\n");
        Check(
            index.Read(library, game).Id == "42" && index.Read(library, game).Id == "42" && index.Reads == 1,
            "unchanged INI decoded once"
        );
        File.WriteAllText(ini, "[Profile.Game]\nAppId=43\n");
        File.SetLastWriteTimeUtc(ini, DateTime.UtcNow.AddSeconds(-5));
        Check(index.Read(library, game).Id == "43" && index.Reads == 2, "external edit with same length");
        File.WriteAllText(ini, "[Profile.Game]\nAppId=bad\n");
        Check(
            index.Read(library, game) is { Warning: not null, Id: null },
            "malformed INI never returns old details"
        );
        File.WriteAllText(ini, "[Profile.Game]\nAppId=44\nExecutable=fixed.exe");
        using (File.Open(ini, FileMode.Open, FileAccess.Write, FileShare.None))
            Check(index.Read(library, game).Warning != null, "locked INI flagged");
        Check(index.Read(library, game).Exe == "fixed.exe", "retries after temporary lock");
        File.Delete(ini);
        Directory.Delete(moved);
        Check(index.Read(library, game).Warning?.Contains("folder") == true, "missing game folder");
    }

    private sealed class CoverHandler : HttpMessageHandler
    {
        internal int Calls;
        internal byte Marker = 1;
        internal bool Fail;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req,
            CancellationToken cancel
        )
        {
            Interlocked.Increment(ref Calls);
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
