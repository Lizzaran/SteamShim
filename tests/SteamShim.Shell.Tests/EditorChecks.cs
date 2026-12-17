using System.Text;
using Avalonia;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Profiles;
using SteamShim.Shell.ViewModels;

public sealed partial class ShellTests
{
    [TestMethod]
    public void CheckWindowLimitsAcrossDisplays()
    {
        var limits = new WindowLimits(new Size(880, 600), new Size(1280, 960));
        var small = limits.ForWorkArea(new PixelSize(1200, 810), 1.5);
        Check(
            small.Minimum == new Size(800, 540) && small.Maximum == small.Minimum,
            "a scaled display can be smaller than both minimum dimensions"
        );
        var wide = limits.ForWorkArea(new PixelSize(1920, 1000), 1.25);
        Check(
            wide.Minimum == limits.Minimum && wide.Maximum == new Size(1280, 800),
            "only the height is constrained by a short work area"
        );
        Check(
            limits.ForWorkArea(new PixelSize(2560, 1400), 1) == limits,
            "the original size limits still apply when moving to a larger monitor"
        );
    }

    [TestMethod]
    public async Task CheckDraftDialogScope()
    {
        var editor = new ProfileEditorViewModel { Language = "first" };
        var host = new FakeDialogs();
        editor.AttachDialogs(host);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = editor.ReadDraftDialogAsync(() => pending.Task, false, "Confirm failed");
        editor.Language = "other";
        pending.SetResult(true);
        Check(!await answer && editor.Language == "other", "an edit invalidates a delayed confirmation");

        var oldHost = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selection = editor.ReadDraftDialogAsync(() => oldHost.Task, null, "Search failed");
        editor.AttachDialogs(new FakeDialogs());
        oldHost.SetException(new IOException("old window closed"));
        Check(
            await selection == null && host.Error == null,
            "a closed owner cannot report an obsolete error"
        );
        Check(
            await editor.ReadDraftDialogAsync(() => Task.FromResult(true), false, "Confirm failed"),
            "current answers apply normally"
        );
    }

    [TestMethod]
    public async Task CheckAsyncCommandRecovery()
    {
        var completions = new Queue<Task>([
            Task.FromException(new IOException("dialog")),
            Task.FromCanceled(new CancellationToken(true)),
            Task.CompletedTask,
        ]);
        var command = RelayCommand.Async(_ => completions.Dequeue());
        var states = new List<bool>();
        command.CanExecuteChanged += (_, _) => states.Add(command.CanExecute(null));
        await Assert.ThrowsExactlyAsync<IOException>(() => command.ExecuteAsync("test"));
        await Assert.ThrowsAsync<OperationCanceledException>(() => command.ExecuteAsync("test"));
        await command.ExecuteAsync("test");
        Check(
            command.CanExecute(null) && states.SequenceEqual([false, true, false, true, false, true]),
            "the command is reenabled after failure, cancellation and success"
        );
    }

    [TestMethod]
    public void CheckPendingSaveCommand()
    {
        var pending = new TaskCompletionSource<string?>();
        int prompts = 0;
        var editor = new ProfileEditorViewModel { Language = "draft" };
        editor.AttachDialogs(
            new FakeDialogs
            {
                SavePicker = () =>
                {
                    prompts++;
                    return pending.Task;
                },
            }
        );
        var command = editor.SaveCommand;
        command.Execute(null);
        var busy = !command.CanExecute(null) && !editor.SaveAsCommand.CanExecute(null);
        command.Execute(null);
        editor.SaveAsCommand.Execute(null);
        pending.SetResult(null);
        Check(busy && prompts == 1, "an outstanding command cannot open a second save picker");
        Check(command.CanExecute(null) && editor.IsDirty, "canceling reenables the save command");
    }

    [TestMethod]
    public async Task CheckOverlappingDocumentDialogs()
    {
        var pick = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = Path.Combine(root.FullName, "unexpected.ini");
        var host = new FakeDialogs { OpenPicker = () => pick.Task, SavePath = path };
        var editor = new ProfileEditorViewModel { Language = "draft" };
        editor.AttachDialogs(host);
        var opening = editor.OpenAsync();
        var blocked = !editor.SaveCommand.CanExecute(null) && !editor.SaveAsCommand.CanExecute(null);
        var save = await editor.SaveAsync(true);
        var leave = await editor.CanLeaveAsync();
        pick.SetResult(null);
        await opening;
        Check(
            blocked && !save && !leave && host.Prompts == 0 && !File.Exists(path),
            "an open dialog excludes competing saves and close prompts"
        );
        Check(editor.IsDirty && editor.SaveCommand.CanExecute(null), "cancel releases the original draft");

        var decision = new TaskCompletionSource<UnsavedChoice>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        host.UnsavedPrompt = () => decision.Task;
        var first = editor.CanLeaveAsync();
        var second = editor.CanLeaveAsync();
        decision.SetResult(UnsavedChoice.Save);
        Check(await first && !await second && host.Prompts == 1, "one close decision can save exactly once");
        Check(!editor.IsDirty && Profile.Open(path).Saved.Language == "draft", "the approved save completed");
    }

    [TestMethod]
    public async Task CheckLateOpenError()
    {
        var pick = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeDialogs { OpenPicker = () => pick.Task };
        var editor = new ProfileEditorViewModel();
        editor.AttachDialogs(host);
        var opening = editor.OpenAsync();
        editor.Load(new Profile());
        pick.SetException(new IOException("old selection"));
        await opening;
        Check(
            host.Error == null && editor.OpenCommand.CanExecute(null),
            "a stale picker failure cannot report an error on the replacement document"
        );
    }

    [TestMethod]
    public async Task CheckFilePickerOwnerChange()
    {
        var path = Path.Combine(root.FullName, "old-window.ini");
        var selection = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new ProfileEditorViewModel { Language = "draft" };
        editor.AttachDialogs(new FakeDialogs { SavePicker = () => selection.Task });
        var pending = editor.SaveAsync(true);
        var second = editor.SaveAsync(false);
        var closing = editor.CanLeaveAsync();
        var replacement = new FakeDialogs { SavePath = path };
        editor.AttachDialogs(replacement);
        selection.SetResult(path);
        Check(
            !await pending && !await second && !await closing && !File.Exists(path) && editor.IsDirty,
            "a stale save cannot write, prompt twice or release the unsaved draft"
        );
        Check(await editor.SaveAsync(true) && File.Exists(path), "the new owner can save normally");

        var open = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        replacement.OpenPicker = () => open.Task;
        var reading = editor.OpenAsync();
        var current = new FakeDialogs();
        editor.AttachDialogs(current);
        open.SetException(new IOException("old window"));
        await reading;
        Check(
            current.Error == null && replacement.Error == null,
            "an old picker cannot report to another window"
        );

        var folder = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        current.DirectoryPicker = () => folder.Task;
        var browse = editor.BrowseDataDirCommand.ExecuteAsync();
        editor.DetachDialogs(current);
        folder.SetResult(root.FullName);
        await browse;
        Check(
            editor.DataDirectory == "" && !editor.IsDirty,
            "the picker loses authority when its window closes"
        );
    }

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
    public async Task CheckSavePickerDocumentSwitch()
    {
        var path = Path.Combine(root.FullName, "copy.ini");
        var selected = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogs = new FakeDialogs { SavePicker = () => selected.Task };
        var editor = new ProfileEditorViewModel { Language = "french" };
        editor.AttachDialogs(dialogs);
        var pending = editor.SaveAsync(true);
        var next = new Profile();
        editor.Load(next);
        editor.Language = "german";
        selected.SetResult(path);
        Check(
            !await pending
                && !File.Exists(path)
                && editor.FilePath == ""
                && editor.IsDirty
                && editor.Language == "german",
            "a pending picker cannot save the next profile"
        );
    }

    [TestMethod]
    public async Task CheckSavePickerPathChange()
    {
        var path = Path.Combine(root.FullName, "edited.ini");
        var selected = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new ProfileEditorViewModel { Language = "german" };
        editor.AttachDialogs(new FakeDialogs { SavePicker = () => selected.Task });
        var pending = editor.SaveAsync(true);
        editor.DataDirectory = "invalid?folder";
        selected.SetResult(path);
        Check(
            !await pending && !File.Exists(path) && editor.IsDirty && editor.DataError != null,
            "a path changed during the picker must pass the same validation"
        );
    }

    [TestMethod]
    public async Task CheckStaleOpenPicker()
    {
        var path = Path.Combine(root.FullName, "old-selection.ini");
        File.WriteAllText(path, "[Main]\nLanguage=older");
        var selected = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogs = new FakeDialogs { OpenPicker = () => selected.Task, Choice = UnsavedChoice.Discard };
        var editor = new ProfileEditorViewModel();
        editor.AttachDialogs(dialogs);
        var pending = editor.OpenAsync();
        editor.Load(new Profile());
        editor.Language = "current";
        selected.SetResult(path);
        await pending;
        Check(
            editor.IsDirty && editor.Language == "current" && dialogs.Prompts == 0,
            "a stale open picker cannot prompt for or replace the current profile"
        );
    }

    [TestMethod]
    public async Task CheckStaleUnsavedChoice()
    {
        var file = Path.Combine(root.FullName, "choice.ini");
        File.WriteAllText(file, "[Main]\nLanguage=original");
        foreach (var answer in new[] { UnsavedChoice.Discard, UnsavedChoice.Save })
        {
            var pending = new TaskCompletionSource<UnsavedChoice>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var editor = new ProfileEditorViewModel(Profile.Open(file)) { Language = "old" };
            editor.AttachDialogs(new FakeDialogs { UnsavedPrompt = () => pending.Task });
            var leave = editor.CanLeaveAsync();
            editor.Language = "newer";
            pending.SetResult(answer);
            Check(
                !await leave
                    && editor.IsDirty
                    && editor.Language == "newer"
                    && Profile.Open(file).Saved.Language == "original",
                "a decision on an earlier draft cannot authorize leaving a newer draft"
            );
        }
    }

    [TestMethod]
    public async Task CheckFolderSelectionAfterUndo()
    {
        var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeDialogs { DirectoryPicker = () => response.Task };
        var editor = new ProfileEditorViewModel();
        editor.AttachDialogs(host);
        var selection = editor.BrowseDataDirCommand.ExecuteAsync();
        editor.DataDirectory = "edited";
        editor.DataDirectory = "";
        response.SetResult(root.FullName);
        await selection;
        Check(
            editor.DataDirectory == "" && !editor.IsDirty,
            "a dialog cannot overwrite an explicitly restored field"
        );
        host.DirectoryPicker = () => Task.FromResult<string?>(root.FullName);
        await editor.BrowseDataDirCommand.ExecuteAsync();
        Check(editor.DataDirectory == root.FullName, "a new selection still applies");
    }

    [TestMethod]
    public async Task CheckSupersededFolderError()
    {
        var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeDialogs { DirectoryPicker = () => response.Task };
        var editor = new ProfileEditorViewModel();
        editor.AttachDialogs(host);
        var selection = editor.BrowseInstallDirCommand.ExecuteAsync();
        editor.InstallDir = root.FullName;
        response.SetException(new IOException("old dialog"));
        await selection;
        Check(
            host.Error == null && editor.InstallDir == root.FullName,
            "ignore a delayed folder error when the field was already edited"
        );
        host.DirectoryPicker = () => Task.FromException<string?>(new IOException("new dialog"));
        await editor.BrowseInstallDirCommand.ExecuteAsync();
        Check(host.Error == "Selection failed", "still report a current error");
    }

    [TestMethod]
    public void CheckStaleFolderSelection()
    {
        var editor = new ProfileEditorViewModel();
        editor.AttachDialogs(
            new FakeDialogs
            {
                DirectoryPicker = () =>
                {
                    editor.Load(new Profile());
                    return Task.FromResult<string?>(root.FullName);
                },
            }
        );
        editor.BrowseDataDirCommand.Execute(null);
        Check(!editor.IsDirty && editor.DataDirectory == "", "a selection from another document is ignored");
    }

    [TestMethod]
    public void CheckFolderSelectionAfterTyping()
    {
        var editor = new ProfileEditorViewModel();
        var typedPath = Path.Combine(root.FullName, "typed");
        var dialogs = new FakeDialogs
        {
            DirectoryPicker = () =>
            {
                editor.DataDirectory = typedPath;
                return Task.FromResult<string?>(root.FullName);
            },
        };
        editor.AttachDialogs(dialogs);
        editor.BrowseDataDirCommand.Execute(null);
        Check(
            editor.IsDirty && editor.DataDirectory == typedPath,
            "a late selection cannot replace a typed path"
        );
        dialogs.DirectoryPicker = () =>
        {
            editor.Language = "other";
            return Task.FromResult<string?>(root.FullName);
        };
        editor.BrowseDataDirCommand.Execute(null);
        Check(
            editor.Language == "other" && editor.DataDirectory == root.FullName,
            "unrelated changes can coexist with a selection"
        );
    }

    [TestMethod]
    public async Task CheckClosedErrorDialog()
    {
        var editor = new ProfileEditorViewModel { Language = "draft" };
        editor.AttachDialogs(
            new FakeDialogs
            {
                SavePicker = () => Task.FromException<string?>(new IOException("Picker unavailable")),
                ErrorDialogUnavailable = true,
            }
        );
        Check(
            !await editor.SaveAsync(true) && editor.IsDirty && editor.Language == "draft",
            "a second failure while reporting a dialog error cannot close the editor or mark the save successful"
        );
    }

    [TestMethod]
    public async Task CheckFailedUnsavedPrompt()
    {
        var editor = new ProfileEditorViewModel { Language = "draft" };
        var dialogs = new FakeDialogs
        {
            UnsavedPrompt = () => Task.FromException<UnsavedChoice>(new IOException("Prompt unavailable")),
        };
        editor.AttachDialogs(dialogs);
        Check(
            !await editor.CanLeaveAsync()
                && editor.IsDirty
                && editor.Language == "draft"
                && dialogs.Error != null,
            "a failed close prompt keeps the draft open and reports the error"
        );
        dialogs.Error = null;
        dialogs.UnsavedPrompt = () => Task.FromCanceled<UnsavedChoice>(new CancellationToken(true));
        Check(
            !await editor.CanLeaveAsync() && editor.IsDirty && dialogs.Error == null,
            "canceling the prompt keeps the draft without an error"
        );
        dialogs.UnsavedPrompt = () => Task.FromResult(UnsavedChoice.Discard);
        Check(await editor.CanLeaveAsync(), "another explicit attempt can leave");
    }

    [TestMethod]
    public async Task CheckSavePickerReopenedDocument()
    {
        var same = new Profile();
        var editor = new ProfileEditorViewModel(same) { Language = "previous" };
        var path = Path.Combine(root.FullName, "stale-save.ini");
        var selected = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.AttachDialogs(new FakeDialogs { SavePicker = () => selected.Task });
        var pending = editor.SaveAsync(true);
        editor.Load(same);
        editor.Language = "reloaded";
        selected.SetResult(path);
        Check(
            !await pending && !File.Exists(path) && editor.IsDirty && editor.Language == "reloaded",
            "reloading even the same profile invalidates a pending save destination"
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
            "[Main]\nLanguage=english\nRealAppId=42\n[DLC]\n7=First\n8=Second\n[Extra]\nKeep=value\n";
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
            editor.EmulationDirty && editor.IsDirty && editor.WindowTitle.EndsWith(" *"),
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
