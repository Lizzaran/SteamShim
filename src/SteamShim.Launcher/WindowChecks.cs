using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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
    private static async Task<bool> CheckUpdatePromptAsync(Window main, bool canInstall)
    {
        var closed = MainWindow.AskUpdateAsync(main, new Version(99, 0, 0), canInstall);
        if (main.OwnedWindows.SingleOrDefault() is not Window dialog)
            return false;
        try
        {
            if (!await DesktopSession.CheckDialogLayoutAsync(dialog, new Size(480, 250), new Size(480, 380)))
                return false;
            var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible);
            return buttons.Any(b => b.Content is "Update") == canInstall
                && buttons.Any(b => b.Content is "Later")
                && buttons.Any(b => b.Content is "Skip this version");
        }
        finally
        {
            dialog.Close();
            await closed;
        }
    }

    // Called only for a hidden --ui-check window with its own disposable library.
    internal static async Task<bool> VerifyAsync(Window main, LauncherViewModel model, GameLibrary temporary)
    {
        var root = Path.GetDirectoryName(temporary.LibraryPath)!;
        if (
            !await DesktopSession.CheckLayoutAsync(main, new Size(880, 580), new Size(1440, 960))
            || !await CheckUpdatePromptAsync(main, canInstall: true)
            || !await CheckUpdatePromptAsync(main, canInstall: false)
            || !await DesktopSession.CheckDialogAsync(
                main,
                RenameDialog.Ask(main, "Test"),
                new Size(440, 220),
                new Size(440, 300)
            )
            || !await CheckEditorAsync(main, model, root)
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
        // Let real filesystem notifications populate the library without F5.
        for (var i = 0; i < 1000 && model.Games.Count != 2; i++)
            await Task.Delay(20);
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
        await WaitForIdleAsync(model);
        for (var i = 0; i < 1000 && model.Selected?.ExeName != "updated.exe"; i++)
            await Task.Delay(20);
        if (model.Selected?.ExeName != "updated.exe")
            return false;
        model.SearchText = "";
        WriteProfile(64995267, "renamed.exe");
        File.SetLastWriteTimeUtc(ini, stamp);
        for (var i = 0; i < 1000 && model.Selected?.ExeName != "renamed.exe"; i++)
            await Task.Delay(20);
        if (model.Selected?.ExeName != "renamed.exe")
            return false;
        File.WriteAllText(ini, "[Main\nLanguage=french\n");
        await WaitForIdleAsync(model);
        for (var i = 0; i < 1000 && model.Selected?.Issue != ProfileIssue.InvalidIni; i++)
            await Task.Delay(20);
        if (
            model.Selected is not { HasWarning: true, Executable: "", Issue: ProfileIssue.InvalidIni }
            || ((MainWindow)main).WarningButton.Content as string != "Edit in Notepad"
            || ((MainWindow)main).DetailsPanel.Summary.Text != "In game folder · x64"
        )
            return false;
        var point = DesktopWindow.Clamp(new PixelRect(-1920, 0, 1920, 1040), 1.5, 50, -300, 900, 620);
        if (
            point != new PixelPoint(-1350, 0)
            || model.VisibleGames.Count != 2
            || !before.AsSpan().SequenceEqual(File.ReadAllBytes(temporary.LibraryPath))
        )
            return false;
        var launcher = (MainWindow)main;
        launcher.LibrarySortPicker.SelectedIndex = (int)LibrarySort.TitleDescending;
        if (model.VisibleGames[0].Title != "Second" || model.Selected?.Title != "Second")
            return false;
        launcher.LibrarySortPicker.SelectedIndex = (int)LibrarySort.TitleAscending;
        if (model.VisibleGames[0].Title != "First" || model.Selected?.Title != "Second")
            return false;
        await model.FavoriteCommand.ExecuteAsync();
        if (
            model.VisibleGames[0] != model.Selected
            || model.Selected is not { IsFavorite: true, Title: "Second" }
            || !await CheckSidebarFiltersAsync(launcher, model)
        )
            return false;
        model.SearchText = "first";
        await model.SearchCompletion;
        if (model.VisibleGames.Count != 1 || model.Selected?.Title != "First")
            return false;
        model.SearchText = "";
        model.Selected = model.VisibleGames[0];
        await model.FavoriteCommand.ExecuteAsync();
        if (
            model.VisibleGames[0].Title != "First"
            || model.Selected is not { IsFavorite: false, Title: "Second" }
        )
            return false;

        // The user can add a folder again before a pending change notification is handled.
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
        await WaitForIdleAsync(model);
        for (var attempt = 0; attempt < 25 && model.LoadFailed; attempt++)
        {
            await model.RefreshDetailsAsync(default);
            if (model.LoadFailed)
                await Task.Delay(20);
        }
        return !model.LoadFailed
            && model.Selected?.Record.Folder == folder
            && await CheckGameIconsAsync(folder)
            && await CheckGameDetailsAsync((MainWindow)main, model, temporary, folder)
            && await CheckRuntimeUpdateAsync(launcher, model, temporary, root);
    }

    private static async Task WaitForIdleAsync(LauncherViewModel model)
    {
        for (var attempt = 0; attempt < 1000 && model.IsLoading; attempt++)
            await Task.Delay(20);
    }

    private static async Task<bool> CheckRuntimeUpdateAsync(
        MainWindow main,
        LauncherViewModel model,
        GameLibrary library,
        string root
    )
    {
        var bundle = Path.Combine(root, "bundle");
        Directory.CreateDirectory(Path.Combine(bundle, "x86"));
        foreach (
            var name in new[]
            {
                "SteamShim.Loader.exe",
                "SteamShim.Loader.x86.exe",
                "SteamShim.dll",
                "SteamShim.Overlay.dll",
                "x86/SteamShim.dll",
                "x86/SteamShim.Overlay.dll",
                "SteamShim.Configurator.exe",
            }
        )
            File.WriteAllText(Path.Combine(bundle, name), "old");
        var game = new GameRecord
        {
            Title = "Solar Run",
            Folder = Directory.CreateDirectory(Path.Combine(root, "Solar Run")).FullName,
            Exe = "Game.exe",
            AppId = 70,
            IniText = "[Main]\nRealAppId=70\n[Loader]\nExe=Game.exe\n",
        };
        library.Insert(game);
        GameProfiles.MoveSettings(library, game, true, bundle);
        File.WriteAllText(Path.Combine(bundle, "SteamShim.dll"), "updated");
        var target = Path.Combine(game.Folder, "SteamShim.dll");
        await model.ReloadAsync(game.Id);
        await model.RefreshDetailsAsync(default);
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            main.UpdateLayout,
            Avalonia.Threading.DispatcherPriority.Background
        );
        if (
            model.Selected is not { RuntimeUpdateAvailable: true, Issue: null }
            || !main.WarningButton.IsEffectivelyVisible
            || main.WarningButton.Content as string != "Update files…"
            || !main
                .GameList.GetVisualDescendants()
                .OfType<PathIcon>()
                .Any(icon =>
                    icon.Name == "EntryWarning"
                    && icon.IsEffectivelyVisible
                    && icon.DataContext == model.Selected
                )
        )
            return false;
        foreach (var choice in new[] { "Cancel", "Update files" })
        {
            main.WarningButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 200 && main.OwnedWindows.Count == 0; i++)
                await Task.Delay(20);
            if (main.OwnedWindows.SingleOrDefault() is not Window { Title: "Update SteamShim files" } prompt)
                return false;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                prompt.UpdateLayout,
                Avalonia.Threading.DispatcherPriority.Background
            );
            var button = prompt
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(b => b.Content as string == choice);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(50);
            if (choice == "Cancel" && File.ReadAllText(target) != "old")
                return false;
        }
        for (var i = 0; i < 200 && (model.IsLoading || model.Selected?.RuntimeUpdateAvailable != false); i++)
            await Task.Delay(20);
        return model.Selected?.Record.Id == game.Id
            && !model.Selected.HasWarning
            && !main.WarningButton.IsEffectivelyVisible
            && File.ReadAllText(target) == "updated";
    }

    private static async Task<bool> CheckSidebarFiltersAsync(MainWindow main, LauncherViewModel model)
    {
        if (main.LocationFilter.Flyout is not MenuFlyout menu)
            return false;
        var choices = menu.Items.OfType<MenuItem>().ToArray();
        if (choices.Length != 3 || choices[2].Header as string != "In game folder")
            return false;
        main.LibrarySortPicker.SelectedIndex = (int)LibrarySort.LastPlayed;
        main.FavoritesFilter.IsChecked = true;
        if (model.ResultCount != "1/2" || model.VisibleGames.Single().Title != "Second")
            return false;
        choices[2].Command!.Execute(null);
        model.SearchText = "second";
        await model.SearchCompletion;
        if (!main.ClearLocationFilter.IsVisible || model.LocationLabel != "In game folder" || model.NoMatches)
            return false;
        main.ClearLocationFilter.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await model.SearchCompletion;
        if (main.ClearLocationFilter.IsVisible || !model.FavoritesOnly || model.SearchText != "second")
            return false;
        model.SearchText = "";
        choices[1].Command!.Execute(null);
        if (!model.NoMatches || !model.FavoritesOnly)
            return false;
        model.ClearFiltersCommand.Execute(null);
        var cleared =
            main.FavoritesFilter.IsChecked == false
            && !model.HasLocationFilter
            && model.VisibleGames.Count == 2
            && model.SortIndex == (int)LibrarySort.LastPlayed;
        main.LibrarySortPicker.SelectedIndex = (int)LibrarySort.TitleAscending;
        return cleared;
    }

    private static async Task<bool> CheckGameIconsAsync(string folder)
    {
        var games = Directory.CreateDirectory(Path.Combine(folder, "Games")).FullName;
        var first = Directory.CreateDirectory(Path.Combine(games, "70", "Artwork")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(games, "71", "Artwork")).FullName;
        using (var icon = new RenderTargetBitmap(new PixelSize(32, 32)))
            icon.Save(Path.Combine(first, "icon.jpg"), JpegBitmapEncoderOptions.Default);
        using (var cover = new RenderTargetBitmap(new PixelSize(100, 150)))
            cover.Save(Path.Combine(second, "cover.jpg"), JpegBitmapEncoderOptions.Default);
        File.WriteAllBytes(Path.Combine(second, "icon.jpg"), []);

        // All artwork is local. The launcher's own icon stands in for a game's executable.
        using var http = new HttpClient(new OfflineHandler());
        var store = new CoverStore(http, gamesRoot: games);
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
        var details = main.DetailsPanel;
        if (
            main.GameDescription.MaxLines != 3
            || main.GameCover.DataContext != model.Selected
            || !main.GameCover.GetVisualAncestors().Contains(main.AboutPanel)
            || !details.Details.IsExpanded
            || details.Summary.Text != "In library · x64"
            || Grid.GetRow(panel.Overlay) >= Grid.GetRow(panel.Languages)
            || Grid.GetRow(panel.Languages) >= Grid.GetRow(panel.Arguments)
            || panel.Languages.SelectedItem?.ToString() != "English"
            || main.GameLinks.Children.OfType<HyperlinkButton>().Count(b => b.NavigateUri?.Scheme == "https")
                != 4
        )
            return false;
        details.Details.IsExpanded = false;
        panel.Arguments.Text = "-windowed";
        panel.Overlay.IsChecked = true;
        if (
            !await panel.CommitAsync()
            || model.Selected?.Quick != new QuickValues("english", true, "-windowed")
            || panel.HasDrafts
        )
            return false;
        panel.Arguments.Text = "unsaved draft";
        using (var other = new GameLibrary(Path.GetDirectoryName(library.LibraryPath)!))
        {
            var unrelated = other.LoadGames().First(entry => entry.Id != game.Id);
            unrelated.Title += " changed";
            other.Update(unrelated);
            await model.RefreshDetailsAsync(default);
            if (
                model.Selected?.Record.Id != game.Id
                || details.Details.IsExpanded
                || !panel.HasPendingArguments
                || panel.Arguments.Text != "unsaved draft"
                || panel.ArgumentsConflict.IsVisible
            )
                return false;

            var profile = GameProfiles.ForGame(other.LoadGames().Single(entry => entry.Id == game.Id), other);
            profile.Save(profile.Path!, profile.Saved with { Arguments = "external edit" });
            await model.RefreshDetailsAsync(default);
            if (
                !panel.ArgumentsConflict.IsVisible
                || panel.Arguments.Text != "unsaved draft"
                || await panel.CommitAsync()
            )
                return false;
            model.Selected = model.Games.First(entry => entry.Record.Id == unrelated.Id);
            if (!panel.HasDrafts || panel.HasPendingArguments || panel.ArgumentsConflict.IsVisible)
                return false;
            model.Selected = model.Games.Single(entry => entry.Record.Id == game.Id);
            if (!panel.ArgumentsConflict.IsVisible || panel.Arguments.Text != "unsaved draft")
                return false;
            panel.Arguments.RaiseEvent(
                new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape }
            );
            if (
                panel.HasDrafts
                || panel.ArgumentsConflict.IsVisible
                || panel.Arguments.Text != "external edit"
            )
                return false;
        }
        details.Details.IsExpanded = true;
        main.Width = 1028;
        main.Height = 852;
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            () => main.UpdateLayout(),
            Avalonia.Threading.DispatcherPriority.Background
        );
        var hero = main.Banner.GetVisualDescendants().OfType<GameImage>().Single(image => image.Hero);
        var links = main.GameLinks.Children.OfType<HyperlinkButton>();
        if (
            new Size(hero.Width, hero.Height) != main.Banner.Bounds.Size
            || hero.DataContext != model.Selected
            || links.Any(link =>
                !link.GetVisualDescendants().OfType<PathIcon>().Any(icon => icon.Data != null)
            )
        )
            return false;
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

    private static async Task<bool> CheckEditorAsync(Window main, LauncherViewModel model, string root)
    {
        var open = main.GetVisualDescendants()
            .OfType<Button>()
            .SingleOrDefault(button => button.Command == model.OpenEditorCommand);
        if (open is not { IsEffectivelyEnabled: true, IsEffectivelyVisible: true })
            return false;
        var path = Path.Combine(root, "Example.ini");
        File.WriteAllText(path, "[Main]\nLanguage=french\n");
        open.Command!.Execute(path);
        for (var attempt = 0; attempt < 100 && main.OwnedWindows.Count == 0; attempt++)
            await Task.Delay(20);
        if (main.OwnedWindows.SingleOrDefault() is not ProfileEditorWindow editor)
            return false;
        try
        {
            return editor.DataContext
                    is ProfileEditorViewModel
                    {
                        IsDirty: false,
                        Language: "french",
                        ProfileName: "Example.ini"
                    }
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
        var shortcut = await Task.Run(() =>
            DesktopShortcut.Create(
                rootFolder,
                "Sample game",
                Environment.ProcessPath!,
                LauncherCommand.PlayArguments(70)
            )
        );
        if (!File.Exists(shortcut) || Path.GetFileName(shortcut) != "Sample game.lnk")
            return false;
        File.WriteAllText(Path.Combine(folder, "steam_appid.txt"), "70");

        var dialog = new AddGameWindow(folder);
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
                || dialog.ExecutablePicker.SelectedItem != model.SelectedExe
                || dialog.AppIdField.Text != "70"
            )
                return false;

            var title = model.Title;
            dialog.TitleField.Text = "Edited title";
            dialog.AppIdField.Text = "invalid";
            if (dialog.AddButton.IsEnabled || !dialog.ResetTitle.IsEnabled || !dialog.ResetAppId.IsEnabled)
                return false;
            dialog.ResetTitle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            dialog.ResetAppId.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (model.Title != title || model.AppIdText != "70" || !dialog.AddButton.IsEnabled)
                return false;

            model.Dlc.SetResults([
                new DlcEntry(101, "Original Soundtrack"),
                new DlcEntry(102, "Digital Art Book"),
                new DlcEntry(103, "Winter Expansion"),
                new DlcEntry(104, "The Lost Islands"),
                new DlcEntry(105, "Classic Soundtrack"),
            ]);
            dialog.Sections.SelectedItem = dialog.DlcTab;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => dialog.UpdateLayout(),
                Avalonia.Threading.DispatcherPriority.Background
            );
            var boxes = dialog.DlcRows.GetVisualDescendants().OfType<CheckBox>().ToArray();
            if (boxes.Length < 2 || boxes[0].IsChecked != true)
                return false;
            boxes[0].IsChecked = false;
            if (
                model.Dlc.Visible[0].Chosen
                || !dialog.DlcSummary.Text!.StartsWith("4 / 5", StringComparison.Ordinal)
            )
                return false;
            dialog.DlcFilter.Text = "102";
            if (dialog.DlcRows.ItemCount != 1 || !dialog.ClearDlc.IsEnabled)
                return false;
            dialog.ClearDlc.Command!.Execute(null);
            dialog.DlcFilter.RaiseEvent(
                new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape }
            );
            if (dialog.DlcRows.ItemCount != 5 || model.Dlc.Visible[1].Chosen)
                return false;
            if (!await DesktopSession.CheckDialogLayoutAsync(dialog, new Size(800, 660), new Size(1280, 960)))
                return false;
            dialog.DlcFilter.Text = "Sound";
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => dialog.UpdateLayout(),
                Avalonia.Threading.DispatcherPriority.Background
            );
            if (
                dialog.DlcRows.ItemCount != 2
                || !dialog.SelectDlc.IsEnabled
                || !dialog.ClearDlc.IsEnabled
                || dialog.DlcScroll.Bounds.Height <= 0
            )
                return false;
            dialog.Sections.SelectedIndex = 0;
            if (!dialog.AddButton.IsEnabled || !dialog.IsVisible)
                return false;
            dialog.AddButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var record = dialog.Candidate;
            return record is { AppId: 70 }
                && record.Exe == exe
                && LibraryImport
                    .ReadCatalog(IniFile.Parse(record.IniText))
                    .Keys.SequenceEqual([103L, 104L, 105L])
                && record.IniText.Contains("RemoveSteamAppId=true", StringComparison.Ordinal);
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
            await closed;
        }
    }
}
