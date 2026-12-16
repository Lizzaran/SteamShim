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
    public void CheckImportNumericAliases()
    {
        const string existing = "[Main]\nRealAppId=42\n[DLC]\n007=Existing";
        DlcRecord[] selected = [new() { AppId = 7, Name = "Selected" }];
        Throws<InvalidDataException>(
            () => LibraryImport.ValidateChanges(existing, existing + "\n7=Selected", 42, selected),
            "an import cannot give a second name to one numeric ID"
        );
        LibraryImport.ValidateChanges(existing, existing.Replace("Existing", "Selected"), 42, selected);
        LibraryImport.ValidateChanges("", "[Main]\nRealAppId=0042\n[DLC]\n0007=Selected", 42, selected);
        Throws<InvalidDataException>(
            () => LibraryImport.ValidateChanges(existing, existing + "\n+7=Selected", 42, selected),
            "numeric aliases do not include signed keys"
        );
        Throws<InvalidDataException>(
            () => LibraryImport.ValidateChanges(existing, existing + "\n9=Selected", 42, selected),
            "a different numeric ID is still an unrelated setting"
        );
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
    public void CheckLibraryNumberSyntax()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord { Folder = "one", IniText = "[DLC]\n0042=original" };
        var id = library.Insert(game);
        var saved = File.ReadAllBytes(library.LibraryPath);
        foreach (var bad in new[] { "+42", "0", "42\0", "4294967296" })
        {
            var changed = library.LoadGames().Single();
            changed.IniText = $"[DLC]\n{bad}=invalid";
            Throws<InvalidDataException>(() => library.Update(changed), "invalid index key");
            Check(!Profile.IsProfileKey("DLC", bad), "invalid IDs are not owned by the editor");
        }
        foreach (var bad in new long[] { -1, 0, (long)uint.MaxValue + 1 })
        {
            Throws<InvalidDataException>(
                () => library.SaveDlc(id, [new() { AppId = bad }]),
                "invalid catalog entry"
            );
            Throws<InvalidDataException>(
                () =>
                    LibraryImport.ValidateChanges(
                        "",
                        $"[DLC]\n{bad}=item",
                        0,
                        [new() { AppId = bad, Name = "item" }]
                    ),
                "invalid IDs are rejected before import"
            );
            if (bad == 0)
                continue;
            var changed = library.LoadGames().Single();
            changed.AppId = bad;
            Throws<InvalidDataException>(() => library.Update(changed), "invalid app ID on update");
            Throws<InvalidDataException>(
                () => library.Insert(new() { Folder = "other", AppId = bad }),
                "invalid app ID on insert"
            );
            Throws<InvalidDataException>(
                () => LibraryImport.ValidateChanges("", $"[Main]\nRealAppId={bad}", bad, []),
                "invalid app ID on import"
            );
        }
        Check(
            saved.SequenceEqual(File.ReadAllBytes(library.LibraryPath))
                && library.LoadDlc(id).Single() is { AppId: 42, Name: "original" },
            "rejected entries leave the file and the in-memory view intact"
        );
        library.SaveDlc(id, [new() { AppId = uint.MaxValue }]);
        Check(library.LoadDlc(id).Single().AppId == uint.MaxValue, "the upper limit is inclusive");
    }

    [TestMethod]
    public void CheckScannerNumberSyntax()
    {
        var folder = root.CreateSubdirectory("id-syntax").FullName;
        File.WriteAllText(Path.Combine(folder, "steam_appid.txt"), "+42");
        File.WriteAllText(Path.Combine(folder, "SteamShim.ini"), "[Main]\nRealAppId=24");
        Check(GameScanner.DetectAppId(folder) == 24, "invalid signed text falls back to the profile");
        foreach (var value in new[] { "+4", "0", "-1", "23\0", "4294967296" })
            Check(GameScanner.ReadAppId("[Main]\nRealAppId=" + value) == 0, "reject invalid profile ID");
    }

    [TestMethod]
    public void CheckScannerMetadata()
    {
        var location = root.CreateSubdirectory("metadata").FullName;
        var ini = Path.Combine(location, "SteamShim.ini");
        const string text =
            "[Other]\r\nRealAppId=19\r\n[Main]\r\nRealAppIdBackup=3\r\nRealAppId=\"41\"\r\nTitle=Grüße";
        File.WriteAllText(ini, text, CodePagesEncodingProvider.Instance.GetEncoding(1252)!);
        Check(
            GameScanner.ImportExistingIni(location) == text && GameScanner.DetectAppId(location) == 41,
            "legacy encoding, exact INI section and complete key"
        );
        var bad = Path.Combine(location, "bad.exe");
        File.WriteAllBytes(bad, [1, 2, 3]);
        Check(GameScanner.ScanExecutables(location).Count == 0, "ignore a truncated executable");
        var missing = Path.Combine(location, "gone.exe");
        Check(GameScanner.SuggestTitle(missing) == "metadata", "missing version data falls back to folder");
    }

    [TestMethod]
    public void CheckStandaloneFileSafety()
    {
        var bundle = root.CreateSubdirectory("samples").FullName;
        var target = root.CreateSubdirectory("target").FullName;
        var game = new GameRecord { Folder = target, IniText = "[Main]\nTitle=Test" };
        foreach (
            var name in new[]
            {
                "SteamShim.Loader.exe",
                "SteamShim.Loader.x86.exe",
                "SteamShim.dll",
                "SteamShim.Overlay.dll",
                @"x86\SteamShim.dll",
                @"x86\SteamShim.Overlay.dll",
            }
        )
        {
            var path = Path.Combine(bundle, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "placeholder");
        }
        var blocked = Path.Combine(bundle, "x86", "SteamShim.Overlay.dll");
        using (File.Open(blocked, FileMode.Open, FileAccess.Read, FileShare.None))
            Throws<IOException>(
                () => GameRunner.DeployStandalone(game, bundle),
                "failure after copying several files"
            );
        Check(
            !Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any()
                && game.FileHashes == null,
            "a failed copy rolls back only its own files"
        );
        GameRunner.DeployStandalone(game, bundle);
        var ini = Path.Combine(target, "SteamShim.ini");
        var hash = game.FileHashes![ini];
        File.WriteAllText(ini, "user edits");
        GameRunner.RevertStandalone(game);
        Check(
            game.FileHashes is { Count: 1 }
                && game.FileHashes[ini] == hash
                && File.ReadAllText(ini) == "user edits",
            "revert keeps modified files and their original receipts"
        );
        File.WriteAllText(ini, game.IniText);
        GameRunner.RevertStandalone(game);
        Check(
            !File.Exists(ini) && game.FileHashes == null,
            "retry can finish after the original is restored"
        );

        game.FileHashes = new() { [ini] = hash };
        GameRunner.RevertStandalone(game);
        Check(game.FileHashes == null, "an absent file retires its receipt");
        File.WriteAllText(ini, game.IniText);
        GameRunner.RevertStandalone(game);
        Check(File.Exists(ini), "an identical later replacement belongs to the user");

        game.FileHashes = new() { [ini] = hash };
        using (File.Open(ini, FileMode.Open, FileAccess.Read, FileShare.None))
            Throws<IOException>(() => GameRunner.RevertStandalone(game), "locked files need a retry");
        Check(game.FileHashes?[ini] == hash && File.Exists(ini), "a lock does not retire the receipt");
    }

    [TestMethod]
    public void CheckTrackedIniEdit()
    {
        var folder = root.CreateSubdirectory("receipt").FullName;
        var path = Path.Combine(folder, "SteamShim.ini");
        const string input = "; Grüße\n[Other]\nExe=keep\n[SteamShim]\nExe=\n";
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        File.WriteAllText(path, input, encoding);
        var game = new GameRecord
        {
            Folder = folder,
            Exe = Path.Combine(folder, "test.exe"),
            FileHashes = new() { [path] = FileOwnership.Fingerprint(path) },
        };
        GameRunner.WriteLoaderSection(game, path);
        Check(
            FileOwnership.IsUnchanged(game, path)
                && File.ReadAllText(path, encoding) == input.Replace("Exe=\n", "Exe=test.exe\n"),
            "tracked edits preserve legacy encoding, section and line endings and update their receipt"
        );
        File.WriteAllText(path, input, encoding);
        Throws<IOException>(
            () => GameRunner.WriteLoaderSection(game, path),
            "untracked replacement is protected"
        );
        Check(File.ReadAllText(path, encoding) == input, "refused edit changes no bytes");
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
