using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Profiles;
using SteamShim.Shell.Store;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Configurator;

internal static class WindowChecks
{
    internal static async Task<bool> VerifyAsync(Window main, ProfileEditorViewModel model)
    {
        var ok = await DesktopSession.CheckEditorLayoutAsync(main);
        // The language combo, the preferences panels and the build reset
        // button live on the Emulation tab; Avalonia materializes only the
        // SELECTED tab, so switch to it and let one layout pass run before
        // the visual lookups below.
        main.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 1;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        ok &= CheckStorePickers();
        ok &= main.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Game preferences");
        var language = main.GetVisualDescendants().OfType<ComboBox>().Single(x => x.Name == "FieldLanguage");
        model.Load(new Profile(initial: new Preferences { Language = "custom-language" }));
        ok &=
            !model.IsDirty
            && model.Language == "custom-language"
            && language.SelectedItem is "custom-language";
        model.Load(new Profile());
        ok &= !model.IsDirty && language.SelectedItem is "english";
        var data = main.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "FieldDataDirectory");
        var actions = main.GetVisualDescendants()
            .OfType<Button>()
            .Where(x => x.Tag is "DataDirectory")
            .ToArray();
        model.AppId = "42";
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        ok &=
            string.IsNullOrEmpty(data.Text)
            && data.PlaceholderText == @"%LOCALAPPDATA%\SteamShim\Games\42"
            && actions.Length == 2
            && actions.All(x => x.IsEnabled);
        model.AppId = "";
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        ok &= string.IsNullOrEmpty(data.PlaceholderText) && actions.All(x => !x.IsEnabled) && !model.IsDirty;
        model.Executable = @"C:\Games\invalid:name.exe";
        ok &= model.InvalidEditedPath != null;
        model.ResetCommand.Execute("Executable");
        ok &= !model.IsDirty && model.InvalidEditedPath == null;
        model.Language = "german";
        ok &= model.IsDirty && main is ProfileEditorWindow { Modified.IsVisible: true };
        model.Language = "english";
        ok &= main is ProfileEditorWindow { Modified.IsVisible: false };
        model.BuildId = "bad";
        model.AppId = "-2";
        ok &= model.BuildError != null && model.AppError != null && model.EmulationDirty;
        var resetBuild = main.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button.CommandParameter is nameof(model.BuildId));
        ok &= resetBuild.Content is PathIcon { Data: not null } && resetBuild.Command == model.ResetCommand;
        resetBuild.Command!.Execute(resetBuild.CommandParameter);
        model.ResetCommand.Execute("AppId");
        ok &= !model.IsDirty && model.BuildError == null && model.AppError == null;
        model.AddDlcCommand.Execute(null);
        model.Dlcs[0].Id = "7";
        model.AddDlcCommand.Execute(null);
        model.Dlcs[1].Id = "007";
        ok &= model.DlcDirty && model.Dlcs.All(row => row.Error != null);
        model.ClearDlc();
        ok &= !model.IsDirty;
        model.UndoDlcCommand.Execute(null);
        ok &= model.Dlcs.Count == 2 && model.DlcDirty;
        model.Dlcs[1].RevertCommand.Execute(null);
        ok &= model.Dlcs[1].Id == "" && model.Dlcs[0].Error == null;
        model.ClearDlc();
        model.Interfaces[0].Enabled = false;
        ok &= model.IsDirty && model.Interfaces[0].Modified;
        model.Interfaces[0].ResetCommand.Execute(null);
        ok &=
            !model.IsDirty
            && model.Interfaces.All(option => option.Enabled)
            && model.Interfaces.All(option => option.Help != option.Name);
        bool? clearEnabled = null;
        model.AddOns.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(model.AddOns.CanClearDlc))
                clearEnabled = model.AddOns.CanClearDlc;
        };
        model.Load(new Profile(initial: new Preferences { Dlc = [new AddOn("7", "Test")] }));
        ok &= clearEnabled == true;
        model.Load(new Profile());
        ok &= clearEnabled == false;
        return ok;
    }

    // Exercise both destinations with local results. No store requests or profile writes.
    private static bool CheckStorePickers()
    {
        var editor = new ProfileEditorViewModel(
            new Profile(
                initial: new Preferences
                {
                    AppId = "10",
                    FakeAppId = "20",
                    Dlc = [new AddOn("80", "Test")],
                }
            )
        );
        var alternate = new StorePicker(StoreTarget.FakeAppId, editor, StoreSearch.Default);
        var standard = new StorePicker(StoreTarget.AppId, editor, StoreSearch.Default);
        try
        {
            if (
                alternate.FindControl<TextBox>("Query")?.Text != "20"
                || standard.FindControl<TextBox>("Query")?.Text != "10"
                || alternate.Title == standard.Title
            )
                return false;
            alternate.ApplySelection(editor, null);
            standard.ApplySelection(editor, []);
            if (editor.IsDirty)
                return false;

            alternate.ApplySelection(editor, [new StoreItem(30, "First choice")]);
            if (!editor.EmulationDirty || editor.AppChanged || editor.FakeAppId != "30")
                return false;

            standard.ApplySelection(editor, [new StoreItem(40, "Second choice")]);
            return editor.AppId == "40" && editor.FakeAppId == "30" && !editor.DlcDirty;
        }
        finally
        {
            alternate.Close();
            standard.Close();
        }
    }
}
