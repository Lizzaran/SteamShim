using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Profiles;

public sealed partial class LauncherTests
{
    [TestMethod]
    public void CheckLibrary()
    {
        var location = root.CreateSubdirectory("library").FullName;
        var legacy = Path.Combine(location, "launcher.db");
        File.WriteAllText(legacy, "older");
        File.WriteAllText(legacy + ".bak", "backup");
        var file = Path.Combine(location, "library.json");

        using var first = new GameLibrary(location);
        using var second = new GameLibrary(location);
        Check(first.HasLegacyDatabase && second.LoadGames().Count == 0, "legacy library is detected");
        var game = new GameRecord { Title = "Original", Folder = "one" };
        var id = first.Insert(game, [new DlcRecord { AppId = 42, Name = "Example" }]);
        Check(first.LoadDlc(id).Single().GameId == id, "single commit includes children");
        Check(
            File.ReadAllText(legacy) == "older" && File.ReadAllText(legacy + ".bak") == "backup",
            "legacy files preserved"
        );
        Throws<IOException>(
            () => second.Insert(new GameRecord { Folder = "stale" }),
            "reject concurrent creation"
        );
        var stale = second.LoadGames().Single();
        game.Title = "Not saved";
        Check(first.FindByFolder("ONE")?.Title == "Original", "caller changes are isolated");
        first.MarkPlayed(id);
        first.Update(game);
        Check(first.FindByFolder("one")?.LastPlayed is not null, "update preserves last played");
        Throws<IOException>(() => second.Update(stale), "reject stale update");
        Check(second.LoadGames().Single().Title == "Not saved", "refresh sees committed data");
        using (File.Open(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Throws<IOException>(() => second.Delete(id), "competing writer blocked");
        }
        Check(first.LoadGames().Count == 1, "failed deletion leaves game intact");
        first.Delete(id);
        Throws<IOException>(() => second.Update(stale), "other writer cannot resurrect deleted entry");
        Check(second.LoadGames().Count == 0 && second.LoadDlc(id).Count == 0, "deletion includes children");
        Throws<InvalidOperationException>(() => second.Update(stale), "update cannot insert");
        var next = first.Insert(new GameRecord { Folder = "two" });
        Check(next > id, "deleted game IDs are not reused");
        var before = File.ReadAllBytes(file);
        using (var isolated = GameLibrary.CreateTemporary())
        {
            Check(isolated.LoadGames().Count == 0, "empty test library");
            isolated.Insert(new GameRecord { Folder = "two" });
        }
        Check(File.ReadAllBytes(file).SequenceEqual(before), "test library is independent");
    }

    [TestMethod]
    public void CheckPreferredMode()
    {
        var location = root.CreateSubdirectory("mode-preferences").FullName;
        using (var library = new GameLibrary(location))
        {
            library.Insert(new GameRecord { Title = "A", Folder = "a" });
            library.Insert(
                new GameRecord
                {
                    Title = "B",
                    Folder = "b",
                    Standalone = true,
                }
            );
            var games = library.LoadGames();
            Check(games.All(g => g.PreferredMode == null), "existing records have no explicit preference");
            games[0].PreferredMode = "Standalone";
            library.Update(games[0]);
            Check(library.LoadGames()[1].PreferredMode == null, "preferences are scoped to one game");
            games[1].PreferredMode = "Managed";
            library.Update(games[1]);
        }
        using var reopened = new GameLibrary(location);
        var saved = reopened.LoadGames();
        Check(!saved[0].Standalone && saved[0].PreferredMode == "Standalone", "installed mode stays managed");
        Check(saved[1].Standalone && saved[1].PreferredMode == "Managed", "installed mode stays standalone");
    }

    [TestMethod]
    public void CheckDetachedEdits()
    {
        var location = root.CreateSubdirectory("detached").FullName;
        using var first = new GameLibrary(location);
        using var second = new GameLibrary(location);
        first.Insert(new GameRecord { Title = "Initial", Folder = "folder" });
        var old = first.LoadGames().Single().Copy();
        var current = second.LoadGames().Single();
        current.Title = "Changed in another window";
        second.Update(current);
        var refreshed = first.LoadGames().Single();
        old.IniText = "draft";
        Throws<IOException>(() => first.Update(old), "reload must not make an older edit current");
        Check(second.LoadGames().Single().Title == current.Title, "external change survived stale edit");
        var other = refreshed.Copy();
        refreshed.Title = "Latest";
        first.Update(refreshed);
        Throws<IOException>(() => first.Update(other), "two edits of the same version cannot both commit");
        refreshed.Title = "Saved again";
        first.Update(refreshed);
        Check(first.LoadGames().Single().Title == refreshed.Title, "successful writer may continue editing");
    }

    [TestMethod]
    public void CheckRecovery()
    {
        var location = root.CreateSubdirectory("recovery").FullName;
        var file = Path.Combine(location, "library.json");
        using (var seed = new GameLibrary(location))
        {
            seed.Insert(new GameRecord { Folder = "one" });
            seed.Insert(new GameRecord { Folder = "two" });
        }

        using var library = new GameLibrary(location);
        foreach (
            var bad in new[]
            {
                "{",
                "null",
                "{}",
                """{"Games":null,"Dlc":[]}""",
                """{"Games":[null],"Dlc":[]}""",
            }
        )
        {
            File.WriteAllText(file, bad);
            Throws<InvalidDataException>(() => library.LoadGames(), "bad document rejected");
            Throws<InvalidDataException>(
                () => library.Insert(new GameRecord { Folder = "three" }),
                "bad library is protected"
            );
            Check(File.ReadAllText(file) == bad, "invalid bytes preserved");
        }
        var preview = library.PreviewPrevious();
        Check(preview.Count == 1, "preview counts games in validated backup");
        File.WriteAllText(file + ".previous", """{"Games":[],"Dlc":[]}""");
        Throws<IOException>(() => library.RestorePrevious(preview), "never restore a changed backup");
        Check(File.ReadAllText(file).Contains("[null]"), "recovery race left damaged library untouched");
        File.WriteAllBytes(file + ".previous", preview.Bytes);
        var saved = library.RestorePrevious(preview);
        Check(saved is not null && File.ReadAllText(saved).Contains("[null]"), "damaged data retained");
        Check(library.LoadGames().Single().Folder == "one", "restored previous good version");
        Throws<InvalidOperationException>(
            () => library.RestorePrevious(),
            "never replace valid data during recovery"
        );
        File.WriteAllText(file, """{"Version":2,"Games":[],"Dlc":[]}""");
        Throws<NotSupportedException>(() => library.LoadGames(), "unknown version is protected");
        Throws<NotSupportedException>(() => library.RestorePrevious(), "newer library cannot be downgraded");
    }

    [TestMethod]
    public void CheckMissingLibrary()
    {
        var location = root.CreateSubdirectory("missing").FullName;
        var file = Path.Combine(location, "library.json");
        var backup = file + ".previous";
        using var library = new GameLibrary(location);
        Check(library.LoadGames().Count == 0, "fresh library can start empty");
        File.WriteAllText(backup, "invalid");
        Throws<JsonException>(() => library.PreviewPrevious(), "invalid backup rejected before asking");
        Throws<InvalidDataException>(
            () => library.Insert(new GameRecord { Folder = "new" }),
            "backup that appears after opening prevents creating a new library"
        );
        Throws<JsonException>(() => library.RestorePrevious(), "invalid backup cannot create library");
        Check(!File.Exists(file), "invalid recovery leaves library missing");
        File.WriteAllText(backup, """{"Games":[{"Id":5,"Folder":"restored"}],"Dlc":[]}""");
        var original = File.ReadAllBytes(backup);
        using var restarted = new GameLibrary(location);
        Throws<InvalidDataException>(() => restarted.LoadGames(), "missing primary triggers recovery prompt");
        Throws<InvalidDataException>(
            () => restarted.Insert(new GameRecord { Folder = "other" }),
            "declining recovery preserves the backup"
        );
        Check(restarted.RestorePrevious() is null, "missing file requires no damaged copy");
        Check(
            restarted.LoadGames().Single().Id == 5
                && File.ReadAllBytes(file).SequenceEqual(original)
                && File.ReadAllBytes(backup).SequenceEqual(original),
            "restore both files byte for byte"
        );
        Throws<IOException>(() => AtomicFile.Create(file, [1]), "recovery cannot replace newly arrived data");
        Check(File.ReadAllBytes(file).SequenceEqual(original), "valid data remains after creation conflict");
    }

    [TestMethod]
    public void CheckLibraryMetadata()
    {
        var location = root.CreateSubdirectory("metadata").FullName;
        var file = Path.Combine(location, "library.json");
        File.WriteAllText(
            file,
            """
            {"Version":1,"Future":{"Tags":[1,2]},
             "Games":[{"Id":1,"Folder":"one","ExtraField":true,"IniText":"[DLC]\n7=Old"}],
             "Dlc":[{"GameId":1,"AppId":7,"Name":"Old","FutureName":"keep"}]}
            """
        );
        using var library = new GameLibrary(location);
        var record = library.LoadGames().Single();
        var copy = record.Copy();
        copy.Extra!.Clear();
        Check(record.Extra!.ContainsKey("ExtraField"), "independent extension data on editable copies");
        var played = library.MarkPlayed(record.Id);
        copy.Title = "Updated";
        copy.IniText = "[DLC]\n7=New\n8=\n[Other]\n9=Other";
        library.Update(copy);
        using var document = JsonDocument.Parse(File.ReadAllBytes(file));
        var json = document.RootElement;
        Check(
            json.GetProperty("Future").GetProperty("Tags")[1].GetInt32() == 2,
            "root extension data retained"
        );
        Check(json.GetProperty("Games")[0].GetProperty("ExtraField").GetBoolean(), "game extension retained");
        Check(
            json.GetProperty("Dlc")[0].GetProperty("FutureName").GetString() == "keep",
            "entry extension retained after renaming"
        );
        var index = library.LoadDlc(1);
        Check(index.Count == 2 && index[0].Name == "New" && index[1].Name == "", "index follows editor");
        Check(
            library.FindByFolder("one/")?.LastPlayed == played,
            "history timestamp matches committed value"
        );
        var before = File.ReadAllBytes(file);
        copy.IniText = "[DLC]\n7=New\n07=Duplicate";
        Throws<InvalidDataException>(() => library.Update(copy), "ambiguous index update refused");
        Check(File.ReadAllBytes(file).SequenceEqual(before), "index and text roll back together");
        copy.IniText = "[Other]\n9=Other";
        library.Update(copy);
        Check(library.LoadDlc(1).Count == 0, "removed section clears child entries");
        var folder = root.CreateSubdirectory("sample-game").FullName;
        var other = new GameRecord { Folder = folder, IniText = "[DLC]\n4=Four" };
        library.Insert(other);
        Check(library.LoadDlc(other.Id).Single().Name == "Four", "index includes imported entries");
        var alias = Path.Combine(folder, ".") + Path.DirectorySeparatorChar;
        Check(library.FindByFolder(alias)?.Id == other.Id, "folder lookup normalizes separators");
        Throws<InvalidOperationException>(
            () => library.Insert(new GameRecord { Folder = alias }),
            "duplicate folder rejected on insert"
        );
        copy.Folder = alias;
        Throws<InvalidOperationException>(() => library.Update(copy), "duplicate folder rejected on edit");
        Check(library.LoadGames().Count == 2, "rejected moves leave both records intact");
    }

    [TestMethod]
    public void CheckImport()
    {
        const string source = "[Main]\nRealAppId=1\nRealAppIdNote=keep\n[DLC]\n7=Old\n[Other]\n8=other";
        DlcRecord[] entries = [new DlcRecord { AppId = 9, Name = "New" }];
        var changed = source.Replace("7=Old", "7=Old\n9=New");
        LibraryImport.ValidateChanges(source, changed, 1, entries);
        Throws<InvalidDataException>(
            () => LibraryImport.ValidateChanges(source, source + "\n9=New", 1, entries),
            "entries under the wrong section cannot be imported"
        );
        Throws<InvalidDataException>(
            () => LibraryImport.ValidateChanges(source, "RealAppId=2\n" + source, 2, []),
            "unscoped key rejected"
        );
        Throws<InvalidDataException>(
            () => LibraryImport.ValidateChanges(source, changed.Replace("Note=keep", "Note=bad"), 1, entries),
            "prefix collisions rejected"
        );
        Throws<InvalidDataException>(
            () => LibraryImport.ValidateChanges(source, changed.Replace("8=other", ""), 1, entries),
            "unrelated removed key rejected"
        );
    }

    [TestMethod]
    public void CheckLegacyAndFailures()
    {
        var location = root.CreateSubdirectory("legacy").FullName;
        var file = Path.Combine(location, "library.json");
        File.WriteAllText(
            file,
            """{"Version":1,"Games":[{"Id":8,"Title":"Existing","Folder":"old"}],"Dlc":[]}""",
            Encoding.UTF8
        );
        using var library = new GameLibrary(location);
        Check(library.LoadGames().Single().Id == 8, "pre-existing v1 document and BOM accepted");
        library.Delete(8);
        var id = library.Insert(new GameRecord { Folder = "new" });
        Check(id > 8, "legacy IDs are not reused after deletion");
        var original = File.ReadAllBytes(file);
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Throws<IOException>(() => library.Delete(id), "I/O errors never create empty library");
        }
        Check(File.ReadAllBytes(file).SequenceEqual(original), "locked library left intact");
        var duplicate = """{"Games":[],"Dlc":[],"Notes":1,"Notes":2}""";
        File.WriteAllText(file, duplicate);
        Throws<InvalidDataException>(
            () => library.LoadGames(),
            "duplicate property cannot silently lose data"
        );
        Check(File.ReadAllText(file) == duplicate, "ambiguous document untouched");
        File.WriteAllText(file + ".previous", "bad backup");
        File.WriteAllText(file, "bad main");
        Throws<System.Text.Json.JsonException>(() => library.RestorePrevious(), "invalid backup rejected");
        Check(File.ReadAllText(file) == "bad main", "no destructive recovery from corrupt backup");
    }

    [TestMethod]
    public void CheckFileOwnership()
    {
        var location = root.CreateSubdirectory("ownership").FullName;
        var file = Path.Combine(location, "settings.txt");
        var game = new GameRecord { Folder = location };
        File.WriteAllText(file, "existing");
        Throws<IOException>(() => FileOwnership.RequireAbsent(file), "existing file is protected");
        Throws<IOException>(() => FileOwnership.RequireAbsent(location), "existing directory is protected");
        Check(!FileOwnership.IsUnchanged(game, file), "legacy installations do not authorize deletion");
        game.FileHashes = new() { [file] = FileOwnership.Fingerprint(file) };
        using var library = GameLibrary.CreateTemporary();
        library.Insert(game);
        var saved = library.LoadGames().Single();
        Check(FileOwnership.IsUnchanged(saved, file), "persisted file receipt");
        var copy = saved.Copy();
        copy.FileHashes!.Clear();
        Check(FileOwnership.IsUnchanged(saved, file), "receipt is not shared with editor");
        File.WriteAllText(file, "modified");
        Check(!FileOwnership.IsUnchanged(saved, file), "user edits prevent deletion");
        Check(
            !FileOwnership.IsUnchanged(saved, Path.Combine(location, "other")),
            "untracked path is protected"
        );
    }
}
