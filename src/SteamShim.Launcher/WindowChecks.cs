using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher;

internal static class WindowChecks
{
    // Called only for a hidden --ui-check window with its own disposable library.
    internal static async Task<bool> VerifyAsync(Window main, LauncherViewModel model, GameLibrary temporary)
    {
        if (!await DesktopSession.CheckLayoutAsync(main, 880, 580) || !await CheckEditorAsync(main, model))
            return false;

        var root = Path.GetDirectoryName(temporary.LibraryPath)!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Second")).FullName;
        var ini = Path.Combine(folder, "SteamShim.ini");
        temporary.Insert(
            new GameRecord
            {
                Title = "First",
                Folder = root,
                Exe = "first.exe",
            }
        );
        temporary.Insert(
            new GameRecord
            {
                Title = "Second",
                Folder = folder,
                ProfileMode = "Standalone",
                Exe = "outdated.exe",
            }
        );
        File.WriteAllText(ini, "[Profile.Game]\nAppId=82115371\nExecutable=second-game.exe\n");
        await model.ReloadAsync();
        if (model.Selected?.Title != "First")
            return false;
        var before = File.ReadAllBytes(temporary.LibraryPath);
        model.SearchText = "82115371";
        await model.SearchCompletion;
        if (model.Selected?.ExeName != "second-game.exe" || model.VisibleGames.Count != 1)
            return false;
        File.WriteAllText(ini, "[Profile.Game]\nAppId=64995267\nExecutable=changed.exe\n");
        model.SearchText = "first.exe";
        model.SearchText = "changed.exe";
        await model.SearchCompletion;
        if (model.Selected?.AppIdText != "64995267" || model.VisibleGames.Count != 1)
            return false;
        model.SearchText = "outdated.exe";
        await model.SearchCompletion;
        if (!model.NoMatches)
            return false;
        model.SearchText = "first.exe";
        var pending = model.SearchCompletion;
        model.SearchText = "";
        await pending;
        model.ModeFilter = 1;
        if (model.VisibleGames.Count != 1 || model.Selected?.Title != "First")
            return false;
        model.SearchText = "first";
        if (!model.SearchCompletion.IsCompleted)
            return false;
        model.ClearSearchCommand.Execute(null);
        if (model.ModeFilter != 1 || model.HasSearch)
            return false;
        model.ModeFilter = 2;
        if (model.VisibleGames.Count != 1 || model.Selected?.Title != "Second")
            return false;
        model.SearchText = "no matching game";
        await model.SearchCompletion;
        if (!model.NoMatches)
            return false;
        model.ClearFiltersCommand.Execute(null);
        if (model.ModeFilter != 0 || model.HasSearch || model.Selected?.Title != "Second")
            return false;
        model.SearchText = "no matching game";
        await model.SearchCompletion;
        model.ClearSearchCommand.Execute(null);
        if (model.Selected?.Title != "Second")
            return false;
        // A filtered reload must keep the selection, even if it matches only after reading an INI.
        model.SearchText = ".exe";
        await model.SearchCompletion;
        model.Selected = model.VisibleGames.Single(game => game.Title == "Second");
        var stamp = File.GetLastWriteTimeUtc(ini);
        File.WriteAllText(ini, "[Profile.Game]\nAppId=64995267\nExecutable=updated.exe\n");
        File.SetLastWriteTimeUtc(ini, stamp);
        await model.RefreshAsync();
        if (model.Selected?.ExeName != "updated.exe")
            return false;
        model.SearchText = "";
        File.WriteAllText(ini, "[Profile.Game]\nAppId=64995267\nExecutable=renamed.exe\n");
        File.SetLastWriteTimeUtc(ini, stamp);
        await model.RefreshDetailsAsync(default);
        if (model.Selected?.ExeName != "renamed.exe")
            return false;
        File.WriteAllText(ini, "[Main\nLanguage=french\n");
        await model.RefreshDetailsAsync(default);
        if (model.Selected is not { HasWarning: true, Executable: "" })
            return false;
        var point = DesktopWindow.Clamp(new PixelRect(-1920, 0, 1920, 1040), 1.5, 50, -300, 900, 620);
        if (
            point != new PixelPoint(-1350, 0)
            || model.VisibleGames.Count != 2
            || !before.AsSpan().SequenceEqual(File.ReadAllBytes(temporary.LibraryPath))
        )
            return false;
        // The user can add a folder again before the next external-change poll.
        using var other = new GameLibrary(root);
        other.Delete(model.Selected.Record.Id);
        await model.AddFolderAsync(folder);
        if (model.Selected?.Record.Folder != folder || model.Games.Count != 2)
            return false;
        other.LoadGames();
        other.Delete(model.Selected.Record.Id);
        await model.AddDroppedAsync([folder, folder]);
        if (model.Selected?.Record.Folder != folder || model.Games.Count != 2)
            return false;
        var journal = temporary.LibraryPath + ".profile-move";
        File.WriteAllText(journal, "{");
        await model.RefreshAsync();
        if (!model.LoadFailed || model.CanRestore)
            return false;
        File.Delete(journal);
        await model.RefreshDetailsAsync(default);
        return !model.LoadFailed && model.Selected?.Record.Folder == folder;
    }

    private static async Task<bool> CheckEditorAsync(Window main, LauncherViewModel model)
    {
        var open = main.GetVisualDescendants()
            .OfType<Button>()
            .SingleOrDefault(button => button.Command == model.OpenEditorCommand);
        if (open is not { IsEffectivelyEnabled: true, IsEffectivelyVisible: true })
            return false;
        open.Command!.Execute(null);
        if (main.OwnedWindows.SingleOrDefault() is not ProfileEditorWindow editor)
            return false;
        try
        {
            return editor.DataContext is ProfileEditorViewModel { IsDirty: false }
                && await DesktopSession.CheckEditorLayoutAsync(editor);
        }
        finally
        {
            editor.Close();
        }
    }
}
