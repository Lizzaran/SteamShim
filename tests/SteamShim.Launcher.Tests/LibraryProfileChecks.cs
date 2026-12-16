using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Profiles;

public sealed partial class LauncherTests
{
    [TestMethod]
    public void CheckManagedDataDirectoryRoundTrip()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord
        {
            Title = "Storage",
            Folder = root.CreateSubdirectory("storage-transfer").FullName,
            ProfileMode = "Managed",
            IniText = "[Main]\nRealAppId=42\n[Storage]\nDataDirectory=\n[Reconstruction]\nDataDirectory=old",
        };
        library.Insert(game);
        var managed = GameProfiles.ForGame(game, library);
        Check(managed.Saved.DataDirectory == "old", "legacy data path imported into managed profile");
        const string token = @"%LOCALAPPDATA%\SteamShim\42";
        managed.Save(managed.Path!, managed.Saved with { DataDirectory = token });
        var current = library.LoadGames().Single();
        GameProfiles.MoveSettings(library, current, true);
        var file = Path.Combine(game.Folder, "SteamShim.ini");
        var runtime = IniDocument.Load(file);
        Check(
            runtime.Get("Main", "RealAppId") == "42"
                && runtime.Get("Storage", "DataDirectory") == token
                && runtime.Get("Reconstruction", "DataDirectory") == "",
            "standalone export uses the active managed data path in the runtime sections"
        );
        GameProfiles.MoveSettings(library, library.LoadGames().Single(), false);
        var imported = GameProfiles.ForGame(library.LoadGames().Single(), library);
        Check(
            imported.Saved.DataDirectory == token && !File.Exists(file),
            "reimport retains the portable path"
        );
        imported.Save(imported.Path!, imported.Saved with { DataDirectory = "" });
        GameProfiles.MoveSettings(library, library.LoadGames().Single(), true);
        var cleared = IniDocument.Load(file);
        Check(
            cleared.Get("Storage", "DataDirectory") == ""
                && cleared.Get("Reconstruction", "DataDirectory") == ""
                && Profile.Open(file).Saved.DataDirectory == "",
            "clearing a managed override cannot resurrect the embedded legacy path"
        );
    }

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
            () => GameProfiles.EditEntry(library, bad, "Duplicate", known),
            "duplicate rejection still applies to a damaged game"
        );
        GameProfiles.EditEntry(library, bad, "Fixed", target);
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
        var legacy = GameProfiles.LegacyProfilePath(library, game);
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
                            () => GameProfiles.EditEntry(library, game, game.Title, next),
                            "busy legacy profile blocks relocation"
                        );
                        Throws<IOException>(
                            () => GameProfiles.MoveSettings(library, game, true),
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
        GameProfiles.MoveSettings(library, game, true);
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
                () => GameProfiles.MoveSettings(library, game, false),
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
        var path = GameProfiles.LegacyProfilePath(library, entry);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var before = File.ReadAllBytes(library.LibraryPath);
        var draft = GameProfiles.ForGame(entry, library);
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
        draft = GameProfiles.ForGame(entry, library);
        File.WriteAllText(path, "[Main]\nLanguage=french\n");
        RejectChange();
        File.Delete(path);
        RejectChange();
        File.WriteAllText(path, "[Main]\nLanguage=french\n");
        draft = GameProfiles.ForGame(entry, library);
        draft.Save(draft.Path!, draft.Saved with { BuildId = "55" });
        File.WriteAllText(path, "[Main]\nLanguage=italian\n");
        draft.Save(draft.Path!, draft.Saved with { BuildId = "56" });
        Check(
            GameProfiles.ForGame(library.LoadGames().Single(), library).Saved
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
                "[Main]\nRealAppId=620",
                "[Loader]\nArgs=abc",
                "[Interfaces]\nApps=true",
                "[DLC]\n10=Sample",
            }
        )
        {
            File.WriteAllText(ini, $"; keep\n{value}\n[Other]\nKey=unchanged\n");
            var profile = GameProfiles.ForGame(game, library);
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
        GameProfiles.MoveSettings(library, game, false);
        Check(!GameProfiles.UsesGameIni(library.LoadGames().Single()), "reset profile can switch back");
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
            File.WriteAllText(Path.Combine(profiles.FullName, $"{id}.ini"), "[Loader]\nExe=Old.exe\n");
        File.WriteAllText(library.LibraryPath, "{");
        library.RestorePrevious();
        var game = new GameRecord { Title = "New", Folder = Path.Combine(dir, "new") };
        library.Insert(game);
        Check(
            game.Id == 4 && GameProfiles.ForGame(game, library).Saved.Executable == "",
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
        Write(ini, "[Main]\nRealAppId=620\n");
        Check(index.Read(library, game).Id == "620", "read initial profile");
        Write(ini, "[Main]\nRealAppId=621\n");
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
        Write(legacy, "[Main]\nRealAppId=622\n");
        Check(index.Read(library, game).Id == "622", "legacy indexed");
        Write(legacy, "[Main]\nRealAppId=623\n");
        Check(index.Read(library, game).Id == "623", "legacy rewrite with preserved timestamp");
        for (int i = 0; i < 32; i++)
        {
            var id = (700 + i).ToString();
            Write(legacy, $"[Main]\nRealAppId={id}\n");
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
    public void CheckManagedCardSources()
    {
        using var library = GameLibrary.CreateTemporary();
        var index = new ProfileIndex();
        var game = new GameRecord
        {
            Folder = root.CreateSubdirectory("managed-details").FullName,
            AppId = 111,
            Exe = "old.exe",
            IniText = "[Main]\nRealAppId=222\n[Loader]\nExe=embedded.exe\n",
        };
        library.Insert(game);
        var baseline = File.ReadAllBytes(library.LibraryPath);
        void Match()
        {
            var profile = GameProfiles.ForGame(game, library).Saved;
            var card = index.Read(library, game);
            Check(
                card
                    == new CardDetails(
                        profile.AppId,
                        profile.Executable,
                        null,
                        new QuickValues(profile.Language, profile.Overlay, profile.Arguments)
                    ),
                "card and editor agree on managed source"
            );
        }
        Match();
        var legacy = Path.Combine(Path.GetDirectoryName(library.LibraryPath)!, "Profiles", $"{game.Id}.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "[Main]\nRealAppId=333\n[Loader]\nExe=separate.exe\n");
        Match();
        Match();
        Check(index.Reads == 1, "unchanged legacy profile read once");
        File.WriteAllText(legacy, "[Main]\nRealAppId=334\n[Loader]\nExe=renamed.exe\n");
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
        var text = "; comment\n[Main]\nLanguage=german\n[Loader\nExe=222.exe\n";
        File.WriteAllText(ini, text);
        Check(
            new ProfileIndex().Read(library, game).Warning != null,
            "malformed section after valid keys flagged"
        );
        Throws<InvalidDataException>(
            () => GameProfiles.MoveSettings(library, game, false),
            "partial INI is not imported"
        );
        Check(
            File.ReadAllText(ini) == text && before.SequenceEqual(File.ReadAllBytes(library.LibraryPath)),
            "failed import preserves both sources"
        );
        File.WriteAllText(ini, text.Replace("[Loader\n", "[Loader]\n") + "[Extra]\nText=[ok\n; [comment\n");
        Check(
            GameProfiles.ForGame(game, library).Saved.Executable == "222.exe",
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
                $"[Main]\nInstallDir={old}\nLanguage=italian\nRealAppId=620\n[Loader]\nExe={exe}\nWorkDir=bin\n";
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
            GameProfiles.EditEntry(library, game, game.Title, target);
            var updated = library.LoadGames().Single();
            var settings = GameProfiles.ForGame(updated, library).Saved;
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
                () => GameProfiles.MoveSettings(library, game, false),
                "unsupported settings cannot be imported"
            );
            Check(File.ReadAllText(ini) == text, "unsupported INI unmodified");
        }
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
        var firstWon = await FirstWriterWonAsync(
            () => GameProfiles.EditEntry(first, a, "One", folder),
            () => GameProfiles.EditEntry(second, b, "Two", folder)
        );
        var expected = firstWon ? "One" : "Two";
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
        var saved = GameProfiles.ForGame(game, library).Saved;
        File.WriteAllBytes(ini, original);
        GameProfiles.BeginMove(library, game, saved, original, replacement, out var held).Dispose();
        File.Move(ini, held);
        // Simulate an interruption after moving the existing INI and before writing the new file.
        var journal = library.LibraryPath + ".profile-move";
        var bytes = File.ReadAllBytes(journal);
        File.WriteAllBytes(journal, bytes[..(bytes.Length / 2)]);
        Throws<IOException>(
            () => GameProfiles.RecoverInterruptedMove(library),
            "truncated journal blocks a move"
        );
        Check(
            File.ReadAllBytes(held).SequenceEqual(original) && !File.Exists(ini),
            "interrupted file retained"
        );
        File.WriteAllBytes(journal, bytes);
        GameProfiles.RecoverInterruptedMove(library);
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
        var profile = GameProfiles.ForGame(Current(), library);
        profile.Save(
            profile.Path!,
            profile.Saved with
            {
                WorkingFolder = Path.Combine(folder, "bin"),
                DataDirectory = external,
            }
        );
        var old = Current();
        GameProfiles.EditEntry(library, old, "New", moved);
        var saved = GameProfiles.ForGame(Current(), library).Saved;
        Check(
            Current().Title == "New"
                && Current().Folder == moved
                && saved.Executable == Path.Combine(moved, "test.exe")
                && saved.WorkingFolder == Path.Combine(moved, "bin")
                && saved.DataDirectory == external,
            "relocate only paths inside the original directory"
        );
        Throws<IOException>(
            () => GameProfiles.EditEntry(library, old, "Stale", folder),
            "outdated relocation blocked"
        );
        Check(!Directory.EnumerateFiles(moved).Any(), "relocation does not write into the destination");
        var game = Current();
        game.ProfileMode = "Standalone";
        var index = new ProfileIndex();
        Check(index.Read(library, game).Warning != null, "missing file marked");
        var ini = Path.Combine(moved, "SteamShim.ini");
        File.WriteAllText(ini, "[Main]\nRealAppId=42\n");
        Check(
            index.Read(library, game).Id == "42" && index.Read(library, game).Id == "42" && index.Reads == 1,
            "unchanged INI decoded once"
        );
        File.WriteAllText(ini, "[Main]\nRealAppId=43\n");
        File.SetLastWriteTimeUtc(ini, DateTime.UtcNow.AddSeconds(-5));
        Check(index.Read(library, game).Id == "43" && index.Reads == 2, "external edit with same length");
        File.WriteAllText(ini, "[Main]\nRealAppId=bad\n");
        Check(
            index.Read(library, game) is { Warning: not null, Id: null },
            "malformed INI never returns old details"
        );
        File.WriteAllText(ini, "[Main]\nRealAppId=44\n[Loader]\nExe=fixed.exe");
        using (File.Open(ini, FileMode.Open, FileAccess.Write, FileShare.None))
            Check(index.Read(library, game).Warning != null, "locked INI flagged");
        Check(index.Read(library, game).Exe == "fixed.exe", "retries after temporary lock");
        File.Delete(ini);
        Directory.Delete(moved);
        Check(index.Read(library, game).Warning?.Contains("folder") == true, "missing game folder");
    }
}
