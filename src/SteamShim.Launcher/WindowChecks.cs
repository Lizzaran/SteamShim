using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Launcher.Views;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher;

internal static class WindowChecks
{
    // Called only for a hidden --ui-check window with its own disposable library.
    internal static async Task<bool> VerifyAsync(Window main, LauncherViewModel model, GameLibrary temporary)
    {
        var root = Path.GetDirectoryName(temporary.LibraryPath)!;
        if (
            !await DesktopSession.CheckLayoutAsync(main, 880, 580)
            || !await CheckEditorAsync(main, model)
            || !await CheckAddWizardAsync(main, root)
        )
            return false;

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
        void WriteProfile(int id, string exe) =>
            File.WriteAllText(ini, $"[Main]\nRealAppId={id}\n[Loader]\nExe={exe}\n");

        WriteProfile(82115371, "second-game.exe");
        await model.ReloadAsync();
        if (model.Selected?.Title != "First")
            return false;
        var before = File.ReadAllBytes(temporary.LibraryPath);
        model.SearchText = "82115371";
        await model.SearchCompletion;
        if (model.Selected?.ExeName != "second-game.exe" || model.VisibleGames.Count != 1)
            return false;
        WriteProfile(64995267, "changed.exe");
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
        WriteProfile(64995267, "updated.exe");
        File.SetLastWriteTimeUtc(ini, stamp);
        await model.RefreshAsync();
        if (model.Selected?.ExeName != "updated.exe")
            return false;
        model.SearchText = "";
        WriteProfile(64995267, "renamed.exe");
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
        return !model.LoadFailed
            && model.Selected?.Record.Folder == folder
            && await CheckGameIconsAsync(folder)
            && await CheckGameDetailsAsync((MainWindow)main, model, temporary, folder);
    }

    private static async Task<bool> CheckGameIconsAsync(string folder)
    {
        var cache = Directory.CreateDirectory(Path.Combine(folder, "Artwork")).FullName;
        using (var icon = new RenderTargetBitmap(new PixelSize(32, 32)))
            icon.Save(Path.Combine(cache, "70.icon.jpg"), JpegBitmapEncoderOptions.Default);
        using (var cover = new RenderTargetBitmap(new PixelSize(100, 150)))
            cover.Save(Path.Combine(cache, "71.cover.jpg"), JpegBitmapEncoderOptions.Default);
        File.WriteAllBytes(Path.Combine(cache, "71.icon.jpg"), []);

        // All artwork is local. The launcher's own icon stands in for a game's executable.
        using var http = new HttpClient(new OfflineHandler());
        var store = new CoverStore(http, directory: cache);
        var file = Environment.ProcessPath!;
        using var steam = await GameImage.LoadTileAsync(store, "70", folder, file, default);
        using var local = await GameImage.LoadTileAsync(store, "71", folder, file, default);
        using var fallback = await GameImage.LoadTileAsync(store, "71", folder, "", default);
        using var missing = await GameImage.LoadTileAsync(store, "72", folder, "", default);
        return steam?.PixelSize.Width == 32
            && local?.PixelSize.Width == 48
            && fallback?.PixelSize.Width == 88
            && missing == null;
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token
        ) => Task.FromException<HttpResponseMessage>(new HttpRequestException("Offline"));
    }

    private static async Task<bool> CheckGameDetailsAsync(
        MainWindow main,
        LauncherViewModel model,
        GameLibrary library,
        string folder
    )
    {
        var game = new GameRecord
        {
            Title = "Game details",
            AppId = 70,
            Folder = Directory.CreateDirectory(Path.Combine(folder, "Details")).FullName,
            Exe = "details.exe",
        };
        library.Insert(game);
        await model.ReloadAsync(game.Id);
        var panel = main.QuickPanel;
        if (
            main.GameDescription.MaxLines != 3
            || panel.Languages.SelectedItem?.ToString() != "English"
            || main.GameLinks.Children.OfType<HyperlinkButton>().Count(b => b.NavigateUri?.Scheme == "https")
                != 4
        )
            return false;
        panel.Arguments.Text = "-windowed";
        panel.Overlay.IsChecked = true;
        if (
            !await panel.CommitAsync()
            || model.Selected?.Quick != new QuickValues("english", true, "-windowed")
        )
            return false;
        main.Width = 1028;
        main.Height = 852;
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            () => main.UpdateLayout(),
            Avalonia.Threading.DispatcherPriority.Background
        );
        if (
            main.GameExtras.Bounds.Width >= 620
            && (
                panel.Bounds.Left <= main.AboutPanel.Bounds.Left
                || panel.Bounds.Width >= main.AboutPanel.Bounds.Width
            )
        )
            return false;
        model.Selected = model.Games.First(g => g.Record.Id != game.Id);
        return !model.About.HasId && !panel.HasPendingArguments && panel.Arguments.Text != "-windowed";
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

    private static async Task<bool> CheckAddWizardAsync(Window main, string rootFolder)
    {
        var folder = Directory.CreateDirectory(Path.Combine(rootFolder, "AddWizard")).FullName;
        var exe = Path.Combine(folder, "Game.exe");
        File.Copy(Environment.ProcessPath!, exe);
        File.WriteAllText(Path.Combine(folder, "steam_appid.txt"), "70");

        var dialog = new AddGameWindow(folder)
        {
            Opacity = 0,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        var closed = dialog.ShowDialog(main);
        try
        {
            var model = (AddGameViewModel)dialog.DataContext!;
            for (var attempt = 0; attempt < 200 && (model.Busy || model.Plan is null); attempt++)
                await Task.Delay(50);
            if (
                model.Plan is null
                || model.Busy
                || model.SelectedExe?.Path != exe
                || model.AppIdText != "70"
                || !model.CanAdd
                || !dialog.GetVisualDescendants().OfType<TextBox>().Any()
            )
                return false;

            var record = model.ToRecord();
            return record is { AppId: 70 }
                && record.Exe == exe
                && record.IniText.Contains("RemoveSteamAppId=true", StringComparison.Ordinal);
        }
        finally
        {
            dialog.Close();
            await closed;
        }
    }
}
