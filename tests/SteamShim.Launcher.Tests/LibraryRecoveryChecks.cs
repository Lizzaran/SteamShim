using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Profiles;

public sealed partial class LauncherTests
{
    [TestMethod]
    public void CheckFailedSaveRetainsBothGenerations()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord { Title = "A", Folder = root.FullName };
        library.Insert(game);
        var path = library.LibraryPath;
        var previous = path + ".previous";
        foreach (var title in new[] { "B", "C" })
        {
            var current = File.ReadAllBytes(path);
            var backup = File.Exists(previous) ? File.ReadAllBytes(previous) : null;
            game.Title = title;
            foreach (var locked in backup == null ? new[] { path } : new[] { path, previous })
            {
                using (File.OpenRead(locked))
                {
                    try
                    {
                        library.Update(game);
                        throw new InvalidOperationException(
                            "Windows should block replacement of a locked file."
                        );
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                Check(current.SequenceEqual(File.ReadAllBytes(path)), "blocked save keeps current library");
                Check(
                    backup == null
                        ? !File.Exists(previous)
                        : backup.SequenceEqual(File.ReadAllBytes(previous)),
                    "blocked save preserves the backup or its absence"
                );
            }
            library.Update(game);
            Check(
                current.SequenceEqual(File.ReadAllBytes(previous))
                    && library.LoadGames().Single().Title == title,
                "successful retry rotates both generations"
            );
        }
    }

    [TestMethod]
    public void CheckFutureFormatWithDifferentFields()
    {
        using var library = GameLibrary.CreateTemporary();
        var path = library.LibraryPath;
        const string future = """{"Catalog":[{"Version":1}],"Version":2}""";
        File.WriteAllText(path, future);
        File.WriteAllText(path + ".previous", """{"Games":[],"Dlc":[]}""");
        var preview = library.PreviewPrevious();
        Throws<NotSupportedException>(
            () => library.LoadGames(),
            "detect incompatible library before binding"
        );
        Throws<NotSupportedException>(
            () => library.RestorePrevious(preview),
            "never downgrade a newer schema"
        );
        Check(File.ReadAllText(path) == future, "keep future library intact");
        File.WriteAllText(path + ".previous", future);
        Throws<NotSupportedException>(() => library.PreviewPrevious(), "reject an incompatible backup");
    }

    [TestMethod]
    public void CheckFilesChangedDuringModeConfirmation()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord
        {
            Title = "Confirm move",
            Folder = root.CreateSubdirectory("confirm").FullName,
        };
        library.Insert(game);
        var ini = Path.Combine(game.Folder, "SteamShim.ini");
        var legacy = GameProfiles.LegacyProfilePath(library, game);
        var libraryBefore = File.ReadAllBytes(library.LibraryPath);
        const string first = "[Main]\nLanguage=first";
        const string later = "[Main]\nLanguage=later";
        Action Prepare(GameRecord record, bool toStandalone) =>
            GameProfiles.PrepareMove(library, record, toStandalone);
        var export = Prepare(game, true);
        File.WriteAllText(ini, first);
        Throws<IOException>(export, "an INI created during confirmation cannot be replaced");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, first);
        export = Prepare(game, true);
        var stamp = File.GetLastWriteTimeUtc(legacy);
        File.WriteAllText(legacy, later);
        File.SetLastWriteTimeUtc(legacy, stamp);
        Throws<IOException>(export, "the move must refer to the managed source that was confirmed");
        Check(
            File.ReadAllBytes(library.LibraryPath).SequenceEqual(libraryBefore)
                && File.ReadAllText(ini) == first
                && File.ReadAllText(legacy) == later
                && !File.Exists(library.LibraryPath + ".profile-move"),
            "changes during confirmation never start the transfer"
        );
        Prepare(game, true)();
        var standalone = library.LoadGames().Single();
        var import = Prepare(standalone, false);
        File.WriteAllText(ini, first);
        Throws<IOException>(import, "a later version of the standalone INI cannot be imported and removed");
        Check(
            File.ReadAllText(ini) == first && GameProfiles.UsesGameIni(library.LoadGames().Single()),
            "a new confirmation is required"
        );
        Prepare(standalone, false)();
        Check(
            !File.Exists(ini)
                && GameProfiles.ForGame(library.LoadGames().Single(), library).Saved.Language == "first",
            "a fresh decision on the current document succeeds"
        );
    }

    [TestMethod]
    public void CheckBlockedLegacyProfile()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord
        {
            Title = "Legacy",
            Folder = root.FullName,
            IniText = "[Main]\nLanguage=earlier",
        };
        library.Insert(game);
        var index = new ProfileIndex();
        var legacy = GameProfiles.LegacyProfilePath(library, game);
        Directory.CreateDirectory(legacy);
        var card = index.Read(library, game);
        Check(
            card.Warning != null && card.Quick == null,
            "an unreadable legacy profile cannot fall back to stale embedded settings"
        );
        Throws<IOException>(
            () => GameProfiles.ForGame(game, library),
            "a directory cannot be opened as an old profile"
        );
        Directory.Delete(legacy);
        File.WriteAllText(legacy, "[Main]\nLanguage=repaired");
        Check(
            index.Read(library, game).Quick?.Language == "repaired"
                && GameProfiles.ForGame(game, library).Saved.Language == "repaired",
            "the repaired profile is used consistently"
        );
        File.Delete(legacy);
        Check(
            index.Read(library, game).Quick?.Language == "earlier",
            "a missing legacy file still permits the embedded fallback"
        );
    }

    [TestMethod]
    public void CheckOccupiedProfileId()
    {
        using var library = GameLibrary.CreateTemporary();
        var reserved = Path.Combine(Path.GetDirectoryName(library.LibraryPath)!, "Profiles", "1.ini");
        Directory.CreateDirectory(reserved);
        var game = new GameRecord { Title = "New", Folder = root.FullName };
        library.Insert(game);
        Check(
            game.Id == 2 && Directory.Exists(reserved) && GameProfiles.ForGame(game, library).IsManaged,
            "an occupied legacy path cannot be assigned to an unrelated new entry"
        );
    }

    [TestMethod]
    public void CheckLibraryWriteDuringMove()
    {
        var location = root.CreateSubdirectory("moving-library").FullName;
        var folder = root.CreateSubdirectory("moving-profile").FullName;
        using var library = new GameLibrary(location);
        var game = new GameRecord { Title = "Original", Folder = folder };
        library.Insert(game);
        var settings = GameProfiles.ForGame(game, library).Saved;
        var before = File.ReadAllBytes(library.LibraryPath);
        using var other = new GameLibrary(location);
        var changed = other.LoadGames().Single();
        changed.Title = "Changed";
        using (
            GameProfiles.BeginMove(
                library,
                game,
                settings,
                null,
                "[Main]\nLanguage=english"u8.ToArray(),
                out _
            )
        )
        {
            Throws<IOException>(() => other.Update(changed), "an active move blocks a competing rename");
            Throws<IOException>(
                () => other.Delete(changed.Id),
                "another window cannot remove a moving entry"
            );
        }
        Throws<IOException>(
            () => other.Delete(changed.Id),
            "an interrupted move needs recovery before deletion"
        );
        var editor = GameProfiles.ForGame(changed, other);
        Throws<IOException>(
            () => editor.Save(editor.Path!, settings with { Language = "german" }),
            "ordinary profile saves cannot commit over a pending move"
        );
        Check(
            File.ReadAllBytes(library.LibraryPath).SequenceEqual(before) && !library.HasBackup,
            "blocked writes preserve both library versions"
        );
        GameProfiles.RecoverInterruptedMove(other);
        other.Update(changed);
        Check(library.LoadGames().Single().Title == "Changed", "normal editing resumes after recovery");
    }

    [TestMethod]
    public void CheckStaleRemovalConfirmation()
    {
        using var library = GameLibrary.CreateTemporary();
        library.Insert(new GameRecord { Folder = root.FullName, Title = "First" });
        var displayed = library.LoadGames().Single();
        var updated = displayed.Copy();
        updated.Title = "Renamed during confirmation";
        library.Update(updated);
        var before = File.ReadAllBytes(library.LibraryPath);
        Throws<IOException>(
            () => library.Delete(displayed),
            "a confirmation for an outdated entry cannot remove its replacement"
        );
        Check(
            File.ReadAllBytes(library.LibraryPath).SequenceEqual(before),
            "stale confirmation leaves the current record intact"
        );
        library.Delete(library.LoadGames().Single());
        Check(library.LoadGames().Count == 0, "fresh confirmation removes the intended entry");
    }

    [TestMethod]
    public void CheckInterruptedImportWithMissingBackup()
    {
        var location = root.CreateSubdirectory("import-library").FullName;
        var folder = root.CreateSubdirectory("import-folder").FullName;
        using var library = new GameLibrary(location);
        var game = new GameRecord
        {
            Folder = folder,
            Title = "Import",
            ProfileMode = "Standalone",
        };
        library.Insert(game);
        var path = Path.Combine(folder, "SteamShim.ini");
        var original = Encoding.UTF8.GetBytes(
            "; original comment\r\n[Main]\r\nLanguage=dutch\r\n[Other]\r\nKey=keep\r\n"
        );
        File.WriteAllBytes(path, original);
        var settings = GameProfiles.ForGame(game, library).Saved;
        var backups = Path.Combine(location, "ProfileBackups");
        using (var move = GameProfiles.BeginMove(library, game, settings, original, null, out _))
        {
            var active = game.Copy();
            active.ProfileMode = "Managed";
            active.GuiSettings = JsonSerializer.SerializeToElement(
                settings,
                ProfileJsonContext.Default.Preferences
            );
            library.UpdateDesktopProfile(active, move);
        }
        var journal = library.LibraryPath + ".profile-move";
        File.Delete(Directory.GetFiles(backups).Single());
        Directory.Delete(backups);
        File.WriteAllText(backups, "occupied");
        Throws<IOException>(
            () => GameProfiles.RecoverInterruptedMove(library),
            "recovery must preserve the original while backup storage is unavailable"
        );
        Check(
            File.Exists(journal)
                && File.ReadAllBytes(path).SequenceEqual(original)
                && File.ReadAllText(backups) == "occupied",
            "the import can be retried without losing unsupported fields"
        );
        File.Delete(backups);
        GameProfiles.RecoverInterruptedMove(library);
        GameProfiles.RecoverInterruptedMove(library);
        Check(
            !File.Exists(path)
                && !File.Exists(journal)
                && File.ReadAllBytes(Directory.GetFiles(backups).Single()).SequenceEqual(original),
            "recovery recreates an exact copy before removing the imported file"
        );
    }

    [TestMethod]
    public void CheckInterruptedExportWithDamagedBackup()
    {
        var location = root.CreateSubdirectory("export-library").FullName;
        var folder = root.CreateSubdirectory("export-folder").FullName;
        using var library = new GameLibrary(location);
        var game = new GameRecord { Folder = folder, Title = "Export" };
        library.Insert(game);
        var path = Path.Combine(folder, "SteamShim.ini");
        var settings = GameProfiles.ForGame(game, library).Saved;
        var original = "; preserve these bytes\n[Other]\nKey=value\n"u8.ToArray();
        var exported = "[Main]\nLanguage=english\n"u8.ToArray();
        File.WriteAllBytes(path, original);
        string held;
        using (var move = GameProfiles.BeginMove(library, game, settings, original, exported, out held))
        {
            File.Move(path, held);
            File.WriteAllBytes(path, exported);
            var active = game.Copy();
            active.ProfileMode = "Standalone";
            library.UpdateDesktopProfile(active, move);
        }
        var backups = Directory.CreateDirectory(Path.Combine(location, "ProfileBackups")).FullName;
        var backup = Directory.GetFiles(backups).Single();
        File.WriteAllText(backup, "changed");
        var journal = library.LibraryPath + ".profile-move";
        Throws<IOException>(
            () => GameProfiles.RecoverInterruptedMove(library),
            "a changed backup cannot authorize discarding the original"
        );
        Check(
            File.ReadAllBytes(held).SequenceEqual(original)
                && File.ReadAllBytes(path).SequenceEqual(exported)
                && File.ReadAllText(backup) == "changed"
                && File.Exists(journal),
            "all copies remain available on conflict"
        );
        File.WriteAllBytes(backup, original);
        GameProfiles.RecoverInterruptedMove(library);
        Check(
            !File.Exists(held) && !File.Exists(journal) && File.ReadAllBytes(backup).SequenceEqual(original),
            "retry completes after repair"
        );
    }
}
