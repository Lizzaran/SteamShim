using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.DesktopUI;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

public sealed partial class DataChecks
{
    [TestMethod]
    public void CheckLibraryReadDigest()
    {
        using var library = GameLibrary.CreateTemporary();
        var path = library.LibraryPath;
        var seen = new List<string?>();
        library.LoadGames(seen.Add);
        Check(seen.Count == 1 && seen[0] == null, "absent document observed");
        library.Insert(
            new GameRecord { Title = "Alpha", Folder = root.CreateSubdirectory("observed").FullName }
        );
        var original = File.ReadAllText(path);
        var digest = FileStamp.Read(path).Digest;
        var shown = library.LoadGames(hash =>
        {
            seen.Add(hash);
            File.WriteAllText(path, original.Replace("Alpha", "Bravo"));
        });
        Check(
            shown.Single().Title == "Alpha"
                && seen.Last() == digest
                && seen.Last() != FileStamp.Read(path).Digest,
            "observed hash describes the decoded snapshot"
        );
        Check(
            library.LoadGames(seen.Add).Single().Title == "Bravo"
                && seen.Last() == FileStamp.Read(path).Digest,
            "next snapshot sees the replacement"
        );
        File.WriteAllText(path, "{");
        Throws<InvalidDataException>(() => library.LoadGames(seen.Add), "damaged snapshot still rejected");
        Check(seen.Last() == FileStamp.Read(path).Digest, "damaged snapshot monitored for changes");
    }

    [TestMethod]
    public void CheckDamagedFolderEntry()
    {
        using var library = GameLibrary.CreateTemporary();
        var known = root.CreateSubdirectory("valid-path").FullName;
        var target = root.CreateSubdirectory("fixed-path").FullName;
        var invalid = Path.Combine(root.FullName, "old") + "\0folder";
        File.WriteAllText(
            library.LibraryPath,
            System.Text.Json.JsonSerializer.Serialize(
                new
                {
                    Games = new[]
                    {
                        new
                        {
                            Id = 1,
                            Title = "Old",
                            Folder = invalid,
                        },
                        new
                        {
                            Id = 2,
                            Title = "Valid",
                            Folder = known,
                        },
                    },
                    Dlc = Array.Empty<object>(),
                }
            )
        );
        var bad = library.LoadGames().First(g => g.Id == 1);
        Check(library.FindByFolder(known)?.Title == "Valid", "bad folder does not hide a valid game");
        var extra = root.CreateSubdirectory("additional-path").FullName;
        library.Insert(new GameRecord { Title = "Extra", Folder = extra });
        Throws<InvalidOperationException>(
            () => Profile.EditEntry(library, bad, "Duplicate", known),
            "duplicate rejection still applies to a damaged game"
        );
        Profile.EditEntry(library, bad, "Fixed", target);
        Check(
            library.FindByFolder(target)?.Title == "Fixed" && library.LoadGames().Count == 3,
            "a damaged game can be relinked without removal"
        );
    }

    [TestMethod]
    public void CheckLegacyMoveDuringSave()
    {
        using var library = GameLibrary.CreateTemporary();
        var old = root.CreateSubdirectory("busy-legacy-old").FullName;
        var next = root.CreateSubdirectory("busy-legacy-new").FullName;
        var game = new GameRecord { Title = "Legacy", Folder = old };
        library.Insert(game);
        var legacy = Profile.LegacyProfilePath(library, game);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        var ini = Path.Combine(old, "SteamShim.ini");
        var before = File.ReadAllBytes(library.LibraryPath);
        File.WriteAllText(legacy, $"[Main]\nInstallDir={old}\nLanguage=german\n");
        // A named mutex is recursive on the same thread. Simulate a separate editor.
        using (AtomicFile.AcquireDocumentWriter(legacy))
        {
            Task.Factory.StartNew(
                    () =>
                    {
                        Throws<IOException>(
                            () => Profile.EditEntry(library, game, game.Title, next),
                            "busy legacy profile blocks relocation"
                        );
                        Throws<IOException>(
                            () => Profile.MoveSettings(library, game, true),
                            "busy legacy profile blocks export"
                        );
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
                .GetAwaiter()
                .GetResult();
            Check(
                before.SequenceEqual(File.ReadAllBytes(library.LibraryPath))
                    && !File.Exists(ini)
                    && !File.Exists(library.LibraryPath + ".profile-move"),
                "blocked operations leave no partial changes"
            );
            File.WriteAllText(legacy, $"[Main]\nInstallDir={old}\nLanguage=french\n");
        }
        Profile.MoveSettings(library, game, true);
        Check(Profile.Open(ini).Saved.Language == "french", "retry exports the completed save");
    }

    [TestMethod]
    public void CheckAmbiguousIniHeaders()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord
        {
            Title = "Malformed",
            Folder = root.CreateSubdirectory("damaged-section").FullName,
            ProfileMode = "Standalone",
        };
        library.Insert(game);
        var ini = Path.Combine(game.Folder, "SteamShim.ini");
        var before = File.ReadAllBytes(library.LibraryPath);
        foreach (var header in new[] { "[Other] ; version=2", "[Other=Value", "\uFEFF[Other" })
        {
            var text = $"[Main]\nBuildId=22\n{header}\nLanguage=german\n";
            File.WriteAllText(ini, text);
            Check(new ProfileIndex().Read(library, game).Warning != null, "misplaced field after " + header);
            Throws<InvalidDataException>(
                () => Profile.MoveSettings(library, game, false),
                "ambiguous section cannot be imported"
            );
            Check(
                File.ReadAllText(ini) == text && before.SequenceEqual(File.ReadAllBytes(library.LibraryPath)),
                "invalid document kept intact"
            );
        }
        File.WriteAllText(ini, "[Main]\nLanguage=italian\n[Other]\n[tag]=[one]\n");
        Check(Profile.Open(ini).Saved.Language == "italian", "bracketed extension keys remain valid");
    }

    [TestMethod]
    public void CheckLegacyEditConflict()
    {
        using var library = GameLibrary.CreateTemporary();
        var entry = new GameRecord { Title = "Old", Folder = root.CreateSubdirectory("old").FullName };
        library.Insert(entry);
        var path = Profile.LegacyProfilePath(library, entry);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var before = File.ReadAllBytes(library.LibraryPath);
        var draft = Profile.ForGame(entry, library);
        void RejectChange()
        {
            Throws<IOException>(
                () => draft.Save(draft.Path!, draft.Saved with { BuildId = "55" }),
                "legacy conflict"
            );
            Check(
                File.ReadAllBytes(library.LibraryPath).SequenceEqual(before),
                "legacy conflict leaves JSON intact"
            );
        }
        File.WriteAllText(path, "[Main]\nLanguage=german\n");
        RejectChange();
        draft = Profile.ForGame(entry, library);
        File.WriteAllText(path, "[Main]\nLanguage=french\n");
        RejectChange();
        File.Delete(path);
        RejectChange();
        File.WriteAllText(path, "[Main]\nLanguage=french\n");
        draft = Profile.ForGame(entry, library);
        draft.Save(draft.Path!, draft.Saved with { BuildId = "55" });
        File.WriteAllText(path, "[Main]\nLanguage=italian\n");
        draft.Save(draft.Path!, draft.Saved with { BuildId = "56" });
        Check(
            Profile.ForGame(library.LoadGames().Single(), library).Saved
                is { Language: "french", BuildId: "56" },
            "JSON remains authoritative after first save"
        );
    }

    [TestMethod]
    public void CheckStandaloneResetAndPaths()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord
        {
            Title = "Test",
            Folder = root.CreateSubdirectory("standalone-reset").FullName,
            ProfileMode = "Standalone",
        };
        library.Insert(game);
        var ini = Path.Combine(game.Folder, "SteamShim.ini");
        foreach (
            var value in new[]
            {
                "[Profile.Game]\nAppId=620",
                "[Profile.Game]\nArguments=abc",
                "[Profile.Interfaces]\nApps=true",
                "[Profile.DLC]\n10=Sample",
            }
        )
        {
            File.WriteAllText(ini, $"; keep\n{value}\n[Other]\nKey=unchanged\n");
            var profile = Profile.ForGame(game, library);
            Check(
                profile.ExplorerPath("bin", "") == Path.Combine(game.Folder, "bin"),
                "relative folder in game profile"
            );
            Check(
                profile.ExplorerPath("bin", root.FullName) == Path.Combine(root.FullName, "bin"),
                "explicit installation directory wins"
            );
            Check(
                Profile.Open(ini).ExplorerPath("bin", "") == "bin",
                "independent file has no implicit game folder"
            );
            profile.Save(ini, new Preferences());
            Check(
                Profile.Open(ini).HasProfileValues && new ProfileIndex().Read(library, game).Warning == null,
                "reset leaves valid INI"
            );
            Check(
                File.ReadAllText(ini).Contains("Key=unchanged") && File.ReadAllText(ini).Contains("; keep"),
                "reset preserves unrelated text"
            );
        }
        Profile.MoveSettings(library, game, false);
        Check(!Profile.UsesGameIni(library.LoadGames().Single()), "reset profile can switch back");
    }

    [TestMethod]
    public void CheckRestoredProfileIds()
    {
        using var library = GameLibrary.CreateTemporary();
        var dir = Path.GetDirectoryName(library.LibraryPath)!;
        var profiles = Directory.CreateDirectory(Path.Combine(dir, "Profiles"));
        library.Insert(new() { Title = "First", Folder = Path.Combine(dir, "first") });
        library.Insert(new() { Title = "Old", Folder = Path.Combine(dir, "old") });
        foreach (var id in new[] { 2, 3 })
            File.WriteAllText(
                Path.Combine(profiles.FullName, $"{id}.ini"),
                "[Profile.Game]\nExecutable=Old.exe\n"
            );
        File.WriteAllText(library.LibraryPath, "{");
        library.RestorePrevious();
        var game = new GameRecord { Title = "New", Folder = Path.Combine(dir, "new") };
        library.Insert(game);
        Check(
            game.Id == 4 && Profile.ForGame(game, library).Saved.Executable == "",
            "restored IDs avoid existing old profiles"
        );
        Check(profiles.GetFiles().Length == 2, "unassigned profiles preserved");
    }

    [TestMethod]
    public void CheckUnsupportedLibraryMode()
    {
        using var library = GameLibrary.CreateTemporary();
        var path = library.LibraryPath;
        var backup = path + ".previous";
        const string unsupported =
            """{"Games":[{"Id":1,"Title":"A","Folder":"Test","ProfileMode":"Future"}],"Dlc":[]}""";
        File.WriteAllText(path, unsupported);
        File.WriteAllText(backup, """{"Games":[],"Dlc":[]}""");
        Throws<NotSupportedException>(
            () => library.LoadGames(),
            "unsupported mode identified before binding"
        );
        Throws<NotSupportedException>(
            () => library.RestorePrevious(),
            "unsupported mode cannot be overwritten by recovery"
        );
        Check(File.ReadAllText(path) == unsupported, "unknown mode intact");
        File.WriteAllText(path, "{");
        File.WriteAllText(backup, unsupported);
        Throws<NotSupportedException>(
            () => library.PreviewPrevious(),
            "incompatible backup cannot be approved"
        );
        Throws<NotSupportedException>(
            () => library.RestorePrevious(),
            "incompatible backup cannot replace library"
        );
        Check(File.ReadAllText(path) == "{", "failed recovery preserves original");
    }

    [TestMethod]
    public void CheckSameStampChanges()
    {
        using var library = GameLibrary.CreateTemporary();
        var index = new ProfileIndex();
        var folder = root.CreateSubdirectory("same-time").FullName;
        var game = new GameRecord
        {
            Title = "Alpha",
            Folder = folder,
            ProfileMode = "Standalone",
        };
        library.Insert(game);
        var ini = Path.Combine(folder, "SteamShim.ini");
        var fixedTime = DateTime.UtcNow.AddDays(-1);
        void Write(string path, string value)
        {
            File.WriteAllText(path, value);
            File.SetLastWriteTimeUtc(path, fixedTime);
        }
        Write(ini, "[Profile.Game]\nAppId=620\n");
        Check(index.Read(library, game).Id == "620", "read initial profile");
        Write(ini, "[Profile.Game]\nAppId=621\n");
        Check(index.Read(library, game).Id == "621", "same-length INI rewrite with preserved timestamp");
        Check(
            index.Read(library, game).Id == "621" && index.Reads == 2,
            "unchanged profile not decoded again"
        );
        var json = File.ReadAllText(library.LibraryPath);
        Write(library.LibraryPath, json);
        var original = FileStamp.Read(library.LibraryPath);
        Write(library.LibraryPath, json.Replace("Alpha", "Bravo"));
        var changed = FileStamp.Read(library.LibraryPath);
        Check(
            original != changed && changed == FileStamp.Read(library.LibraryPath),
            "same-length library rewrite is detected once"
        );
        Check(library.LoadGames().Single().Title == "Bravo", "new library value visible");
        game.ProfileMode = "Managed";
        var legacy = Path.Combine(Path.GetDirectoryName(library.LibraryPath)!, "Profiles", $"{game.Id}.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        Write(legacy, "[Profile.Game]\nAppId=622\n");
        Check(index.Read(library, game).Id == "622", "legacy indexed");
        Write(legacy, "[Profile.Game]\nAppId=623\n");
        Check(index.Read(library, game).Id == "623", "legacy rewrite with preserved timestamp");
        for (int i = 0; i < 32; i++)
        {
            var id = (700 + i).ToString();
            Write(legacy, $"[Profile.Game]\nAppId={id}\n");
            Check(index.Read(library, game).Id == id, "rapid edits cannot reuse stale profile data");
        }
        var updates = index.Reads;
        File.SetLastWriteTimeUtc(legacy, fixedTime.AddHours(1));
        Check(
            index.Read(library, game).Id == "731" && index.Reads == updates,
            "timestamp-only change reuses parsed values"
        );
    }

    [TestMethod]
    public async Task CheckImplicitIniDestination()
    {
        var source = Path.Combine(root.FullName, "copy-source.ini");
        var target = Path.Combine(root.FullName, "copy-target.ini");
        var original = "; keep me\r\n[Main]\r\nLanguage=french\r\n";
        File.WriteAllText(source, original, System.Text.Encoding.Unicode);
        File.WriteAllText(target, "[Main]\nLanguage=italian\n");
        var before = File.ReadAllBytes(target);
        var edit = Profile.Open(source);
        var values = edit.Saved with { Language = "german" };
        var sourceBytes = File.ReadAllBytes(source);
        Throws<IOException>(
            () => edit.Save(source, values, requireNew: true),
            "implicit path cannot replace open INI"
        );
        Check(sourceBytes.SequenceEqual(File.ReadAllBytes(source)), "implicit path preserves open INI");
        Throws<IOException>(
            () => edit.Save(target, values, requireNew: true),
            "unconfirmed target is protected"
        );
        Check(
            edit.Path == source
                && edit.Saved.Language == "french"
                && before.SequenceEqual(File.ReadAllBytes(target)),
            "collision does not retarget editor or replace file"
        );
        File.Delete(target);
        using var start = new ManualResetEventSlim();
        bool Copy(string language)
        {
            var other = Profile.Open(source);
            start.Wait();
            try
            {
                other.Save(target, values with { Language = language }, requireNew: true);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        var first = Task.Run(() => Copy("one"));
        var second = Task.Run(() => Copy("two"));
        start.Set();
        var result = await Task.WhenAll(first, second);
        Check(result[0] != result[1], "only one concurrent creation succeeds");
        var winner = result[0] ? "one" : "two";
        Check(Profile.Open(target).Saved.Language == winner, "losing writer did not replace new file");
        Check(
            File.ReadAllBytes(target).AsSpan().StartsWith(System.Text.Encoding.Unicode.Preamble)
                && File.ReadAllText(target).Contains("; keep me"),
            "new copy preserves existing encoding and comments"
        );
        Check(
            File.ReadAllText(source) == original
                && !Directory.EnumerateFiles(root.FullName, ".atomic-*.tmp").Any(),
            "copy leaves source intact and no temporary files"
        );
    }

    [TestMethod]
    public void CheckManagedCardSources()
    {
        using var library = GameLibrary.CreateTemporary();
        var index = new ProfileIndex();
        var game = new GameRecord
        {
            Folder = root.CreateSubdirectory("managed-details").FullName,
            AppId = 111,
            Exe = "old.exe",
            IniText = "[Profile.Game]\nAppId=222\nExecutable=embedded.exe\n",
        };
        library.Insert(game);
        var baseline = File.ReadAllBytes(library.LibraryPath);
        void Match()
        {
            var profile = Profile.ForGame(game, library).Saved;
            var card = index.Read(library, game);
            Check(
                card == new CardDetails(profile.AppId, profile.Executable, null),
                "card and editor agree on managed source"
            );
        }
        Match();
        var legacy = Path.Combine(Path.GetDirectoryName(library.LibraryPath)!, "Profiles", $"{game.Id}.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "[Profile.Game]\nAppId=333\nExecutable=separate.exe\n");
        Match();
        Match();
        Check(index.Reads == 1, "unchanged legacy profile read once");
        File.WriteAllText(legacy, "[Profile.Game]\nAppId=334\nExecutable=renamed.exe\n");
        Match();
        Check(index.Reads == 2, "edited legacy profile refreshed");
        game.GuiSettings = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("{}");
        Match();
        game.GuiSettings = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
            """{"AppId":"bad"}"""
        );
        Check(
            index.Read(library, game) is { Warning: not null, Id: null },
            "broken managed profile does not show old ID"
        );
        game.GuiSettings = null;
        File.Delete(legacy);
        Match();
        Check(
            File.ReadAllBytes(library.LibraryPath).SequenceEqual(baseline),
            "metadata lookup never rewrites an old library"
        );
    }

    [TestMethod]
    public void CheckPartialStandalone()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord
        {
            Folder = root.CreateSubdirectory("partial-standalone").FullName,
            ProfileMode = "Standalone",
        };
        library.Insert(game);
        var before = File.ReadAllBytes(library.LibraryPath);
        var ini = Path.Combine(game.Folder, "SteamShim.ini");
        var text = "; comment\n[Main]\nLanguage=german\n[Profile.Game\nAppId=222\n";
        File.WriteAllText(ini, text);
        Check(
            new ProfileIndex().Read(library, game).Warning != null,
            "malformed section after valid keys flagged"
        );
        Throws<InvalidDataException>(
            () => Profile.MoveSettings(library, game, false),
            "partial INI is not imported"
        );
        Check(
            File.ReadAllText(ini) == text && before.SequenceEqual(File.ReadAllBytes(library.LibraryPath)),
            "failed import preserves both sources"
        );
        File.WriteAllText(
            ini,
            text.Replace("[Profile.Game\n", "[Profile.Game]\n") + "[Extra]\nText=[ok\n; [comment\n"
        );
        Check(
            Profile.ForGame(game, library).Saved.AppId == "222",
            "brackets in values and comments remain valid"
        );
    }

    [TestMethod]
    public void CheckLegacyRelocation()
    {
        foreach (bool separate in new[] { false, true })
        {
            using var library = GameLibrary.CreateTemporary();
            var old = root.CreateSubdirectory("old-" + separate).FullName;
            var target = root.CreateSubdirectory("new-" + separate).FullName;
            var exe = Path.Combine(old, "bin", "sample.exe");
            var text =
                $"[Main]\nInstallDir={old}\nLanguage=italian\n[Profile.Game]\nExecutable={exe}\nWorkingFolder=bin\nAppId=620\n";
            var game = new GameRecord
            {
                Title = "Legacy",
                Folder = old,
                IniText = separate ? "" : text,
            };
            library.Insert(game);
            var local = Path.Combine(
                Path.GetDirectoryName(library.LibraryPath)!,
                "Profiles",
                $"{game.Id}.ini"
            );
            if (separate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                File.WriteAllText(local, text);
            }
            Directory.Delete(old);
            Profile.EditEntry(library, game, game.Title, target);
            var updated = library.LoadGames().Single();
            var settings = Profile.ForGame(updated, library).Saved;
            Check(
                settings.InstallDir == target
                    && settings.Executable == Path.Combine(target, "bin", "sample.exe"),
                "legacy absolute paths follow relocation"
            );
            Check(
                settings.WorkingFolder == "bin" && settings.Language == "italian" && settings.AppId == "620",
                "unrelated legacy values intact"
            );
            Check(
                updated.IniText == game.IniText && (!separate || File.ReadAllText(local) == text),
                "legacy sources untouched"
            );
            Check(!Directory.EnumerateFiles(target).Any(), "no files created at relocated folder");
        }
    }

    [TestMethod]
    public void CheckUnrecognizedStandalone()
    {
        using var library = GameLibrary.CreateTemporary();
        var folder = root.CreateSubdirectory("no-profile-values").FullName;
        var game = new GameRecord
        {
            Title = "Test",
            Folder = folder,
            ProfileMode = "Standalone",
        };
        library.Insert(game);
        var index = new ProfileIndex();
        string ini = Path.Combine(folder, "SteamShim.ini");
        foreach (var text in new[] { "[Main\nLanguage=french\n", "[Other]\nkey=value\n" })
        {
            File.WriteAllText(ini, text);
            Check(index.Read(library, game).Warning != null, "INI without recognized settings marked");
            Throws<InvalidDataException>(
                () => Profile.MoveSettings(library, game, false),
                "unsupported settings cannot be imported"
            );
            Check(File.ReadAllText(ini) == text, "unsupported INI unmodified");
        }
    }

    [TestMethod]
    public async Task CheckArtworkArrivalDuringFetch()
    {
        var dir = root.CreateSubdirectory("arriving-artwork").FullName;
        var path = Path.Combine(dir, "23.hero.jpg");
        byte[] manual = [255, 216, 255, 79, 255, 217];
        var handler = new CoverHandler { OnRequest = () => File.WriteAllBytes(path, manual) };
        using var http = new HttpClient(handler);
        var store = new CoverStore(http, directory: dir);
        var shown = await store.LoadAsync("23", true, default);
        Check(
            File.ReadAllBytes(path).SequenceEqual(manual) && shown?.SequenceEqual(manual) == true,
            "artwork placed during a download must win on disk and in memory"
        );
        handler.OnRequest = null;
        Check(
            (await store.LoadAsync("23", true, default))?[3] == 79 && handler.Calls == 1,
            "the inserted image stays cached"
        );
        Check(
            (await store.LoadAsync("23", true, default, refresh: true))?[3] == 1
                && File.ReadAllBytes(path)[3] == 1,
            "explicit refresh can replace the image"
        );
    }

    [TestMethod]
    public async Task CheckArtworkReceiptFailure()
    {
        var dir = root.CreateSubdirectory("artwork-receipts-busy").FullName;
        var handler = new CoverHandler();
        using var http = new HttpClient(handler);
        var store = new CoverStore(http, directory: dir);
        var file = Path.Combine(dir, "42.hero.jpg");
        File.WriteAllBytes(file, [255, 216, 255, 73, 255, 217]);
        await store.LoadAsync("42", true, default);
        File.WriteAllText(Path.Combine(dir, ".steamshim-artwork-v1"), "unrelated file");
        var updated = await store.LoadAsync("42", true, default, refresh: true);
        Check(
            updated?[3] == 1
                && File.ReadAllBytes(file)[3] == 1
                && (await store.LoadAsync("42", true, default))?[3] == 1,
            "a receipt failure after a successful refresh cannot leave stale data in memory"
        );
        Check(
            File.ReadAllText(Path.Combine(dir, ".steamshim-artwork-v1")) == "unrelated file",
            "conflicting metadata path is preserved"
        );
    }

    [TestMethod]
    public async Task CheckArtworkOwnership()
    {
        var dir = root.CreateSubdirectory("mixed-artwork").FullName;
        using var http = new HttpClient(new CoverHandler());
        var store = new CoverStore(http, directory: dir, diskBudget: 12);
        foreach (
            var name in new[] { "0.cover.jpg", "00042.hero.jpg", "+7.cover.jpg", "91.cover.jpg", "notes.jpg" }
        )
            File.WriteAllText(Path.Combine(dir, name), "keep");
        await store.LoadAsync("1", false, default);
        var edited = Path.Combine(dir, "1.cover.jpg");
        File.WriteAllBytes(edited, [255, 216, 255, 42, 255, 217]);
        File.SetLastWriteTimeUtc(edited, DateTime.UtcNow.AddDays(-3));
        await store.LoadAsync("2", false, default);
        var restart = new CoverStore(http, directory: dir, diskBudget: 12);
        await restart.LoadAsync("3", false, default);
        Check(File.ReadAllBytes(edited)[3] == 42, "externally replaced image is preserved");
        Check(!File.Exists(Path.Combine(dir, "2.cover.jpg")), "old owned image can be evicted after restart");
        foreach (
            var name in new[] { "0.cover.jpg", "00042.hero.jpg", "+7.cover.jpg", "91.cover.jpg", "notes.jpg" }
        )
            Check(File.ReadAllText(Path.Combine(dir, name)) == "keep", "preserve foreign artwork " + name);
    }

    [TestMethod]
    public async Task CheckBusyArtworkCache()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var dir = root.CreateSubdirectory("busy-art").FullName;
        using var http = new HttpClient(new CoverHandler());
        var store = new CoverStore(http, directory: dir, diskBudget: 12);
        var oldest = Path.Combine(dir, "1.cover.jpg");
        var other = Path.Combine(dir, "2.cover.jpg");
        await store.LoadAsync("1", false, default);
        await store.LoadAsync("2", false, default);
        File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddDays(-1));
        using var reading = File.OpenRead(oldest);
        var added = await store.LoadAsync("3", false, default, refresh: true);
        Check(
            added != null && File.Exists(Path.Combine(dir, "3.cover.jpg")),
            "locked neighbor does not break manual refresh"
        );
        Check(!File.Exists(other) && File.Exists(oldest), "locked oldest skipped to enforce budget");
    }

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
        internal Action? OnRequest;
        internal byte Marker = 1;
        internal bool Fail;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req,
            CancellationToken cancel
        )
        {
            Interlocked.Increment(ref Calls);
            OnRequest?.Invoke();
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
