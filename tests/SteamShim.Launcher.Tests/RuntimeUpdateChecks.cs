using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;

public sealed partial class LauncherTests
{
    private GameRecord DeployGame(GameLibrary library, string bundle, string name)
    {
        var game = new GameRecord
        {
            Title = name,
            Folder = root.CreateSubdirectory(name).FullName,
            Exe = "Game.exe",
            AppId = 70,
            IniText = "[Main]\nRealAppId=70\n[Loader]\nExe=Game.exe\n",
        };
        library.Insert(game);
        GameProfiles.MoveSettings(library, game, true, bundle);
        return library.LoadGames().Single(g => g.Id == game.Id);
    }

    [TestMethod]
    public void RuntimeUpdateOnlyChangesTheSelectedGameAndRefreshesOwnership()
    {
        var folder = CreateReleaseLayoutBundle("release");
        using var library = GameLibrary.CreateTemporary();
        var first = DeployGame(library, folder, "Solar Run");
        var second = DeployGame(library, folder, "Other");
        var ini = Path.Combine(first.Folder, "SteamShim.ini");
        File.AppendAllText(ini, "\n; custom values\n");
        var original = File.ReadAllBytes(ini);
        Check(!new RuntimeBundle(folder).NeedsUpdate(first), "matching files need no warning");
        foreach (var file in GameRunner.RuntimeFiles(folder))
            File.WriteAllText(file.Source, "updated " + file.Name);
        File.WriteAllText(Path.Combine(folder, "SteamShim.Updater.exe"), "central only");
        File.WriteAllText(Path.Combine(folder, "SteamShim.Launcher.exe"), "central only");
        var bundle = new RuntimeBundle(folder);
        Check(bundle.NeedsUpdate(first) && bundle.NeedsUpdate(second), "flag both previous deployments");
        var changes = bundle.Check(first);
        Check(
            changes.Length == 7 && bundle.Update(library, first, changes) == 7,
            "update all runtime components"
        );
        using var reopened = new GameLibrary(Path.GetDirectoryName(library.LibraryPath)!);
        var updated = reopened.LoadGames().Single(game => game.Id == first.Id);
        Check(!bundle.NeedsUpdate(updated) && bundle.Check(updated).Length == 0, "persist refreshed hashes");
        foreach (var file in GameRunner.RuntimeFiles(folder))
        {
            var path = Path.Combine(first.Folder, file.Name);
            Check(
                File.ReadAllText(path) == "updated " + file.Name && FileOwnership.IsUnchanged(updated, path),
                "use standalone file names and track the new content"
            );
            Check(
                File.ReadAllText(Path.Combine(second.Folder, file.Name)) == "placeholder",
                "second game left alone"
            );
        }
        Check(
            File.ReadAllBytes(ini).AsSpan().SequenceEqual(original)
                && !File.Exists(Path.Combine(first.Folder, "SteamShim.Updater.exe"))
                && !File.Exists(Path.Combine(first.Folder, "SteamShim.Launcher.exe")),
            "preserve settings and exclude desktop tools"
        );
        GameProfiles.MoveSettings(reopened, updated, false, folder);
        Check(
            !File.Exists(Path.Combine(first.Folder, "SteamShim.dll")),
            "switching back removes updated files"
        );
        Check(
            !bundle.NeedsUpdate(reopened.LoadGames().Single(g => g.Id == first.Id)),
            "managed games have no warning"
        );
    }

    [TestMethod]
    public void RuntimeUpdateProtectsForeignLockedAndEditedFiles()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var file = Path.Combine(game.Folder, "SteamShim.dll");
        var loader = Path.Combine(game.Folder, "SteamShim.Loader.exe");
        File.WriteAllText(Path.Combine(folder, "SteamShim.Loader.exe"), "new");
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "new");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        File.WriteAllText(file, "edited");
        Throws<IOException>(() => bundle.Update(library, game, changes), "modified user file");
        Check(
            File.ReadAllText(file) == "edited" && File.ReadAllText(loader) == "placeholder",
            "no partial writes"
        );
        File.WriteAllText(file, "placeholder");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            Throws<IOException>(() => bundle.Update(library, game, changes), "locked game files");
        Check(File.ReadAllText(loader) == "placeholder", "preflight detects locks");
        game.FileHashes = null;
        library.Update(game);
        Check(!bundle.NeedsUpdate(game), "no automatic claim on untracked installations");
        Throws<IOException>(() => bundle.Update(library, game, changes), "no deployment receipts");
        Check(File.ReadAllText(file) == "placeholder", "never overwrite an untracked file");
    }

    [TestMethod]
    public void RuntimeUpdateRecognizesCurrentCopiesWithoutClaimingManualEdits()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var file = Path.Combine(game.Folder, "SteamShim.dll");
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "new");
        File.WriteAllText(file, "new");
        var bundle = new RuntimeBundle(folder);
        Check(!bundle.NeedsUpdate(game), "already copied the latest version");
        Check(bundle.Check(game).Length == 0, "manual check finds no changes");
        Check(!FileOwnership.IsUnchanged(game, file), "manual copy stays outside launcher ownership");
        File.WriteAllText(file, "custom");
        Throws<IOException>(() => bundle.Check(game), "manual changes remain protected");
    }

    [TestMethod]
    public void RuntimeUpdateDoesNotAdvertiseBlockedRepairs()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var file = Path.Combine(game.Folder, "SteamShim.dll");
        File.Delete(file);
        Directory.CreateDirectory(file);
        var bundle = new RuntimeBundle(folder);
        Check(!bundle.NeedsUpdate(game), "a directory cannot be replaced with a file");
        Throws<IOException>(() => bundle.Check(game), "directory occupies a required location");
        Directory.Delete(file);
        game.FileHashes![file] = "";
        Check(!bundle.NeedsUpdate(game), "missing file with an invalid receipt");
        Throws<IOException>(() => bundle.Check(game), "invalid receipt cannot authorize a repair");
        Directory.Move(game.Folder, game.Folder + "-moved");
        Check(!bundle.NeedsUpdate(game), "no update offered for a missing folder");
        Throws<IOException>(() => bundle.Check(game), "unavailable folder");
    }

    [TestMethod]
    public void RuntimeUpdateRejectsMixedDeploymentsWithANewerFile()
    {
        var folder = CreateRuntimeBundle("central");
        File.Copy(typeof(LauncherTests).Assembly.Location, Path.Combine(folder, "SteamShim.dll"), true);
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        File.WriteAllText(Path.Combine(folder, "SteamShim.Loader.exe"), "new");
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "older");
        var bundle = new RuntimeBundle(folder);
        Check(!bundle.NeedsUpdate(game), "don't offer an update that requires a downgrade");
        Throws<IOException>(() => bundle.Check(game), "newer component blocks the entire update");
    }

    [TestMethod]
    public void RuntimeUpdateRequiresTheSameFilesAtConfirmation()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var file = Path.Combine(game.Folder, "SteamShim.dll");
        var loader = Path.Combine(game.Folder, "SteamShim.Loader.exe");
        File.Delete(file);
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        Check(changes.Length == 1, "approve a single missing file");
        File.Delete(loader);
        Throws<IOException>(() => bundle.Update(library, game, changes), "unexpected extra file");
        Check(!File.Exists(file) && !File.Exists(loader), "do not partially apply the update");
        File.WriteAllText(file, "placeholder");
        Throws<IOException>(() => bundle.Update(library, game, changes), "same count, different file");
        Check(!File.Exists(loader), "must confirm the replacement file");
        Check(bundle.Update(library, game, bundle.Check(game)) == 1, "accept after another review");
    }

    [TestMethod]
    public void RuntimeUpdateRevertsFilesIfReceiptsCannotBeSaved()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var missing = Path.Combine(game.Folder, "x86", "SteamShim.dll");
        File.Delete(missing);
        Check(new RuntimeBundle(folder).NeedsUpdate(game), "missing tracked file");
        File.WriteAllText(Path.Combine(folder, "SteamShim.Loader.exe"), "new");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        using (
            File.Open(
                library.LibraryPath + ".lock",
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
            Throws<IOException>(() => bundle.Update(library, game, changes), "blocked library save");
        Check(
            !File.Exists(missing)
                && File.ReadAllText(Path.Combine(game.Folder, "SteamShim.Loader.exe")) == "placeholder",
            "rollback creations and replacements"
        );
        Check(bundle.Update(library, game, changes) == 2 && File.Exists(missing), "retry after failure");
        Throws<IOException>(() => bundle.Update(library, game, changes), "stale library record");
        Check(
            !Directory.EnumerateFiles(game.Folder, "*.bak", SearchOption.AllDirectories).Any(),
            "clean temporary backups"
        );
    }
}
