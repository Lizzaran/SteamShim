using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using SteamShim.DesktopUI;
using SteamShim.Launcher.ViewModels;
using SteamShim.Launcher.Views;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.ViewModels
{
    public sealed partial class LauncherViewModel
    {
        internal async Task EditEntryAsync(GameCardViewModel card, bool folder)
        {
            if (confirming || IsLoading || !Games.Contains(card))
                return;
            confirming = true;
            try
            {
                var game = card.Record;
                var title = game.Title;
                var path = game.Folder;
                if (folder)
                {
                    var next = await dialogs.PickDirectory("Locate game folder");
                    if (next == null || next == path)
                        return;
                    if (
                        !await dialogs.Confirm(
                            "Change game folder",
                            $"Use this folder for “{card.Title}”?\n\n{next}\n\nNo files will be moved."
                                + (
                                    card.IsStandalone
                                        ? " Settings will be read from SteamShim.ini in the new folder."
                                        : ""
                                ),
                            "Use folder",
                            "Cancel"
                        )
                    )
                        return;
                    path = next;
                }
                else
                {
                    var renamed = await RenameDialog.Ask(owner, card.Title);
                    if (renamed == null || renamed == title)
                        return;
                    title = renamed;
                }
                await WriteAsync(() =>
                {
                    Profile.EditEntry(library, game, title, path);
                    return true;
                });
                ClearFilters();
                await ReloadAsync(game.Id);
                Success(folder ? "Game folder updated" : "Game renamed");
            }
            catch (Exception e)
            {
                await ReloadAsync(card.Record.Id);
                await DesktopInfo.ReportAsync(
                    dialogs,
                    "library-edit",
                    "Cannot update library entry",
                    e,
                    session.Token
                );
            }
            finally
            {
                confirming = false;
            }
        }

        internal async Task UpdatePicturesAsync(GameCardViewModel card)
        {
            if (!DesktopInfo.LogToDisk || !StoreSearch.IsId(card.AppIdText, out _))
                return;
            var id = card.AppIdText;
            var token = session.Token;
            Success("Refreshing artwork…");
            try
            {
                var count = await Task.Run(
                    async () =>
                    {
                        int updated = 0;
                        foreach (var hero in new[] { true, false })
                            if (await GameImage.Covers.LoadAsync(id, hero, token, true) != null)
                                updated++;
                        return updated;
                    },
                    token
                );
                if (token.IsCancellationRequested)
                    return;
                if (count > 0)
                    foreach (var entry in Games.Where(g => g.AppIdText == id))
                        entry.RefreshArtwork();
                Success(
                    count switch
                    {
                        2 => "Artwork updated",
                        1 => "One image updated · other image unchanged",
                        _ => "Artwork unavailable · cached images kept",
                    }
                );
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                await DesktopInfo.ReportAsync(
                    dialogs,
                    "artwork-refresh",
                    "Cannot refresh artwork",
                    error,
                    session.Token
                );
            }
        }

        internal async Task AddDroppedAsync(IEnumerable<string> paths)
        {
            if (IsLoading || LoadFailed || confirming)
                return;
            try
            {
                var folders = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (folders.Length == 0)
                    return;
                var result = await WriteAsync(() =>
                {
                    long? last = null;
                    var count = 0;
                    foreach (var path in folders)
                    {
                        if (session.Stopping)
                            break;
                        var folder = new DirectoryInfo(path);
                        if (!folder.Exists)
                            continue;
                        var known = library.FindByFolder(folder.FullName);
                        if (known != null)
                        {
                            last = known.Id;
                            continue;
                        }
                        last = library.Insert(
                            new()
                            {
                                Folder = folder.FullName,
                                Title = folder.Name,
                                Arch = "",
                            }
                        );
                        count++;
                    }
                    return (last, count);
                });
                if (session.Stopping)
                    return;
                ClearFilters();
                await ReloadAsync(result.last);
                Success(
                    result.count == 0 ? "No new folders"
                    : result.count == 1 ? "Game added"
                    : $"{result.count} games added"
                );
            }
            catch (Exception e)
            {
                if (session.Stopping)
                    return;
                await ReloadAsync();
                await DesktopInfo.ReportAsync(
                    dialogs,
                    "library-drop",
                    "Cannot add folders",
                    e,
                    session.Token
                );
            }
        }
    }
}

namespace SteamShim.Launcher.Views
{
    internal static class RenameDialog
    {
        internal static Task<string?> Ask(Window owner, string title)
        {
            var name = new TextBox { Text = title, MaxLength = 180 };
            var save = new Button
            {
                Content = "Rename",
                IsDefault = true,
                Classes = { "primary" },
            };
            var cancel = new Button { Content = "Cancel", IsCancel = true };
            var window = new Window
            {
                Title = "Rename game",
                Width = 440,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
                CanResize = false,
                CanMaximize = false,
                Content = new StackPanel
                {
                    Spacing = 15,
                    Margin = new Thickness(22),
                    Children =
                    {
                        new TextBlock { Text = "Name in your library" },
                        name,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Spacing = 8,
                            Children = { cancel, save },
                        },
                    },
                },
            };
            name.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
            save.Click += (_, _) => window.Close(name.Text?.Trim());
            cancel.Click += (_, _) => window.Close();
            window.Opened += (_, _) =>
            {
                name.Focus();
                name.SelectAll();
            };
            WindowHeader.StyleDialog(window);
            return window.ShowDialog<string?>(owner);
        }
    }

    public partial class MainWindow
    {
        private void SetupActions()
        {
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, DragOver);
            AddHandler(DragDrop.DropEvent, DropFolders);
            GameList.ContextRequested += ContextActions;
            KeyDown += Shortcuts;
            SizeChanged += AdjustBanner;
            Closed += (_, _) =>
            {
                RemoveHandler(DragDrop.DragOverEvent, DragOver);
                RemoveHandler(DragDrop.DropEvent, DropFolders);
                GameList.ContextRequested -= ContextActions;
                KeyDown -= Shortcuts;
                SizeChanged -= AdjustBanner;
            };
        }

        private void AdjustBanner(object? sender, SizeChangedEventArgs e)
        {
            Banner.Height = Math.Clamp(e.NewSize.Height * 0.36 - 44, 164, 300);
            HeroTitle.FontSize = Math.Clamp(e.NewSize.Width / 34, 24, 38);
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
            if (model.Selected is not { } card || LibrarySearch.IsFocused && e.Key != Key.Enter)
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
            else if (e.Key == Key.Enter && (GameList.IsKeyboardFocusWithin || LibrarySearch.IsFocused))
            {
                e.Handled = true;
                model.EditCommand.Execute(null);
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

        private async void LocateSelected(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (model.Selected is { } card)
                await model.EditEntryAsync(card, true);
        }

        private void MoreActions(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (sender is Button anchor && model.Selected is { } card)
                Actions(anchor, card);
        }

        private void Actions(Control anchor, GameCardViewModel card)
        {
            var menu = new ContextMenu();
            void Item(string text, Func<Task> click, bool enabled = true)
            {
                var item = new MenuItem { Header = text, IsEnabled = enabled };
                item.Click += async (_, _) => await click();
                menu.Items.Add(item);
            }
            Item("Settings", () =>
            {
                model.Selected = card;
                model.EditCommand.Execute(null);
                return Task.CompletedTask;
            });
            Item("Rename…", () => model.EditEntryAsync(card, false));
            Item("Change folder…", () => model.EditEntryAsync(card, true));
            menu.Items.Add(new Separator());
            Item("Open folder", () => DesktopWindow.PathAction(this, card.Record.Folder, false));
            Item("Copy path", () => DesktopWindow.PathAction(this, card.Record.Folder, true));
            Item(
                "Refresh artwork",
                () => model.UpdatePicturesAsync(card),
                StoreSearch.IsId(card.AppIdText, out _)
            );
            menu.Items.Add(new Separator());
            Item("Remove from library…", () => model.RemoveAsync(card));
            menu.Open(anchor);
        }

        private async void FolderAction(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (model.Selected is { } card)
                await DesktopWindow.PathAction(this, card.Record.Folder, sender is Button { Tag: "copy" });
        }
    }
}
