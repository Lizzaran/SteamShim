using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Launcher.Library;

public sealed partial class LauncherTests
{
    [TestMethod]
    public async Task LibraryMonitorCoalescesProfileWritesAndWatchesBothSidesOfRenames()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var monitor = new LibraryMonitor();
        using var library = GameLibrary.CreateTemporary();
        var first = new GameRecord
        {
            Id = 1,
            ProfileMode = "Standalone",
            Folder = root.CreateSubdirectory("first").FullName,
        };
        var second = new GameRecord
        {
            Id = 2,
            ProfileMode = "Standalone",
            Folder = root.CreateSubdirectory("second").FullName,
        };
        var managed = new GameRecord { Id = 3, Folder = root.CreateSubdirectory("managed").FullName };
        monitor.Configure(library.LibraryPath, [first, second, managed], limit.Token);
        var ini = Path.Combine(first.Folder, "SteamShim.ini");
        var other = Path.Combine(second.Folder, "SteamShim.ini");
        File.WriteAllText(Path.Combine(managed.Folder, "SteamShim.ini"), "untracked");
        File.WriteAllText(Path.Combine(second.Folder, "save.dat"), "unrelated");
        File.WriteAllText(ini, "[Main]\nRealAppId=620\n");
        var time = File.GetLastWriteTimeUtc(ini);
        var index = new ProfileIndex();
        Check(index.Read(library, first).Id == "620", "read initial profile");
        File.WriteAllText(ini, "[Main]\nRealAppId=621\n");
        File.SetLastWriteTimeUtc(ini, time);
        var batch = await monitor.NextAsync(limit.Token);
        Check(
            !batch.Full && !batch.Library && batch.Games.SetEquals([first.Id]),
            "read only one changed profile"
        );
        Check(index.Read(library, first, verifyContent: true).Id == "621", "verify changed profile content");
        File.Move(ini, ini + ".old");
        Check((await monitor.NextAsync(limit.Token)).Games.SetEquals([first.Id]), "rename away from INI");
        AtomicFile.Create(other, "[Main]\nRealAppId=79\n"u8);
        File.Move(ini + ".old", ini);
        Check(
            (await monitor.NextAsync(limit.Token)).Games.SetEquals([first.Id, second.Id]),
            "both destinations seen"
        );
        File.Delete(ini);
        Check((await monitor.NextAsync(limit.Token)).Games.SetEquals([first.Id]), "deletion seen");
    }

    [TestMethod]
    public async Task LibraryMonitorTracksAtomicLibraryReplacementAndRebindsFolders()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var library = GameLibrary.CreateTemporary();
        using var monitor = new LibraryMonitor();
        var game = new GameRecord
        {
            Folder = root.CreateSubdirectory("first").FullName,
            ProfileMode = "Standalone",
        };
        monitor.Configure(library.LibraryPath, [], limit.Token);
        library.Insert(game);
        Check((await monitor.NextAsync(limit.Token)).Library, "first library creation");
        monitor.Configure(library.LibraryPath, library.LoadGames(), limit.Token);
        game.Title = "Updated";
        library.Update(game);
        var batch = await monitor.NextAsync(limit.Token);
        Check(batch.Library && !batch.Full && batch.Games.Count == 0, "atomic library replacement");
        var old = game.Folder;
        game.Folder = Path.Combine(root.FullName, "second");
        monitor.Configure(library.LibraryPath, [game], limit.Token);
        File.WriteAllText(Path.Combine(old, "SteamShim.ini"), "no longer watched");
        Directory.CreateDirectory(game.Folder);
        batch = await monitor.NextAsync(limit.Token);
        Check(batch.Folders && batch.Games.SetEquals([game.Id]), "unavailable folder returned");
        monitor.Configure(library.LibraryPath, [game], limit.Token);
        File.WriteAllText(Path.Combine(game.Folder, "SteamShim.ini"), "new location");
        Check((await monitor.NextAsync(limit.Token)).Games.SetEquals([game.Id]), "new folder watched");
        Directory.Move(game.Folder, game.Folder + "-moved");
        batch = await monitor.NextAsync(limit.Token);
        Check(batch.Folders && batch.Games.Contains(game.Id), "game folder renamed away");
    }

    [TestMethod]
    public async Task LibraryMonitorReportsDirectoriesBlockingAnIni()
    {
        using var library = GameLibrary.CreateTemporary();
        using var monitor = new LibraryMonitor();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var game = new GameRecord
        {
            Id = 1,
            ProfileMode = "Standalone",
            Folder = root.CreateSubdirectory("game").FullName,
        };
        monitor.Configure(library.LibraryPath, [game], limit.Token);
        var ini = Directory.CreateDirectory(Path.Combine(game.Folder, "SteamShim.ini"));
        Check(
            (await monitor.NextAsync(limit.Token)).Games.SetEquals([game.Id]),
            "directory occupying INI reported"
        );
        ini.Delete();
        Check(
            (await monitor.NextAsync(limit.Token)).Games.SetEquals([game.Id]),
            "removing the directory reported"
        );
    }

    [TestMethod]
    public async Task LibraryMonitorFallsBackWhenIdleAndCancelsPendingWait()
    {
        using var library = GameLibrary.CreateTemporary();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var idleMonitor = new LibraryMonitor(TimeSpan.FromMilliseconds(100));
        idleMonitor.Configure(library.LibraryPath, [], limit.Token);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(library.LibraryPath)!, "unrelated"), "ignore");
        var idle = await idleMonitor.NextAsync(limit.Token);
        Check(idle.Full && !idle.Library && idle.Games.Count == 0, "periodic check without relevant events");
        using var waitMonitor = new LibraryMonitor(TimeSpan.FromSeconds(30));
        waitMonitor.Configure(library.LibraryPath, [], limit.Token);
        var wait = waitMonitor.NextAsync(limit.Token);
        limit.Cancel();
        try
        {
            await wait;
            Check(false, "shutdown cancels the waiter");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
    }

    [TestMethod]
    public async Task LibraryMonitorReportsProfileMoveJournals()
    {
        using var library = GameLibrary.CreateTemporary();
        using var monitor = new LibraryMonitor();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        monitor.Configure(library.LibraryPath, [], limit.Token);
        File.WriteAllText(library.LibraryPath + ".profile-move", "{}");
        var batch = await monitor.NextAsync(limit.Token);
        Check(
            batch.Library && !batch.Full && batch.Games.Count == 0,
            "profile move journal changes are reported as library events"
        );
    }
}
