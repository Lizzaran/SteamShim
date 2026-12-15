using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.DesktopUI;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

public sealed partial class DataChecks
{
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
