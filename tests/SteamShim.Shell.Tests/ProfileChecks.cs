using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Profiles;
using SteamShim.Shell.ViewModels;

public sealed partial class ShellTests
{
    [TestMethod]
    public void CheckConsoleOptionIsShowConsole()
    {
        var path = Path.Combine(root.FullName, "console.ini");
        File.WriteAllText(path, "[Loader]\nShowConsole=true\n");
        var profile = Profile.Open(path);
        Check(profile.Saved.ShowConsole, "ShowConsole is read from the loader section");
        profile.Save(path, profile.Saved with { ShowConsole = false });
        Check(
            IniFile.Load(path).Get("Loader", "ShowConsole") is null,
            "ShowConsole=false is the default and removes the key"
        );

        File.WriteAllText(path, "[Loader]\nHidden=true\n");
        var legacy = Profile.Open(path);
        Check(!legacy.Saved.ShowConsole, "legacy Hidden=true means the console is hidden");
        legacy.Save(path, legacy.Saved with { ShowConsole = true });
        var saved = IniFile.Load(path);
        Check(
            saved.Get("Loader", "Hidden") is null && saved.Get("Loader", "ShowConsole") == "true",
            "saving replaces the legacy Hidden key with ShowConsole"
        );

        var old = JsonSerializer.Deserialize("""{"Hidden":false}""", ProfileJsonContext.Default.Preferences)!;
        Check(!old.ShowConsole && old.Normalized().LegacyHidden is null, "legacy JSON Hidden is accepted");
        var json = JsonSerializer.Serialize(old.Normalized(), ProfileJsonContext.Default.Preferences);
        Check(
            !json.Contains("\"Hidden\"", StringComparison.Ordinal)
                && json.Contains("\"ShowConsole\": false", StringComparison.Ordinal),
            "saving writes ShowConsole instead of the legacy Hidden property"
        );
        Check(!new Preferences().ShowConsole, "the loader console is hidden by default");
    }

    [TestMethod]
    public void CheckClearedTextStaysEmptyAfterReopening()
    {
        var path = Path.Combine(root.FullName, "profile.ini");
        foreach (var modern in new[] { "", "[Loader]\n", "[Loader]\nArgs=current\n" })
        {
            File.WriteAllText(
                path,
                "[SteamShim]\nArgs=old\nWorkDir=old-dir\nExe=old.exe\nOther=keep\n" + modern
            );
            var profile = Profile.Open(path);
            Check(
                profile.Saved.Arguments == (modern.Contains("Args=") ? "current" : "old"),
                "section precedence"
            );
            profile.Save(path, profile.Saved with { Arguments = "", WorkingFolder = "", Executable = "" });
            Check(
                Profile.Open(path).Saved is { Arguments: "", WorkingFolder: "", Executable: "" }
                    && IniFile.Load(path).Get("SteamShim", "Other") == "keep",
                "clearing text never restores an old value or removes unrelated fields"
            );
        }
    }

    [TestMethod]
    public void CheckRepositoryStorageTemplate()
    {
        var path = Path.Combine(root.FullName, "template.ini");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "SteamShim.ini"), path);
        var original = File.ReadAllText(path);
        const string example = @";DataDirectory=%LOCALAPPDATA%\SteamShim\480";
        Check(
            original.Split('\n').Count(line => line.Trim() == example) == 1,
            "one portable storage example"
        );
        var profile = Profile.Open(path);
        var runtime = FixConfiguration.Load(path);
        Check(
            profile.Saved.DataDirectory == ""
                && !runtime.SourceIni.Section("Storage").ContainsKey("DataDirectory"),
            "the template does not force the example path"
        );
        profile.Save(path, profile.Saved with { AppId = "42" });
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Check(
            FixConfiguration.Load(path).ResolveDataDirectory() == Path.Combine(local, "SteamShim", "42"),
            "the template default follows a changed app ID"
        );
        var edited = File.ReadAllText(path);
        Check(edited.Contains(example), "editing the template preserves the example");
        File.WriteAllText(path, edited.Replace(example, example[1..]));
        var active = FixConfiguration.Load(path);
        Check(
            active.SourceIni.Get("Storage", "DataDirectory") == example.Split('=')[1]
                && active.ResolveDataDirectory() == Path.Combine(local, "SteamShim", "480")
                && new ProfileEditorViewModel(Profile.Open(path)).DataPath == active.ResolveDataDirectory(),
            "the example is in the correct section and works when enabled"
        );
    }

    [TestMethod]
    public void CheckRuntimeProfileRoundTrip()
    {
        var path = Path.Combine(root.FullName, "interop.ini");
        const string data = @"%LOCALAPPDATA%\SteamShim\42";
        File.WriteAllText(
            path,
            "[Main]\nRealAppId=42\n[Storage]\nDataDirectory="
                + data
                + "\n[Misc]\nOverlay=off\n[Interfaces]\nStorage=on\n[Other]\nRetain=yes"
        );
        var profile = Profile.Open(path);
        Check(
            profile.Saved.DataDirectory == data
                && profile.Saved.AppId == "42"
                && !profile.Saved.Overlay
                && profile.Saved.Interfaces.Contains("Storage"),
            "read legacy flags and storage token"
        );
        profile.Save(path, profile.Saved with { Language = "german", BuildId = "2147483647" });
        var runtime = FixConfiguration.Load(path);
        var directory = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify
        );
        var model = new ProfileEditorViewModel(profile) { InstallDir = Path.Combine(root.FullName, "other") };
        Check(model.DataPath == runtime.ResolveDataDirectory(), "Explorer expands the storage token");
        model.DataDirectory = "local";
        Check(model.DataPath == Path.Combine(root.FullName, "local"), "relative data starts at the INI");
        model.DataDirectory = "";
        Check(model.DataPath == runtime.ResolveDataDirectory(), "Explorer uses the implicit default");
        model.AppId = "007";
        Check(model.DefaultDataDirectory == @"%LOCALAPPDATA%\SteamShim\7", "default follows app ID changes");
        model.AppId = "";
        Check(model.DataPath == "", "no guessed storage target for missing ID");
        profile.AttachGame("Managed", Path.Combine(root.FullName, "game"), _ => { });
        model.DataDirectory = "local";
        Check(
            model.DataPath == Path.Combine(root.FullName, "game", "local"),
            "managed data uses the game directory"
        );
        Check(
            runtime.RealAppId == 42
                && runtime.BuildId == int.MaxValue
                && runtime.Language == "german"
                && runtime.ResolveDataDirectory() == Path.Combine(directory, "SteamShim", "42")
                && runtime.SourceIni.Get("Other", "Retain") == "yes"
                && !runtime.Overlay
                && runtime.Enabled("Storage"),
            "runtime reads the edited INI with the per-user path and unrelated settings intact"
        );
    }

    [TestMethod]
    public void CheckRemovedTicketSwitchAndNewDefaults()
    {
        var defaults = new Preferences();
        Check(
            defaults.Overlay
                && !defaults.HideModule
                && defaults.Interfaces.SequenceEqual(Profile.InterfaceNames),
            "new profiles default to overlay, all interfaces and no cloaking"
        );

        var path = Path.Combine(root.FullName, "legacy-defaults.ini");
        File.WriteAllText(
            path,
            "[Main]\nRealAppId=42\n[Misc]\nPhotonIntegration=false\n[Other]\nRetain=yes\n"
        );
        var profile = Profile.Open(path);
        var runtime = FixConfiguration.Load(path);
        Check(
            profile.Saved.Overlay
                && !profile.Saved.HideModule
                && profile.Saved.Interfaces.SequenceEqual(Profile.InterfaceNames)
                && runtime.Overlay
                && !runtime.HideModule
                && Profile.InterfaceNames.All(runtime.Enabled),
            "missing keys match the new defaults in editor and runtime"
        );
        profile.Save(path, profile.Saved);
        var saved = IniFile.Load(path);
        Check(
            saved.Get("Misc", "PhotonIntegration") is null
                && saved.Get("Misc", "Overlay") is null
                && saved.Get("Misc", "HideModule") is null
                && saved.Get("Other", "Retain") == "yes",
            "saving removes the retired ticket switch and leaves defaults implicit"
        );
        profile.Save(path, profile.Saved with { Overlay = false, HideModule = true });
        var flagged = IniFile.Load(path);
        var flaggedProfile = Profile.Open(path);
        var flaggedRuntime = FixConfiguration.Load(path);
        Check(
            flagged.Get("Misc", "Overlay") == "false"
                && flagged.Get("Misc", "HideModule") == "true"
                && !flaggedProfile.Saved.Overlay
                && flaggedProfile.Saved.HideModule
                && !flaggedRuntime.Overlay
                && flaggedRuntime.HideModule,
            "explicit non-default switches round-trip in editor and runtime"
        );

        var jsonPath = Path.Combine(root.FullName, "legacy-photon.json");
        File.WriteAllText(
            jsonPath,
            """{"Language":"german","PhotonIntegration":true,"Interfaces":["Apps"]}"""
        );
        var legacy = Profile.Open(jsonPath);
        Check(
            legacy.Saved.Language == "german" && legacy.Saved.Interfaces.SequenceEqual(["Apps"]),
            "legacy JSON profile with the retired ticket switch stays readable"
        );
        legacy.Save(jsonPath, legacy.Saved);
        Check(
            !File.ReadAllText(jsonPath).Contains("PhotonIntegration", StringComparison.Ordinal),
            "saving JSON drops the retired ticket switch"
        );
    }

    [TestMethod]
    public void CheckStorageFallbackAndReset()
    {
        var path = Path.Combine(root.FullName, "storage.ini");
        const string legacy = "[Main]\nRealAppId=42\n[Reconstruction]\nDataDirectory=old\nOther=keep\n";
        foreach (var value in new[] { "", "new" })
        {
            File.WriteAllText(path, legacy + "[Storage]\nDataDirectory=" + value);
            var profile = Profile.Open(path);
            Check(profile.Saved.DataDirectory == (value.Length == 0 ? "old" : value), "storage fallback");
            profile.Save(path, profile.Saved with { DataDirectory = "" });
            var after = FixConfiguration.Load(path);
            Check(
                Profile.Open(path).Saved.DataDirectory == ""
                    && after.SourceIni.Get("Reconstruction", "Other") == "keep"
                    && after.ResolveDataDirectory()
                        == Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "SteamShim",
                            "42"
                        ),
                "clearing an override never reactivates an older directory"
            );
        }
    }

    [TestMethod]
    public void CheckImplicitLoaderTimings()
    {
        var path = Path.Combine(root.FullName, "timings.ini");
        File.WriteAllText(path, "[Main]\nRealAppId=42\n[Loader]\nExe=Game.exe\n");
        var profile = Profile.Open(path);
        Check(
            profile.Saved.PollMs == "" && profile.Saved.Linger == "",
            "missing timing keys stay implicit for the loader defaults"
        );
        var model = new ProfileEditorViewModel(profile);
        Check(
            model.PollError == null
                && model.LingerError == null
                && !model.InjectionDirty
                && model.PollMs == ""
                && model.Linger == "",
            "blank timing fields are valid and rest on the defaults"
        );
        model.PollMs = "40";
        model.Linger = "3";
        Check(model.InjectionDirty, "custom timings mark the injection tab as edited");
        model.ResetCommand.Execute(nameof(model.PollMs));
        model.ResetCommand.Execute(nameof(model.Linger));
        Check(
            model.PollMs == "" && model.Linger == "" && !model.InjectionDirty,
            "reset returns to the implicit defaults"
        );

        profile.Save(path, profile.Saved with { PollMs = "25", Linger = "5" });
        Check(
            !File.ReadAllText(path).Contains("PollMs")
                && !File.ReadAllText(path).Contains("Linger")
                && Profile.Open(path).Saved is { PollMs: "", Linger: "" },
            "entering the defaults does not write explicit overrides"
        );
        profile.Save(path, profile.Saved with { PollMs = "40", Linger = "0" });
        Check(
            Profile.Open(path).Saved is { PollMs: "40", Linger: "0" },
            "custom timings are written and reopened"
        );
        var custom = Profile.Open(path);
        custom.Save(path, custom.Saved with { PollMs = "", Linger = "" });
        Check(
            !File.ReadAllText(path).Contains("PollMs")
                && !File.ReadAllText(path).Contains("Linger")
                && Profile.Open(path).Saved is { PollMs: "", Linger: "" },
            "clearing the fields removes the overrides"
        );

        File.WriteAllText(path, "[SteamShim]\nExe=Game.exe\nPollMs=25\nLinger=6\nOther=keep\n");
        var legacy = Profile.Open(path);
        Check(
            legacy.Saved.PollMs == "" && legacy.Saved.Linger == "6",
            "legacy defaults become implicit while a custom linger stays"
        );
        legacy.Save(path, legacy.Saved with { Linger = "" });
        var legacyText = File.ReadAllText(path);
        Check(
            !legacyText.Contains("PollMs")
                && !legacyText.Contains("Linger")
                && legacyText.Contains("Other=keep"),
            "clearing removes timing overrides from the legacy loader section"
        );

        var jsonPath = Path.Combine(root.FullName, "timings.json");
        File.WriteAllText(jsonPath, """{"PollMs":"25","Linger":"5"}""");
        Check(
            Profile.Open(jsonPath).Saved is { PollMs: "", Linger: "" },
            "stored default timings from an older profile stay implicit"
        );
    }

    [TestMethod]
    public void CheckSharedNumericGrammar()
    {
        var path = Path.Combine(root.FullName, "numbers.ini");
        foreach (var value in new[] { "-1", "+1", " 1", "1 ", "1\0", "2147483648", "" })
        {
            File.WriteAllText(path, $"[Main]\nRealAppId=42\nBuildId=\"{value}\"\n");
            Throws<InvalidDataException>(() => Profile.Open(path), "invalid build ID in editor");
            Throws<FormatException>(() => FixConfiguration.Load(path), "invalid build ID in Core");
        }
        foreach (var value in new[] { "0", "-1", "+1", " 1", "1 ", "42\0", "4294967296" })
        {
            File.WriteAllText(path, $"[Main]\nRealAppId=\"{value}\"\n");
            Throws<InvalidDataException>(() => Profile.Open(path), "invalid ID in editor");
            Throws<FormatException>(() => FixConfiguration.Load(path), "invalid ID in Core");
        }
        File.WriteAllText(path, "[Main]\nRealAppId=0042\nBuildId=0001");
        Check(
            Profile.Open(path).Saved.AppId == "0042" && FixConfiguration.Load(path).BuildId == 1,
            "leading zeroes stay valid"
        );
        Throws<InvalidDataException>(
            () => new Preferences { BuildId = "1\0" }.Validate(),
            "reject a hidden NUL in JSON numbers"
        );
        Throws<InvalidDataException>(
            () => new Preferences { AppId = "1\0" }.Validate(),
            "reject a hidden NUL in JSON IDs"
        );
    }

    [TestMethod]
    public void CheckDesktopProfile()
    {
        new Preferences { BuildId = "2147483647" }.Validate();
        Throws<InvalidDataException>(
            () => new Preferences { BuildId = "2147483648" }.Validate(),
            "build ID exceeds runtime Int32"
        );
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
        var first = Profile.Open(source);
        var second = Profile.Open(source);
        var firstWon = await FirstWriterWonAsync(
            () => first.Save(target, values with { Language = "one" }, requireNew: true),
            () => second.Save(target, values with { Language = "two" }, requireNew: true)
        );
        var winner = firstWon ? "one" : "two";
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
}
