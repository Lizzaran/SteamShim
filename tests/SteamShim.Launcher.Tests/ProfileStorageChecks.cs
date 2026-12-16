using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Profiles;

public sealed partial class LauncherTests
{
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
        var initial = GameProfiles.ForGame(game, library);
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
            () => GameProfiles.ForGame(game, library),
            "missing standalone INI never falls back"
        );
        Check(!File.Exists(standalone), "no implicit creation in game folder");
        File.WriteAllText(standalone, "[Main]\nLanguage=a\nLanguage=b\n");
        Throws<InvalidDataException>(
            () => GameProfiles.ForGame(game, library),
            "ambiguity in game INI is reported"
        );
        const string text = "; comment\r\n[Main]\r\nLanguage=game\r\nBuildId=12\r\n[Other]\r\nNote=keep\r\n";
        File.WriteAllText(standalone, text, new UTF8Encoding(true));
        var loaded = GameProfiles.ForGame(game, library);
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
        Check(
            GameProfiles.ForGame(game, library).Saved.Language == "german",
            "game INI reopens with new values"
        );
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
        var managed = GameProfiles.ForGame(game, library);
        Check(
            managed.Path == library.LibraryPath && managed.IsManaged && managed.Saved.Language == "local",
            "managed still uses the saved local profile"
        );
    }

    [TestMethod]
    public void CheckStorageSwitch()
    {
        var location = root.CreateSubdirectory("storage").FullName;
        var folder = root.CreateSubdirectory("export-game").FullName;
        var ini = Path.Combine(folder, "SteamShim.ini");
        using var library = new GameLibrary(location);
        var first = library.Insert(
            new GameRecord
            {
                Folder = folder,
                Title = "One",
                AppId = 123,
                PreferredMode = "Standalone",
                IniText = "[Main]\r\nLanguage=english\r\nBuildId=22\r\n",
                Extra = new() { ["OtherData"] = JsonSerializer.SerializeToElement("keep") },
            }
        );
        var second = library.Insert(new GameRecord { Folder = "other", Title = "Two" });
        GameRecord Current() => library.LoadGames().Single(g => g.Id == first);
        var current = Current();
        Check(!GameProfiles.UsesGameIni(current), "old preference alone does not move data");
        var editor = GameProfiles.ForGame(current, library);
        var values = editor.Saved with
        {
            AppId = "123",
            Arguments = "one two",
            WorkingFolder = folder,
            Interfaces = ["Apps", "User"],
            Overlay = true,
            Dlc = [new("42", "Name = example")],
        };
        editor.Save(editor.Path!, values with { BuildId = "21" });
        editor.Save(editor.Path!, values);
        Check(
            editor.IsManaged && !File.Exists(ini) && Current().GuiSettings.HasValue,
            "managed saves only to library"
        );
        var prior = "; preexisting file\r\n[Other]\r\nSome=Value\r\n";
        File.WriteAllText(ini, prior);
        GameProfiles.MoveSettings(library, Current(), true);
        var after = Current();
        Check(
            after.ProfileMode == "Standalone" && after.PreferredMode == null && !after.Standalone,
            "switch changes storage, not install state"
        );
        Check(
            !after.GuiSettings.HasValue && after.IniText.Length == 0,
            "export cleared managed profile and matching seed"
        );
        Check(
            after.Extra!["OtherData"].GetString() == "keep" && after.AppId == 123,
            "unrelated data preserved"
        );
        Check(
            File.ReadAllText(Directory.GetFiles(Path.Combine(location, "ProfileBackups")).Single()) == prior,
            "replaced INI backed up"
        );
        var file = GameProfiles.ForGame(after, library);
        Check(
            file.IsStandaloneIni
                && file.Saved.Dlc.SequenceEqual(values.Dlc)
                && file.Saved.Overlay
                && file.Saved.Interfaces.SequenceEqual(values.Interfaces),
            "profile values exported"
        );
        var beforeEdit = File.ReadAllBytes(library.LibraryPath);
        file.Save(ini, file.Saved with { Language = "german", BuildId = "1234" });
        Check(
            beforeEdit.SequenceEqual(File.ReadAllBytes(library.LibraryPath)),
            "standalone edits never write library"
        );
        File.AppendAllText(ini, "\r\n; keep this\r\n[Other]\r\nNote=original\r\n");
        var source = File.ReadAllBytes(ini);
        GameProfiles.MoveSettings(library, after, false);
        Check(!File.Exists(ini) && Current().ProfileMode == "Managed", "verified import removes game INI");
        Check(
            Directory
                .GetFiles(Path.Combine(location, "ProfileBackups"))
                .Any(p => File.ReadAllBytes(p).SequenceEqual(source)),
            "byte-for-byte INI backup before removal"
        );
        using (var reopened = new GameLibrary(location))
        {
            var entries = reopened.LoadGames();
            var restored = GameProfiles.ForGame(entries.Single(g => g.Id == first), reopened);
            Check(
                restored.IsManaged && restored.Saved.Language == "german" && restored.Saved.BuildId == "1234",
                "imported values persisted after restart"
            );
            Check(
                restored.Saved.Dlc.SequenceEqual(values.Dlc)
                    && restored.Saved.Arguments == values.Arguments
                    && restored.Saved.WorkingFolder == folder,
                "managed profile round trip"
            );
            Check(entries.Single(g => g.Id == second).ProfileMode == null, "other entry unchanged");
        }
        var previous = Current();
        using var competing = new GameLibrary(location);
        var external = competing.LoadGames().Single(g => g.Id == first);
        external.Title = "External changes";
        competing.Update(external);
        File.WriteAllText(ini, prior);
        Throws<IOException>(
            () => GameProfiles.MoveSettings(library, previous, true),
            "stale library blocks export"
        );
        Check(
            File.ReadAllText(ini) == prior && Current().Title == "External changes",
            "failed export restores existing INI and preserves external library edit"
        );
        GameProfiles.MoveSettings(library, Current(), true);
        var standalone = Current();
        File.WriteAllText(ini, "[Main]\nBuildId=bad\n");
        var beforeInvalid = File.ReadAllBytes(library.LibraryPath);
        Throws<InvalidDataException>(
            () => GameProfiles.MoveSettings(library, standalone, false),
            "bad INI cannot be imported"
        );
        Check(
            File.ReadAllText(ini).Contains("bad")
                && File.ReadAllBytes(library.LibraryPath).SequenceEqual(beforeInvalid),
            "failed import keeps both originals"
        );
        File.WriteAllText(ini, "[Main]\nLanguage=italian\n");
        using (
            File.Open(
                library.LibraryPath + ".lock",
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
            Throws<IOException>(
                () => GameProfiles.MoveSettings(library, standalone, false),
                "blocked JSON commit prevents deletion"
            );
        Check(File.Exists(ini) && GameProfiles.UsesGameIni(Current()), "failed commit kept active INI");
        if (OperatingSystem.IsWindows())
        {
            using (File.Open(ini, FileMode.Open, FileAccess.Read, FileShare.Read))
                Throws<IOException>(
                    () => GameProfiles.MoveSettings(library, Current(), false),
                    "locked game INI cannot be removed"
                );
            Check(
                GameProfiles.UsesGameIni(Current()) && File.ReadAllText(ini).Contains("italian"),
                "library mode rolled back after blocked deletion"
            );
        }
        File.WriteAllText(ini, "; no settings");
        Throws<InvalidDataException>(
            () => GameProfiles.MoveSettings(library, Current(), false),
            "reject empty INI"
        );
        Check(File.Exists(ini) && GameProfiles.UsesGameIni(Current()), "empty INI retained");
        var foreign = "[Other]\nLanguage=only in another section\n[Main]\nCustom=yes\n";
        File.WriteAllText(ini, foreign);
        Throws<InvalidDataException>(
            () => GameProfiles.MoveSettings(library, Current(), false),
            "reject unsupported-only INI"
        );
        Check(
            File.ReadAllText(ini) == foreign && GameProfiles.UsesGameIni(Current()),
            "unsupported-only INI retained"
        );
        File.WriteAllText(ini, "[main]\nLANGUAGE=german\n");
        GameProfiles.MoveSettings(library, Current(), false);
        var embedded = Current();
        embedded.IniText =
            "[Main]\nLanguage=old\nBuildId=98\nCustom=keep\n[Other]\nLanguage=keep\n"
            + "[Profile.Interfaces]\naPPS=true\nUnknownField=yes\n[Profile.DLC]\n99=old\nNote=keep\n";
        library.Update(embedded);
        GameProfiles.MoveSettings(library, Current(), true);
        Check(
            Profile.Open(ini).Saved.Language == "german"
                && !Current().IniText.Contains("Language=old")
                && !Current().IniText.Contains("BuildId=98"),
            "old embedded settings removed even when modified"
        );
        Check(
            Current().IniText.Contains("Custom=keep") && Current().IniText.Contains("Language=keep"),
            "unrelated embedded keys preserved"
        );
        Check(
            !Current().IniText.Contains("aPPS=true")
                && !Current().IniText.Contains("99=old")
                && Current().IniText.Contains("UnknownField=yes")
                && Current().IniText.Contains("Note=keep"),
            "only recognized interface and catalog entries migrate"
        );
        Check(!Directory.EnumerateFiles(folder, "*.pending").Any(), "no leftover staging files");
    }
}
