using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Desktop;

public sealed partial class LauncherTests
{
    [TestMethod]
    public void CheckLibraryOrdering()
    {
        var date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        GameCardViewModel Card(string title, bool pinned, int? played, int added) =>
            new(
                new GameRecord
                {
                    Title = title,
                    Favorite = pinned,
                    LastPlayed = played is null ? null : date.AddDays(played.Value),
                    CreatedAt = date.AddDays(added),
                }
            );
        var cards = new[]
        {
            Card("D", true, null, 2),
            Card("A", false, null, 6),
            Card("B", true, 1, 1),
            Card("E", false, 4, 5),
            Card("C", false, 4, 4),
            Card("F", false, 5, 3),
        };
        string Order(LibrarySort sort) => string.Concat(sort.Apply(cards).Select(card => card.Title));
        Check(Order(LibrarySort.TitleAscending) == "BDACEF", "favorites first in title order");
        Check(Order(LibrarySort.TitleDescending) == "DBFECA", "favorites first in reverse title order");
        Check(
            Order(LibrarySort.LastPlayed) == "BDFCEA",
            "never played last and ties by title within each group"
        );
        Check(Order(LibrarySort.RecentlyAdded) == "DBAECF", "newest additions first within each group");

        var type = PlacementContext.Default.DesktopPlacement;
        var saved = new DesktopPlacement(1, 1, 1000, 800, 41, LibrarySort.LastPlayed.ToString());
        var reopened = JsonSerializer.Deserialize(JsonSerializer.Serialize(saved, type), type);
        Check(
            reopened?.SelectedId == 41
                && LibraryOrdering.Restore(reopened.SortOrder) == LibrarySort.LastPlayed,
            "sort order and selection survive a restart"
        );
        var old = JsonSerializer.Deserialize("""{"Width":1000,"Height":800,"SelectedId":17}""", type);
        Check(
            old?.SelectedId == 17
                && LibraryOrdering.Restore(old.SortOrder) == LibrarySort.TitleAscending
                && LibraryOrdering.Restore("unknown") == LibrarySort.TitleAscending,
            "existing settings and unrecognized orders default to title order"
        );
    }

    [TestMethod]
    public void CheckFavoritePersistence()
    {
        using var library = new GameLibrary(root.FullName);
        var record = new GameRecord { Title = "Example", Folder = root.FullName };
        library.Insert(record);
        Check(
            !File.ReadAllText(library.LibraryPath).Contains("Favorite"),
            "unmarked entries keep the original format"
        );
        record.Favorite = true;
        library.Update(record);
        library.MarkPlayed(record.Id);
        using var reopened = new GameLibrary(root.FullName);
        var game = reopened.LoadGames().Single();
        Check(game.Favorite && game.LastPlayed != null, "playing and reopening keeps the favorite");
        game.Favorite = false;
        reopened.Update(game);
        Check(!library.LoadGames().Single().Favorite, "unpinning is persistent");
    }

    [TestMethod]
    public void CheckDesktopShortcut()
    {
        var desktop = root.CreateSubdirectory("Test desktop").FullName;
        var launcher = Path.Combine(root.FullName, "SteamShim.Launcher.exe");
        File.Copy(Environment.ProcessPath!, launcher);
        var icon = Path.Combine(root.FullName, "Example.ico");
        File.WriteAllBytes(icon, [0, 0, 1, 0, 1, 0]);
        var arguments = LauncherCommand.PlayArguments(42);
        var original = Path.Combine(desktop, "Example Game.lnk");
        File.WriteAllText(original, "untouched");
        var link = DesktopShortcut.Create(
            desktop,
            "Example: Game",
            launcher,
            arguments,
            new ShortcutIcon(icon, 0)
        );
        Check(
            link == Path.Combine(desktop, "Example Game (2).lnk")
                && File.ReadAllText(original) == "untouched",
            "invalid name characters and colliding shortcuts are handled"
        );
        var bytes = File.ReadAllBytes(link);
        Check(
            BitConverter.ToInt32(bytes) == 76
                && bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(root.FullName)) >= 0
                && bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(Path.GetFileName(launcher))) >= 0
                && bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(arguments)) >= 0
                && bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(icon)) >= 0,
            "the Windows shortcut points at the launcher, game ID and icon"
        );
        Check(
            DesktopShortcut.FileName("CON.txt") == "_CON.txt" && DesktopShortcut.FileName("...") == "Game",
            "reserved and empty file names"
        );
        Throws<FileNotFoundException>(
            () =>
                DesktopShortcut.Create(
                    desktop,
                    "Missing",
                    Path.Combine(root.FullName, "missing.exe"),
                    arguments
                ),
            "a missing launcher cannot produce dead shortcuts"
        );
        Throws<FileNotFoundException>(
            () =>
                DesktopShortcut.Create(
                    desktop,
                    "Missing icon",
                    launcher,
                    arguments,
                    new ShortcutIcon(Path.Combine(root.FullName, "missing.ico"), 0)
                ),
            "a missing icon cannot produce a dead shortcut icon"
        );
        Check(Directory.GetFiles(desktop).Length == 2, "no temporary files left behind");
    }

    [TestMethod]
    public void CheckLauncherPlayCommand()
    {
        Check(
            LauncherCommand.TryParsePlay(["--play=42"], out var attached)
                && attached == 42
                && LauncherCommand.TryParsePlay(["--play", "7"], out var separate)
                && separate == 7
                && LauncherCommand.PlayArguments(42) == "--play=42",
            "the shortcut command identifies the game with or without '='"
        );
        Check(
            !LauncherCommand.TryParsePlay(["--play=0"], out _)
                && !LauncherCommand.TryParsePlay(["--play=-1"], out _)
                && !LauncherCommand.TryParsePlay(["--play=abc"], out _)
                && !LauncherCommand.TryParsePlay(["--play=1", "extra"], out _)
                && !LauncherCommand.TryParsePlay(["--other=1"], out _),
            "invalid shortcut commands are rejected"
        );
    }

    [TestMethod]
    public async Task CheckLauncherPlayRequestReachesOpenWindow()
    {
        var pipe = "SteamShim.Launcher.Test." + Guid.NewGuid().ToString("N");
        var received = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = LauncherPlayListener.TryStart(received.SetResult, pipe);
        Check(listener != null, "the launcher can listen for shortcut requests");
        Check(
            LauncherCommand.TrySendPlay(42, pipe, TimeSpan.FromSeconds(5)),
            "a shortcut request reaches the listener"
        );
        Check(
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5)) == 42,
            "the open launcher receives the requested game ID"
        );
    }

    [TestMethod]
    public void CheckLauncherPlayWithoutOpenWindowFallsBackImmediately()
    {
        var pipe = "SteamShim.Launcher.Test." + Guid.NewGuid().ToString("N");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var sent = LauncherCommand.TrySendPlay(42, pipe, TimeSpan.FromSeconds(5));
        watch.Stop();
        Check(
            !sent && watch.Elapsed < TimeSpan.FromSeconds(1),
            "a closed launcher does not delay the direct start through the fallback"
        );
    }
}
