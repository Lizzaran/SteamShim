using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Store;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.Views;

public partial class MainWindow : Window
{
    private readonly LauncherViewModel model;

    public MainWindow()
        : this(new GameLibrary()) { }

    internal MainWindow(GameLibrary library)
    {
        InitializeComponent();
        // Check drafts before the library session handles closing and cancels pending reads.
        UnsavedChanges.Guard(this, () => QuickPanel.HasDrafts, SavePendingArgumentsAsync, Close);
        DataContext = model = new LauncherViewModel(this, library);
        Closed += (_, _) => library.Dispose();
        SetupActions();
    }

    private async Task<bool> SavePendingArgumentsAsync()
    {
        if (model.IsLoading || (QuickPanel.HasPendingArguments && !await QuickPanel.CommitAsync()))
            return false;
        // A refresh or a selection change can leave an unresolved draft on another card.
        return !QuickPanel.HasDrafts
            || await new EditorDialogs(this).Confirm(
                "Unsaved launch options",
                "Some launch options still have unsaved edits. Close the launcher and discard these drafts?",
                "Discard and close",
                "Keep editing"
            );
    }

    private void SetupActions()
    {
        LocationFilter.Flyout = CreateLocationMenu();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, DropFolders);
        GameList.ContextRequested += ContextActions;
        KeyDown += Shortcuts;
        SizeChanged += AdjustTitle;
        GameExtras.SizeChanged += LayoutDetails;
        AboutPanel.SizeChanged += LayoutAbout;
        Closed += (_, _) =>
        {
            RemoveHandler(DragDrop.DragOverEvent, DragOver);
            RemoveHandler(DragDrop.DropEvent, DropFolders);
            GameList.ContextRequested -= ContextActions;
            KeyDown -= Shortcuts;
            SizeChanged -= AdjustTitle;
            GameExtras.SizeChanged -= LayoutDetails;
            AboutPanel.SizeChanged -= LayoutAbout;
        };
    }

    private MenuFlyout CreateLocationMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var (index, label) in LauncherViewModel.Locations.Index())
        {
            var item = new MenuItem
            {
                Header = label,
                ToggleType = MenuItemToggleType.Radio,
                Command = new RelayCommand(() => model.ModeFilter = index),
            };
            menu.Opening += (_, _) => item.IsChecked = model.ModeFilter == index;
            menu.Items.Add(item);
        }
        return menu;
    }

    private void ClearLocation(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        model.ModeFilter = 0;

    private void AdjustTitle(object? sender, SizeChangedEventArgs e) =>
        HeroTitle.FontSize = Math.Clamp(e.NewSize.Width / 27, 30, 50);

    private void LayoutDetails(object? sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;
        var narrow = e.NewSize.Width < 620;
        Grid.SetColumnSpan(AboutPanel, narrow ? 2 : 1);
        Grid.SetColumn(QuickPanel, narrow ? 0 : 1);
        Grid.SetColumnSpan(QuickPanel, narrow ? 2 : 1);
        Grid.SetRow(QuickPanel, narrow ? 1 : 0);
        GameExtras.RowSpacing = narrow ? 14 : 0;
    }

    private void LayoutAbout(object? sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;
        var narrow = e.NewSize.Width < 454;
        Grid.SetRow(GuidesLink, narrow ? 1 : 0);
        Grid.SetRow(DatabaseLink, narrow ? 1 : 0);
        Grid.SetColumn(GuidesLink, narrow ? 0 : 4);
        Grid.SetColumn(DatabaseLink, narrow ? 2 : 6);
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects =
            !model.LoadFailed && !model.IsLoading && e.DataTransfer.Contains(DataFormat.File)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        e.Handled = true;
    }

    private async void DropFolders(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        var paths = e
            .DataTransfer.TryGetFiles()
            ?.OfType<IStorageFolder>()
            .Select(f => f.TryGetLocalPath())
            .OfType<string>()
            .ToArray();
        if (paths == null || paths.Length == 0)
            DesktopWindow.Notify(this, "Drop a game folder here");
        else
            await model.AddDroppedAsync(paths);
    }

    private async void Shortcuts(object? sender, KeyEventArgs e)
    {
        if (
            QuickPanel.HasPendingArguments
            && (e.Key is Key.F2 or Key.F5 || e.Key == Key.O && e.KeyModifiers == KeyModifiers.Control)
        )
        {
            if (!await QuickPanel.CommitAsync())
                return;
        }
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control && model.HasGames)
        {
            LibrarySearch.Focus();
            LibrarySearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && LibrarySearch.IsFocused && model.HasSearch)
        {
            model.SearchText = "";
            e.Handled = true;
            return;
        }
        if (e.Handled || model.IsLoading)
            return;
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            await model.RefreshAsync();
            return;
        }
        if (e.Key == Key.O && e.KeyModifiers == KeyModifiers.Control && !model.LoadFailed)
        {
            e.Handled = true;
            model.AddCommand.Execute(null);
            return;
        }
        if (model.Selected is not { } card || LibrarySearch.IsFocused)
            return;
        if (e.Key == Key.F2)
        {
            e.Handled = true;
            await model.EditEntryAsync(card, false);
        }
        else if (e.Key == Key.Delete && GameList.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            await model.RemoveAsync(card);
        }
    }

    private void ContextActions(object? sender, ContextRequestedEventArgs e)
    {
        var tile = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true);
        if (tile?.DataContext is not GameCardViewModel card)
            return;
        model.Selected = card;
        e.Handled = true;
        Actions(tile, card);
    }

    private async void ResolveWarning(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (model.Selected is not { } card || model.IsLoading)
            return;
        switch (card.Issue)
        {
            case null when card.RuntimeUpdateAvailable:
                await model.UpdateRuntimeAsync(card);
                break;
            case ProfileIssue.FolderUnavailable:
                await model.EditEntryAsync(card, true);
                break;
            case ProfileIssue.MissingIni:
                await DesktopWindow.PathAction(this, card.Record.Folder, false);
                break;
            case ProfileIssue.InvalidLibraryProfile:
                await DesktopWindow.PathAction(this, model.LibraryFolder, false);
                break;
            case ProfileIssue.RuntimeRecovery:
            case ProfileIssue.UnreadableIni:
                await model.RefreshAsync();
                break;
            case ProfileIssue.InvalidIni:
                try
                {
                    var path = Path.Combine(card.Record.Folder, "SteamShim.ini");
                    if (!File.Exists(path))
                    {
                        await model.RefreshAsync();
                        return;
                    }
                    using var editor = Process.Start(
                        new ProcessStartInfo
                        {
                            FileName = Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                            UseShellExecute = false,
                            ArgumentList = { path },
                        }
                    );
                }
                catch (Exception error)
                {
                    await DesktopInfo.ReportAsync(
                        new EditorDialogs(this),
                        "edit-ini",
                        "Cannot open SteamShim.ini",
                        error
                    );
                }
                break;
        }
    }

    private void MoreActions(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button anchor && model.Selected is { } card)
            Actions(anchor, card);
    }

    private void Actions(Control anchor, GameCardViewModel card)
    {
        var menu = new ContextMenu();
        void Item(string text, Func<Task> click, bool enabled = true, string? hint = null)
        {
            var item = new MenuItem
            {
                Header = text,
                IsEnabled = enabled,
                Command = RelayCommand.Async(click),
            };
            if (hint != null)
                ToolTip.SetTip(item, hint);
            menu.Items.Add(item);
        }
        Item("Play", () =>
        {
            model.Selected = card;
            return model.PlayAsync(card);
        });
        Item("Game settings", () =>
        {
            model.Selected = card;
            return model.EditCommand.ExecuteAsync();
        });
        Item(card.FavoriteAction, () => model.ToggleFavoriteAsync(card));
        if (card.IsStandalone)
        {
            Item(
                "Update SteamShim files…",
                () => model.UpdateRuntimeAsync(card),
                enabled: card.RuntimeRecoveryError == null,
                hint: "Check this game folder against the installed SteamShim files."
            );
        }
        if (card.RuntimeRecoveryError != null)
            Item(
                "Discard update recovery…",
                () => model.DiscardRuntimeRecoveryAsync(card),
                hint: "Forget the interrupted update record; game files and backups stay."
            );
        Item(
            "Create desktop shortcut",
            () => model.CreateShortcutAsync(card),
            hint: "Starts the game through the loader with its current settings."
        );
        menu.Items.Add(new Separator());
        Item("Rename…", () => model.EditEntryAsync(card, false));
        Item("Change folder…", () => model.EditEntryAsync(card, true));
        menu.Items.Add(new Separator());
        Item("Open folder", () => DesktopWindow.PathAction(this, card.Record.Folder, false));
        Item("Copy path", () => DesktopWindow.PathAction(this, card.Record.Folder, true));
        Item(
            "Refresh metadata",
            () => model.RefreshMetadataAsync(card),
            StoreSearch.IsId(card.AppIdText, out _)
        );
        menu.Items.Add(new Separator());
        Item("Remove from library…", () => model.RemoveAsync(card));
        menu.Open(anchor);
    }
}
