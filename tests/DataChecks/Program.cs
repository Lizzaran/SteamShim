using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

[TestClass]
public sealed partial class DataChecks : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("DataChecks-");
    private int checks;

    public void Dispose() => root.Delete(recursive: true);

    public static async Task Main(string[] args)
    {
        using var suite = new DataChecks();
        if (args is ["--benchmark"])
        {
            suite.RunBenchmarks();
            return;
        }
        suite.CheckLibrary();
        suite.CheckPreferredMode();
        suite.CheckDetachedEdits();
        suite.CheckRecovery();
        suite.CheckMissingLibrary();
        suite.CheckLibraryMetadata();
        suite.CheckImport();
        suite.CheckLegacyAndFailures();
        suite.CheckFileOwnership();
        suite.CheckIni();
        suite.CheckNormalizedDocument();
        suite.CheckDefaultSectionRoundTrip();
        suite.CheckLocalFileListing();
        await suite.CheckConcurrentLocalFiles();
        suite.CheckChangedDocuments();
        suite.CheckSaveRetry();
        suite.CheckConcurrentStats();
        suite.CheckCachedLibrary();
        suite.CheckRelocationAndIndex();
        suite.CheckLegacyRelocation();
        suite.CheckManagedCardSources();
        suite.CheckRestoredProfileIds();
        suite.CheckLegacyEditConflict();
        suite.CheckLegacyMoveDuringSave();
        suite.CheckDamagedFolderEntry();
        suite.CheckLibraryReadDigest();
        suite.CheckAmbiguousIniHeaders();
        suite.CheckStandaloneResetAndPaths();
        suite.CheckUnsupportedLibraryMode();
        suite.CheckSameStampChanges();
        suite.CheckPartialStandalone();
        await suite.CheckImplicitIniDestination();
        suite.CheckUnrecognizedStandalone();
        await suite.CheckBusyArtworkCache();
        await suite.CheckArtworkOwnership();
        await suite.CheckArtworkArrivalDuringFetch();
        await suite.CheckArtworkReceiptFailure();
        await suite.CheckArtworkCache();
        await suite.CheckCompetingRenames();
        suite.CheckInterruptedReplacement();
        suite.CheckInterruptedMoves();
        suite.CheckIncompleteMove();
        await suite.CheckMoveDuringSave();
        suite.CheckProfileEncoding();
        await suite.CheckStoreTransport();
        suite.CheckDesktopProfile();
        suite.CheckGameSettingsSource();
        suite.CheckStorageSwitch();
        suite.CheckOrderedCatalog();
        await suite.CheckParallelProfileSaves();
        await suite.CheckStoreSearch();
        await suite.CheckLocalCatalog();
        await suite.CheckPublicCatalog();
        suite.CheckQuotes();
        await suite.CheckParallelIniSaves();
        await suite.CheckEditor();
        await suite.CheckDocumentChanges();
        await suite.CheckEditorValues();
        Console.WriteLine($"PASS: {suite.checks} isolated data and editor checks");
    }

    private void Check(bool ok, string description)
    {
        if (!ok)
        {
            throw new InvalidOperationException(description);
        }
        checks++;
    }

    private void Throws<T>(Action act, string description)
        where T : Exception
    {
        try
        {
            act();
        }
        catch (T)
        {
            checks++;
            return;
        }
        throw new InvalidOperationException(description);
    }

    [TestMethod]
    public void CheckDesktopProfile()
    {
        var folder = root.CreateSubdirectory("profiles").FullName;
        var path = Path.Combine(folder, "profile.ini");
        var legacy = Path.Combine(folder, "old.gui.json");
        File.WriteAllText(
            legacy,
            """{"Language":"german","BuildId":"7","InstallDir":"","DataDirectory":""}"""
        );
        var profile = Profile.Open(legacy);
        Check(
            profile.Saved.Language == "german" && profile.Saved.Dlc.Length == 0,
            "load existing GUI profile"
        );
        var settings = profile.Saved with
        {
            Arguments = "one two",
            Interfaces = ["Apps", "Friends"],
            Dlc = [new AddOn("12", "A = B")],
        };
        profile.Save(path, settings);
        File.AppendAllText(path, "\n; saved comment\n[Other]\nExtra=value\n");
        var opened = Profile.Open(path);
        Check(opened.Saved.Language == "german" && opened.Saved.Arguments == "one two", "INI preferences");
        Check(opened.Saved.Interfaces.SequenceEqual(settings.Interfaces), "INI interface selections");
        Check(opened.Saved.Dlc.SequenceEqual(settings.Dlc), "INI catalog names");
        opened.Save(path, opened.Saved with { Language = "english", Dlc = [] });
        Check(Profile.Open(path).Saved.Dlc.Length == 0, "removed entries stay removed");
        var text = File.ReadAllText(path);
        Check(
            text.Contains("; saved comment") && text.Contains("Extra=value"),
            "preserve unrelated INI data"
        );
        Throws<IOException>(() => profile.Save(path, settings), "reject outdated INI edits");
        Throws<IOException>(
            () => new Profile(path).Save(path, settings),
            "never replace an unseen game profile"
        );
        Throws<InvalidDataException>(
            () => opened.Save(path, settings with { Dlc = [new("7", "A"), new("007", "B")] }),
            "duplicate add-on IDs"
        );
        Check(File.ReadAllText(path) == text, "rejected profile edits preserved the original");
    }

    [TestMethod]
    public void CheckGameSettingsSource()
    {
        var location = root.CreateSubdirectory("managed-profiles").FullName;
        using var library = new GameLibrary(location);
        var profiles = Directory.CreateDirectory(Path.Combine(location, "Profiles")).FullName;
        var folder = root.CreateSubdirectory("game-settings").FullName;
        var local = Path.Combine(profiles, "7.ini");
        var standalone = Path.Combine(folder, "SteamShim.ini");
        var game = new GameRecord
        {
            Id = 7,
            Title = "Profile display name",
            Folder = folder,
            AppId = 99,
            Exe = "Example.exe",
            IniText = "[Main]\nLanguage=library\n",
            PreferredMode = "Standalone",
        };
        var initial = Profile.ForGame(game, library);
        Check(
            initial.IsManaged
                && initial.GameTitle == game.Title
                && initial.Path == library.LibraryPath
                && initial.Saved.Executable == game.Exe
                && initial.Saved.Language == "library",
            "managed starts with library metadata"
        );
        new Profile(local).Save(local, initial.Saved with { Language = "local" });
        var before = File.ReadAllBytes(local);

        game.Standalone = true;
        game.PreferredMode = "Managed";
        Throws<FileNotFoundException>(
            () => Profile.ForGame(game, library),
            "missing standalone INI never falls back"
        );
        Check(!File.Exists(standalone), "no implicit creation in game folder");
        File.WriteAllText(standalone, "[Main]\nLanguage=a\nLanguage=b\n");
        Throws<InvalidDataException>(
            () => Profile.ForGame(game, library),
            "ambiguity in game INI is reported"
        );
        const string text = "; comment\r\n[Main]\r\nLanguage=game\r\nBuildId=12\r\n[Other]\r\nNote=keep\r\n";
        File.WriteAllText(standalone, text, new UTF8Encoding(true));
        var loaded = Profile.ForGame(game, library);
        Check(
            loaded.Path == standalone
                && loaded.IsStandaloneIni
                && loaded.GameTitle == game.Title
                && loaded.Saved.Language == "game",
            "recorded standalone mode selects the game INI despite opposite preference"
        );
        Check(
            loaded.Saved.AppId == "" && loaded.Saved.Executable == "",
            "standalone does not merge library defaults"
        );
        loaded.Save(loaded.Path!, loaded.Saved with { Language = "german" });
        Check(
            File.ReadAllBytes(standalone)
                .SequenceEqual(
                    new UTF8Encoding(true)
                        .GetPreamble()
                        .Concat(Encoding.UTF8.GetBytes(text.Replace("Language=game", "Language=german")))
                ),
            "only edited value changed, preserving BOM, line endings and unknown content"
        );
        Check(
            before.SequenceEqual(File.ReadAllBytes(local)) && game.IniText.Contains("Language=library"),
            "standalone leaves local profile and library alone"
        );
        Check(Profile.ForGame(game, library).Saved.Language == "german", "game INI reopens with new values");
        File.AppendAllText(standalone, "; external edit\r\n");
        Throws<IOException>(
            () => loaded.Save(standalone, loaded.Saved with { BuildId = "18" }),
            "external game INI changes protected"
        );
        Check(File.ReadAllText(standalone).Contains("; external edit"), "external data preserved");
        var copy = Path.Combine(profiles, "copy.ini");
        loaded.Save(copy, loaded.Saved);
        Check(
            !loaded.IsStandaloneIni && loaded.GameTitle == null && loaded.Path == copy,
            "Save as stops targeting game INI"
        );
        game.Standalone = false;
        game.PreferredMode = "Standalone";
        var managed = Profile.ForGame(game, library);
        Check(
            managed.Path == library.LibraryPath && managed.IsManaged && managed.Saved.Language == "local",
            "managed still uses the saved local profile"
        );
    }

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

    [TestMethod]
    public void CheckIni()
    {
        var file = Path.Combine(root.FullName, "sample.ini");
        const string input = "; Grüße\r\n[General]\nName=Elise\r\nMode=dark";
        foreach (
            var encoding in new Encoding[]
            {
                new UTF8Encoding(false),
                Encoding.UTF8,
                Encoding.Unicode,
                Encoding.BigEndianUnicode,
                Encoding.UTF32,
                CodePagesEncodingProvider.Instance.GetEncoding(1252)!,
            }
        )
        {
            File.WriteAllText(file, input, encoding);
            var original = File.ReadAllBytes(file);
            var ini = IniFile.Load(file);
            ini.Save(file);
            Check(original.SequenceEqual(File.ReadAllBytes(file)), $"unchanged {encoding.WebName}");
            ini.Set("General", "Name", "Amélie");
            ini.Save(file);
            Check(
                File.ReadAllText(file, encoding) == input.Replace("Elise", "Amélie"),
                "edit preserves other lines"
            );
        }
        var unrepresentable = IniFile.Load(file);
        unrepresentable.Set("General", "Name", "東京");
        var before = File.ReadAllBytes(file);
        Throws<EncoderFallbackException>(() => unrepresentable.Save(file), "reject lossy re-encoding");
        Check(File.ReadAllBytes(file).SequenceEqual(before), "failed encoding preserves original");
        Check(
            IniDocument.Parse("\uFEFF [General]\nName=Elise").Get("general", "name") == "Elise",
            "BOM and whitespace"
        );
        Check(IniSchema.FromIni("ON") && !IniSchema.FromIni("off"), "editor handles legacy boolean spelling");
        var opened = IniFile.Load(file);
        File.WriteAllText(file, "external change");
        Throws<IOException>(() => opened.Save(file), "external edits detected");
        Check(File.ReadAllText(file) == "external change", "external edits preserved");
        Throws<InvalidDataException>(
            () => IniFile.Parse("[A]\nk=1\n[a]\nK=2").ValidateForEditing(),
            "ambiguous duplicate"
        );
        Throws<ArgumentException>(() => opened.Set("General", "Name", "A\n[B]"), "no embedded line breaks");
        Check(
            !root.EnumerateFiles(".atomic-*.tmp", SearchOption.AllDirectories).Any(),
            "temporary files cleaned up"
        );
    }

    [TestMethod]
    public async Task CheckParallelIniSaves()
    {
        var file = Path.Combine(root.FullName, "concurrent.ini");
        File.WriteAllText(file, "[General]\nName=original\n;" + new string('x', 128000));
        var left = IniFile.Load(file);
        var right = IniFile.Load(file);
        left.Set("General", "Name", "left");
        right.Set("General", "Name", "right");

        using var start = new Barrier(2);
        bool TrySave(IniFile ini)
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Concurrent writers did not start.");
            }
            try
            {
                ini.Save(file);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        var results = await Task.WhenAll(Task.Run(() => TrySave(left)), Task.Run(() => TrySave(right)));
        Check(results[0] != results[1], "exactly one competing save may succeed");
        Check(
            IniFile.Load(file).Get("General", "Name") == (results[0] ? "left" : "right"),
            "the accepted edit remains on disk"
        );
    }

    [TestMethod]
    public async Task CheckEditor()
    {
        var file = Path.Combine(root.FullName, "editor.ini");
        const string contents = "[Main]\nLanguage=english\n";
        File.WriteAllText(file, contents);
        var first = new ConfigEditorViewModel();
        first.LoadFrom(file);
        var second = new ConfigEditorViewModel();
        second.LoadText(contents);
        Throws<InvalidDataException>(
            () => first.LoadText("[general]\nMode=A\nMODE=B"),
            "ambiguous file rejected before editing"
        );
        Check(first.FilePath == file, "failed open keeps earlier document");
        first.BuildId = "invalid";
        Check(await first.GetValidatedTextAsync() is null, "invalid changes cannot close dialog");
        Check(!await first.SaveToAsync(file), "validation rejects disk save");
        Check(first.IsDirty && File.ReadAllText(file) == contents, "failed edits retained, file unchanged");
        first.BuildId = "42";
        Check(await first.SaveToAsync(file), "valid correction saved");
        Check(
            !first.IsDirty && File.ReadAllText(file).Contains("BuildId=42"),
            "confirmed save resets dirty flag"
        );
        Check(!(await second.GetValidatedTextAsync())!.Contains("BuildId=42"), "dialog state independent");
        var before = File.ReadAllBytes(file);
        first.Language = "unsaved";
        File.WriteAllText(file, "newer editor data");
        Check(!await first.SaveToAsync(file) && first.IsDirty, "stale editor save is refused");
        Check(
            File.ReadAllText(file) == "newer editor data" && !File.ReadAllBytes(file).SequenceEqual(before),
            "editor preserves external changes"
        );
        first.LoadText("[Main]\r\nLanguage=english\r\n[Loader]\r\nVerbose=on\r\n");
        Check(first.Verbose, "legacy on does not load as false");
        var normalized = await first.GetValidatedTextAsync();
        Check(
            normalized is not null && IniFile.Parse(normalized).Get("Loader", "Verbose") == "true",
            "legacy boolean normalized"
        );
        second.LoadText("[Main]\nLanguage=english");
        second.Language = "changed";
        Check(!await second.SaveToAsync(root.FullName) && second.IsDirty, "I/O errors are surfaced");
    }

    [TestMethod]
    public void CheckQuotes()
    {
        foreach (
            var (raw, expected) in new[]
            {
                ("\"Example\"", "Example"),
                ("\"left\" \"right\"", "\"left\" \"right\""),
                ("\"one", "\"one"),
                ("\"a\"\"b\"", "a\"b"),
                ("\"  padded  \"", "  padded  "),
                ("\"\"", ""),
            }
        )
        {
            var source = "[General]\nName=" + raw;
            var editor = IniFile.Parse(source);
            var normalized = IniDocument.Parse(source);
            Check(
                editor.Get("General", "Name") == expected
                    && editor.Section("General").Single().Value == expected
                    && normalized.Get("General", "Name") == expected,
                "quote handling agrees for " + raw
            );
            editor.SetValue("General", "Name", expected);
            Check(editor.ToString() == source, "unchanged quote spelling preserved");
            normalized.Set("General", "Name", raw);
            Check(
                IniDocument.Parse(Encoding.UTF8.GetString(normalized.ToUtf8Bytes())).Get("General", "Name")
                    == raw,
                "literal quotes survive normalized serialization"
            );
        }
    }

    [TestMethod]
    public async Task CheckDocumentChanges()
    {
        var file = Path.Combine(root.FullName, "first.ini");
        var next = Path.Combine(root.FullName, "second.ini");
        File.WriteAllText(file, "[Main]\nLanguage=original");
        File.WriteAllText(next, "[Main]\nLanguage=next");
        var editor = new ConfigEditorViewModel();
        var dialogs = new FakeDialogs { OpenPath = next };
        editor.AttachDialogs(dialogs);
        await editor.OpenAsync(file);
        Check(dialogs.Prompts == 0 && editor.Language == "original", "clean document does not ask");
        editor.Language = "draft";
        await editor.OpenAsync();
        Check(
            dialogs.Prompts == 1 && editor.IsDirty && editor.Language == "draft" && editor.FilePath == file,
            "cancel keeps draft"
        );
        dialogs.OpenPath = null;
        await editor.OpenAsync();
        Check(dialogs.Prompts == 1 && editor.IsDirty, "cancelling picker does not prompt");
        dialogs.Choice = UnsavedChoice.Save;
        editor.BuildId = "invalid";
        await editor.OpenAsync(next);
        Check(
            editor.IsDirty && editor.FilePath == file && dialogs.Error == "Invalid values",
            "invalid draft blocks switching"
        );
        editor.BuildId = "12";
        await editor.OpenAsync(next);
        Check(
            !editor.IsDirty
                && editor.Language == "next"
                && IniFile.Load(file).Get("Main", "Language") == "draft",
            "save commits before switching"
        );
        editor.Language = "unsaved";
        dialogs.Choice = UnsavedChoice.Discard;
        await editor.OpenAsync(file + ".missing");
        Check(
            dialogs.Error == "Open failed" && editor.IsDirty && editor.Language == "unsaved",
            "failed open after discard preserves in-memory draft"
        );
        await editor.OpenAsync(file);
        Check(
            !editor.IsDirty
                && editor.Language == "draft"
                && IniFile.Load(next).Get("Main", "Language") == "next",
            "discard never touches previous file"
        );
        var untitled = new ConfigEditorViewModel { Language = "draft" };
        Check(!await untitled.CanLeaveAsync(), "no dialog cannot decide to discard");
        untitled.AttachDialogs(dialogs);
        dialogs.Choice = UnsavedChoice.Save;
        Check(
            untitled.SaveCommand.CanExecute(null) && !await untitled.CanLeaveAsync() && untitled.IsDirty,
            "cancelled save as blocks close"
        );
        Check(
            !await untitled.CanLeaveAsync(() => Task.FromResult(false)),
            "rejected library save blocks close"
        );
        Check(
            await untitled.CanLeaveAsync(() => Task.FromResult(true)),
            "library save callback controls close"
        );
        dialogs.SavePath = Path.Combine(root.FullName, "untitled.ini");
        Check(
            await untitled.CanLeaveAsync() && !untitled.IsDirty && File.Exists(dialogs.SavePath),
            "save as can complete a pending close"
        );
        var startup = new ConfigEditorViewModel();
        dialogs.Error = null;
        startup.AttachDialogs(dialogs);
        await startup.OpenAsync(file + ".missing");
        Check(dialogs.Error == "Open failed" && startup.FilePath == "", "missing startup argument surfaced");
        await startup.OpenAsync(Path.GetRelativePath(Environment.CurrentDirectory, file));
        Check(startup.FilePath == file, "relative startup path retained as an absolute save target");
    }

    [TestMethod]
    public async Task CheckEditorValues()
    {
        var editor = new ConfigEditorViewModel();
        var changes = new List<string?>();
        editor.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        editor.LoadText("[Main]\nLanguage=french\n[Loader]\nPollMs=31\n[DLC]\n7=\n; note\n8 = \"Name\"\n");
        Check(
            changes.Contains(nameof(editor.Language))
                && changes.Contains(nameof(editor.PollMs))
                && !changes.Contains("SetLoader")
                && !changes.Contains("SetDirty"),
            "bound property names"
        );
        var previous = editor.CliPreview;
        editor.Verbose = true;
        Check(
            editor.CliPreview != previous && changes.Contains(nameof(editor.CliPreview)),
            "preview refreshed"
        );
        foreach (
            var invalid in new[]
            {
                "[Loader]\nVerbose=unknown",
                "[SteamShim]\nQuiet=maybe",
                "[Misc]\nOverlay=",
                "[Interfaces]\nApps=2",
            }
        )
        {
            Throws<InvalidDataException>(() => editor.LoadText(invalid), "unrecognized boolean rejected");
            Check(
                editor.IsDirty && editor.Language == "french" && editor.Dlcs.Count == 2,
                "invalid boolean cannot overwrite pending changes"
            );
        }
        var text = await editor.GetValidatedTextAsync();
        Check(
            text is not null && text.Contains("7=\n; note\n8 = \"Name\""),
            "empty name and formatting preserved"
        );
        editor.Dlcs[1].Name = "";
        var empty = IniFile.Parse((await editor.GetValidatedTextAsync())!);
        Check(
            empty.Section("DLC").Count() == 2 && empty.Get("DLC", "8") == "",
            "clearing a name keeps the row"
        );
        editor.Dlcs[1].Id = "07";
        Check(await editor.GetValidatedTextAsync() is null, "normalized duplicate ID rejected");
        editor.Dlcs[1].Id = "";
        editor.Dlcs[1].Name = "Name";
        Check(await editor.GetValidatedTextAsync() is null, "named row without an ID rejected");
        editor.LoadText("[Loader]\nPollMs=NaN");
        Check(
            editor.PollMs == "NaN" && await editor.GetValidatedTextAsync() is null,
            "invalid number is not replaced"
        );
        var picker = new FakeDialogs { DirectoryPath = root.FullName };
        editor.AttachDialogs(picker);
        editor.BrowseInstallDirCommand.Execute(null);
        Check(
            editor.InstallDir == root.FullName && editor.IsDirty,
            "installation folder picker updates the draft"
        );
        picker.DirectoryPath = Path.Combine(root.FullName, "data");
        editor.BrowseDataDirCommand.Execute(null);
        Check(editor.DataDirectory == picker.DirectoryPath, "data folder selection is independent");
        picker.DirectoryPath = null;
        editor.BrowseInstallDirCommand.Execute(null);
        Check(editor.InstallDir == root.FullName, "cancelling the folder picker leaves the path unchanged");
    }

    private sealed class FakeDialogs : IDialogs
    {
        public UnsavedChoice Choice { get; set; }
        public int Prompts { get; private set; }
        public string? OpenPath { get; set; }
        public string? SavePath { get; set; }
        public string? DirectoryPath { get; set; }
        public string? Error { get; set; }

        public Task<UnsavedChoice> AskUnsavedAsync()
        {
            Prompts++;
            return Task.FromResult(Choice);
        }

        public Task<string?> PickOpenFile(string title, string patternName, params string[] patterns) =>
            Task.FromResult(OpenPath);

        public Task<string?> PickSaveFile(
            string title,
            string suggestedName,
            string patternName,
            params string[] patterns
        ) => Task.FromResult(SavePath);

        public Task<string?> PickDirectory(string title) => Task.FromResult(DirectoryPath);

        public Task ShowError(string title, string message)
        {
            Error = title;
            return Task.CompletedTask;
        }
    }
}
