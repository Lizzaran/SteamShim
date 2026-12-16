using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Profiles;
using SteamShim.Shell.ViewModels;

public sealed partial class ShellTests
{
    [TestMethod]
    public async Task CheckEditor()
    {
        var file = Path.Combine(root.FullName, "editor.ini");
        const string contents = "[Main]\nLanguage=english\n";
        File.WriteAllText(file, contents);
        var dialogs = new FakeDialogs { OpenPath = file };
        var first = new ProfileEditorViewModel();
        first.AttachDialogs(dialogs);
        await first.OpenAsync();
        var second = new ProfileEditorViewModel(Profile.Open(file));
        var ambiguous = Path.Combine(root.FullName, "ambiguous.ini");
        File.WriteAllText(ambiguous, "[Main]\nLanguage=A\nLANGUAGE=B");
        dialogs.OpenPath = ambiguous;
        await first.OpenAsync();
        Check(dialogs.Error == "Open failed" && first.FilePath == file, "failed open keeps earlier document");

        first.BuildId = "invalid";
        Check(first.BuildError != null && !await first.SaveAsync(false), "validation rejects disk save");
        Check(first.IsDirty && File.ReadAllText(file) == contents, "failed edits retained, file unchanged");
        first.BuildId = "42";
        Check(await first.SaveAsync(false), "valid correction saved");
        Check(!first.IsDirty && Profile.Open(file).Saved.BuildId == "42", "confirmed save resets dirty flag");
        Check(second.BuildId != "42" && !second.IsDirty, "open windows have independent drafts");
        first.Language = "unsaved";
        File.WriteAllText(file, "newer editor data");
        Check(!await first.SaveAsync(false) && first.IsDirty, "stale editor save is refused");
        Check(File.ReadAllText(file) == "newer editor data", "editor preserves external changes");

        var invalidTarget = root.CreateSubdirectory("destination.ini").FullName;
        second.AttachDialogs(new FakeDialogs { SavePath = invalidTarget });
        second.Language = "changed";
        Check(
            !await second.SaveAsync(true) && second.IsDirty && second.FilePath == file,
            "I/O errors preserve the original document and draft"
        );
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
        var editor = new ProfileEditorViewModel();
        var dialogs = new FakeDialogs { OpenPath = file };
        editor.AttachDialogs(dialogs);
        await editor.OpenAsync();
        Check(dialogs.Prompts == 0 && editor.Language == "original", "clean document does not ask");
        editor.Language = "draft";
        dialogs.OpenPath = next;
        await editor.OpenAsync();
        Check(
            dialogs.Prompts == 1 && editor.IsDirty && editor.Language == "draft" && editor.FilePath == file,
            "cancel keeps draft"
        );
        dialogs.OpenPath = null;
        await editor.OpenAsync();
        Check(dialogs.Prompts == 1 && editor.IsDirty, "cancelling picker does not prompt");
        dialogs.OpenPath = next;
        dialogs.Choice = UnsavedChoice.Save;
        editor.BuildId = "invalid";
        await editor.OpenAsync();
        Check(
            editor.IsDirty && editor.FilePath == file && dialogs.Error == "Save failed",
            "invalid draft blocks switching"
        );
        editor.BuildId = "12";
        await editor.OpenAsync();
        Check(
            !editor.IsDirty && editor.Language == "next" && Profile.Open(file).Saved.Language == "draft",
            "save commits before switching"
        );
        editor.Language = "unsaved";
        dialogs.Choice = UnsavedChoice.Discard;
        dialogs.OpenPath = file + ".missing.ini";
        await editor.OpenAsync();
        Check(
            dialogs.Error == "Open failed" && editor.IsDirty && editor.Language == "unsaved",
            "failed open after discard preserves the draft"
        );
        dialogs.OpenPath = file;
        await editor.OpenAsync();
        Check(
            !editor.IsDirty && editor.Language == "draft" && Profile.Open(next).Saved.Language == "next",
            "discard never touches previous file"
        );

        var untitled = new ProfileEditorViewModel { Language = "draft" };
        Check(!await untitled.CanLeaveAsync(), "no dialog cannot decide to discard");
        untitled.AttachDialogs(dialogs);
        dialogs.Choice = UnsavedChoice.Save;
        Check(
            untitled.SaveCommand.CanExecute(null) && !await untitled.CanLeaveAsync() && untitled.IsDirty,
            "cancelled save as blocks close"
        );
        dialogs.SavePath = Path.Combine(root.FullName, "saved.gui.json");
        Check(
            await untitled.CanLeaveAsync()
                && !untitled.IsDirty
                && Profile.Open(dialogs.SavePath).Saved.Language == "draft",
            "successful save as permits closing"
        );
    }

    [TestMethod]
    public async Task CheckEditorValues()
    {
        var file = Path.Combine(root.FullName, "editor-values.ini");
        const string original =
            "[Main]\nLanguage=english\n[Profile.Game]\nAppId=42\n[Profile.DLC]\n7=First\n8=Second\n[Extra]\nKeep=value\n";
        File.WriteAllText(file, original);
        var editor = new ProfileEditorViewModel(Profile.Open(file));
        var picker = new FakeDialogs { DirectoryPath = root.FullName };
        editor.AttachDialogs(picker);
        var changes = new HashSet<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        editor.Language = "german";
        editor.BuildId = "4";
        Check(
            changes.Contains(nameof(editor.Language))
                && changes.Contains(nameof(editor.BuildId))
                && changes.Contains(nameof(editor.IsDirty)),
            "bound properties notify the window"
        );
        Check(
            editor.GeneralDirty && editor.IsDirty && editor.WindowTitle.EndsWith(" *"),
            "dirty title and tab marker"
        );

        editor.Dlcs[1].Name = "";
        Check(await editor.SaveAsync(false), "empty add-on name can be saved");
        var saved = Profile.Open(file).Saved;
        Check(saved.Dlc.Length == 2 && saved.Dlc[1] == new AddOn("8", ""), "empty name keeps the row");
        Check(
            saved.AppId == "42" && saved.Language == "german" && saved.BuildId == "4",
            "profile fields round trip"
        );
        Check(IniFile.Load(file).Get("Extra", "Keep") == "value", "unknown sections survive an editor save");
        var before = File.ReadAllBytes(file);
        editor.Dlcs[1].Id = "07";
        Check(!await editor.SaveAsync(false), "normalized duplicate ID rejected");
        editor.Dlcs[1].Id = "";
        editor.Dlcs[1].Name = "Name";
        Check(!await editor.SaveAsync(false), "named row without an ID rejected");
        Check(
            before.SequenceEqual(File.ReadAllBytes(file)),
            "invalid edits leave the saved document untouched"
        );
        editor.Load(Profile.Open(file));
        Check(!editor.IsDirty && !editor.DlcDirty, "reload clears changed markers");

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
}
