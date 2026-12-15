using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

public sealed partial class DataChecks
{
    [TestMethod]
    public void CheckProfileEncoding()
    {
        var file = Path.Combine(root.FullName, "encoding.gui.json");
        const string text = """{"Language":"Grüße 世界"}""";
        foreach (
            var encoding in new Encoding[]
            {
                new UTF8Encoding(false),
                Encoding.UTF8,
                Encoding.Unicode,
                Encoding.BigEndianUnicode,
                Encoding.UTF32,
                new UTF32Encoding(true, true),
            }
        )
        {
            File.WriteAllText(file, text, encoding);
            Check(Profile.Open(file).Saved.Language == "Grüße 世界", "valid profile " + encoding.WebName);
            var bytes = File.ReadAllBytes(file);
            int offset = encoding.GetPreamble().Length + encoding.GetByteCount("{\"Language\":\"");
            // Corrupt one character within the string while keeping the JSON delimiters intact.
            byte[] invalid = encoding.CodePage switch
            {
                1200 => [0x00, 0xdc],
                1201 => [0xdc, 0x00],
                12000 or 12001 => [0xff, 0xff, 0xff, 0xff],
                _ => [0xff],
            };
            invalid.CopyTo(bytes, offset);
            File.WriteAllBytes(file, bytes);
            Throws<InvalidDataException>(() => Profile.Open(file), "invalid profile " + encoding.WebName);
            Check(File.ReadAllBytes(file).SequenceEqual(bytes), "preserve malformed text for repair");
        }
    }

    [TestMethod]
    public void CheckOrderedCatalog()
    {
        var path = Path.Combine(root.FullName, "ordered.ini");
        const string prefix = "; first\r\n[Profile.DLC]\n";
        const string middle = "; keep\r\n[Other]\n11=untouched\r\n[profile.dlc]\n";
        const string suffix = "; end\n[Last]\r\nKeep = yes";
        const string original = prefix + "11=one\r\n" + middle + "22 =two\n" + suffix;
        File.WriteAllText(path, original, Encoding.Unicode);
        var editor = Profile.Open(path);
        AddOn[] ordered = [new("22", "two"), new("33", ""), new("11", "quoted \"x\" = value")];
        editor.Save(path, editor.Saved with { Dlc = ordered });
        var text = File.ReadAllText(path);
        Check(
            File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.Unicode.Preamble),
            "catalog retains UTF-16 BOM"
        );
        Check(
            text.StartsWith(prefix + "22 =two\r\n" + middle) && text.EndsWith(suffix),
            "reorder preserves comments, spelling, other sections and line endings"
        );
        Check(
            Profile.Open(path).Saved.Dlc.SequenceEqual(ordered),
            "reopen preserves replaced list order and names"
        );
        editor.Save(path, editor.Saved with { BuildId = "17" });
        Check(File.ReadAllText(path).StartsWith(text), "independent edit leaves catalog intact");
        var before = File.ReadAllBytes(path);
        Throws<InvalidDataException>(
            () => editor.Save(path, editor.Saved with { Dlc = [new("4", "bad\nline")] }),
            "invalid multiline title rejected"
        );
        Check(File.ReadAllBytes(path).SequenceEqual(before), "invalid change leaves original bytes intact");
        editor.Saved.Dlc[0] = new("22", "Updated");
        editor.Save(path, editor.Saved);
        Check(
            Profile.Open(path).Saved.Dlc[0].Name == "Updated",
            "reused arrays are compared to the last saved contents"
        );

        var source = IniFile.Parse(original);
        var copy = source.Copy();
        copy.Set("Other", "11", "edited");
        copy.ReplaceSectionValues("Profile.DLC", [KeyValuePair.Create("11", "changed")]);
        Check(
            source.ToString() == original && copy.Section("Profile.DLC").Single().Value == "changed",
            "editing a copy leaves original lines unchanged"
        );

        var many = Enumerable
            .Range(1, 2500)
            .Reverse()
            .Select(i => new AddOn(i.ToString(), $"Entry {i}"))
            .ToArray();
        editor.Save(path, editor.Saved with { Dlc = many });
        Check(Profile.Open(path).Saved.Dlc.SequenceEqual(many), "large replacement retains requested order");
        editor.Save(path, editor.Saved with { Dlc = [] });
        Check(
            Profile.Open(path).Saved.Dlc.Length == 0 && File.ReadAllText(path).Contains(middle + suffix),
            "clearing a large list retains adjacent sections"
        );
    }

    [TestMethod]
    public async Task CheckParallelProfileSaves()
    {
        var file = Path.Combine(root.FullName, "concurrent.gui.json");
        new Profile().Save(file, new Preferences { Arguments = new string('x', 64000) });
        var first = Profile.Open(file);
        var second = Profile.Open(file);
        using var start = new Barrier(2);
        bool TrySave(Profile editor, string name)
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Concurrent writers did not start.");
            try
            {
                editor.Save(file, editor.Saved with { Language = name });
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        var results = await Task.WhenAll(
            Task.Run(() => TrySave(first, "one")),
            Task.Run(() => TrySave(second, "two"))
        );
        Check(results[0] != results[1], "exactly one JSON profile save succeeds");
        Check(Profile.Open(file).Saved.Language == (results[0] ? "one" : "two"), "winning JSON edit on disk");
        var stale = results[0] ? second : first;
        var alias = Path.Combine(root.FullName, ".", Path.GetFileName(file));
        Throws<IOException>(
            () => stale.Save(alias, stale.Saved),
            "alternate spelling cannot bypass stale edit check"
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
        Check(!Profile.UsesGameIni(current), "old preference alone does not move data");
        var editor = Profile.ForGame(current, library);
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
        Profile.MoveSettings(library, Current(), true);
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
        var file = Profile.ForGame(after, library);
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
        Profile.MoveSettings(library, after, false);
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
            var restored = Profile.ForGame(entries.Single(g => g.Id == first), reopened);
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
            () => Profile.MoveSettings(library, previous, true),
            "stale library blocks export"
        );
        Check(
            File.ReadAllText(ini) == prior && Current().Title == "External changes",
            "failed export restores existing INI and preserves external library edit"
        );
        Profile.MoveSettings(library, Current(), true);
        var standalone = Current();
        File.WriteAllText(ini, "[Main]\nBuildId=bad\n");
        var beforeInvalid = File.ReadAllBytes(library.LibraryPath);
        Throws<InvalidDataException>(
            () => Profile.MoveSettings(library, standalone, false),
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
                () => Profile.MoveSettings(library, standalone, false),
                "blocked JSON commit prevents deletion"
            );
        Check(File.Exists(ini) && Profile.UsesGameIni(Current()), "failed commit kept active INI");
        if (OperatingSystem.IsWindows())
        {
            using (File.Open(ini, FileMode.Open, FileAccess.Read, FileShare.Read))
                Throws<IOException>(
                    () => Profile.MoveSettings(library, Current(), false),
                    "locked game INI cannot be removed"
                );
            Check(
                Profile.UsesGameIni(Current()) && File.ReadAllText(ini).Contains("italian"),
                "library mode rolled back after blocked deletion"
            );
        }
        File.WriteAllText(ini, "; no settings");
        Throws<InvalidDataException>(
            () => Profile.MoveSettings(library, Current(), false),
            "reject empty INI"
        );
        Check(File.Exists(ini) && Profile.UsesGameIni(Current()), "empty INI retained");
        var foreign = "[Other]\nLanguage=only in another section\n[Main]\nCustom=yes\n";
        File.WriteAllText(ini, foreign);
        Throws<InvalidDataException>(
            () => Profile.MoveSettings(library, Current(), false),
            "reject unsupported-only INI"
        );
        Check(
            File.ReadAllText(ini) == foreign && Profile.UsesGameIni(Current()),
            "unsupported-only INI retained"
        );
        File.WriteAllText(ini, "[main]\nLANGUAGE=german\n");
        Profile.MoveSettings(library, Current(), false);
        var embedded = Current();
        embedded.IniText =
            "[Main]\nLanguage=old\nBuildId=98\nCustom=keep\n[Other]\nLanguage=keep\n"
            + "[Profile.Interfaces]\naPPS=true\nUnknownField=yes\n[Profile.DLC]\n99=old\nNote=keep\n";
        library.Update(embedded);
        Profile.MoveSettings(library, Current(), true);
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
