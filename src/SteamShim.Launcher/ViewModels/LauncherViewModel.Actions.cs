using SteamShim.Launcher.Library;
using SteamShim.Launcher.Views;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Store;

namespace SteamShim.Launcher.ViewModels;

public sealed partial class LauncherViewModel
{
    private bool creatingShortcut;

    internal async Task DiscardRuntimeRecoveryAsync(GameCardViewModel card)
    {
        if (confirming || IsLoading || !Games.Contains(card) || card.RuntimeRecoveryError == null)
            return;
        confirming = true;
        try
        {
            var game = card.Record;
            if (
                !await dialogs.Confirm(
                    "Discard update recovery",
                    $"Discard the interrupted SteamShim update record for “{card.Title}”?\n\n{game.Folder}\n\nGame files and any .bak or .repair files stay in place so you can inspect them. SteamShim will allow edits and launches for this game again.",
                    "Discard record",
                    "Cancel"
                )
            )
                return;
            await WriteAsync(() =>
            {
                library.DiscardRuntimeUpdate(game.Id);
                return true;
            });
            await ReloadAsync(game.Id);
            Success("Update recovery record discarded");
        }
        catch (Exception error)
        {
            await ReloadAsync(card.Record.Id);
            await DesktopInfo.ReportAsync(
                dialogs,
                "runtime-recovery-discard",
                "Could not discard update recovery",
                error,
                session.Token
            );
        }
        finally
        {
            confirming = false;
        }
    }

    internal async Task UpdateRuntimeAsync(GameCardViewModel card)
    {
        if (confirming || IsLoading || !card.IsStandalone || !Games.Contains(card))
            return;
        confirming = true;
        try
        {
            var game = card.Record;
            if (!RuntimeBundle.IsDeployed(game))
            {
                await dialogs.ShowMessage(
                    "No tracked SteamShim files",
                    "The launcher has no record of installing SteamShim in this folder. Existing files were left untouched."
                );
                return;
            }
            var (bundle, changes) = await ReadAsync(() =>
            {
                var available = new RuntimeBundle(session.BundleFolder);
                return (available, available.Check(game));
            });
            var pending = changes.Length;
            if (pending == 0)
            {
                if (card.RuntimeUpdateAvailable)
                    await ReloadAsync(game.Id);
                Success("SteamShim files are up to date");
                return;
            }
            if (
                !await dialogs.Confirm(
                    "Update SteamShim files",
                    $"Update {pending} SteamShim {(pending == 1 ? "file" : "files")} for “{card.Title}” from this installation?\n\n{game.Folder}\n\nClose the game first. Your SteamShim.ini and game files will be preserved.",
                    "Update files",
                    "Cancel"
                )
            )
                return;
            var count = await WriteAsync(() => bundle.Update(library, game, changes));
            await ReloadAsync(game.Id);
            Success(
                count == 0
                    ? "SteamShim files are up to date"
                    : $"Updated {count} SteamShim {(count == 1 ? "file" : "files")} for {card.Title}"
            );
        }
        catch (Exception error)
        {
            await ReloadAsync(card.Record.Id);
            await DesktopInfo.ReportAsync(
                dialogs,
                "runtime-update",
                "Could not update SteamShim files",
                error,
                session.Token
            );
        }
        finally
        {
            confirming = false;
        }
    }

    internal async Task CreateShortcutAsync(GameCardViewModel card)
    {
        if (confirming || IsLoading || creatingShortcut || !Games.Contains(card))
            return;
        creatingShortcut = true;
        try
        {
            var icon = await ResolveShortcutIconAsync(card);
            var path = await WriteAsync(() =>
            {
                var game = library.LoadGames().FirstOrDefault(entry => entry.Id == card.Record.Id)
                    ?? throw new InvalidOperationException("This game is no longer in the library.");
                if (!Directory.Exists(game.Folder))
                    throw new DirectoryNotFoundException($"The game folder is missing.\n\n{game.Folder}");
                return DesktopShortcut.Create(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    string.IsNullOrWhiteSpace(game.Title) ? game.Folder : game.Title,
                    LauncherCommand.CurrentLauncherPath(),
                    LauncherCommand.PlayArguments(game.Id),
                    icon
                );
            });
            Success($"Desktop shortcut created for {Path.GetFileNameWithoutExtension(path)}");
        }
        catch (Exception error)
        {
            await DesktopInfo.ReportAsync(
                dialogs,
                "desktop-shortcut",
                "Cannot create desktop shortcut",
                error,
                session.Token
            );
        }
        finally
        {
            creatingShortcut = false;
        }
    }

    private async Task<ShortcutIcon?> ResolveShortcutIconAsync(GameCardViewModel card)
    {
        try
        {
            var source = await ReadAsync(() =>
            {
                var game = library.LoadGames().FirstOrDefault(entry => entry.Id == card.Record.Id)
                    ?? throw new InvalidOperationException("This game is no longer in the library.");
                var values = GameProfiles.ForGame(game, library).Saved;
                return (values.AppId, game.Folder, values.Executable);
            });
            return await GameIcon.ForShortcutAsync(
                source.AppId,
                source.Folder,
                source.Executable,
                GameImage.Covers,
                session.Token
            );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            // An icon is cosmetic. The shortcut can still launch through the
            // current profile when artwork, icon or profile data is unavailable.
            DesktopInfo.Record("shortcut-icon", error);
            return null;
        }
    }

    internal async Task ToggleFavoriteAsync(GameCardViewModel card)
    {
        if (confirming || IsLoading || !Games.Contains(card))
            return;
        var updated = card.Record.Copy();
        updated.Favorite = !updated.Favorite;
        try
        {
            await WriteAsync(() =>
            {
                library.Update(updated);
                return true;
            });
            await ReloadAsync(updated.Id);
            Success(updated.Favorite ? "Pinned to favorites" : "Unpinned from favorites");
        }
        catch (Exception error)
        {
            await ReloadAsync(updated.Id);
            await DesktopInfo.ReportAsync(
                dialogs,
                "favorite",
                "Cannot update favorites",
                error,
                session.Token
            );
        }
    }

    internal async Task PlayAsync(GameCardViewModel card)
    {
        if (confirming || IsLoading || !Games.Contains(card))
            return;
        launchStatus = $"Starting {card.Title}…";
        Raise(nameof(Status));
        try
        {
            var launched = await WriteAsync(() => GameLauncher.Start(library, card.Record.Id));
            await ReloadAsync(card.Record.Id);
            _ = GameWindowActivator.ActivateAsync(
                launched.Folder,
                launched.Exe,
                launched.StartedAt,
                owner.TryGetPlatformHandle()?.Handle ?? 0,
                launched.LoaderPath,
                session.Token
            );
            Success(launchStatus);
        }
        catch (Exception error)
        {
            if (session.Stopping)
                return;
            await ReloadAsync(card.Record.Id);
            await DesktopInfo.ReportAsync(dialogs, "game-launch", "Cannot launch game", error, session.Token);
        }
        finally
        {
            launchStatus = null;
            Raise(nameof(Status));
        }
    }

    internal async Task<bool> SaveQuickAsync(GameCardViewModel card, QuickValues before, QuickValues after)
    {
        if (session.Stopping || IsLoading || !Games.Contains(card))
            return false;
        try
        {
            await WriteAsync(() =>
            {
                GameProfiles.SaveQuick(library, card.Record, before, after);
                return true;
            });
            if (card.IsStandalone)
                session.Index.Forget(card.Record.Folder);
            await ReloadAsync(Selected?.Record.Id);
            return true;
        }
        catch (Exception error)
        {
            await ReloadAsync(Selected?.Record.Id);
            await DesktopInfo.ReportAsync(
                dialogs,
                "quick-settings",
                "Cannot save quick settings",
                error,
                session.Token
            );
            return false;
        }
    }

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
                GameProfiles.EditEntry(library, game, title, path);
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

    private readonly HashSet<uint> refreshing = [];

    internal async Task RefreshMetadataAsync(GameCardViewModel card)
    {
        if (!DesktopInfo.LogToDisk || !StoreSearch.IsId(card.AppIdText, out var key) || !refreshing.Add(key))
            return;
        var id = card.AppIdText;
        var token = session.Token;
        Success("Refreshing metadata…");
        try
        {
            var details = About.RefreshAsync(key);
            var artwork = Task.Run(
                async () =>
                {
                    int updated = 0;
                    foreach (var kind in Enum.GetValues<ArtworkKind>())
                    {
                        try
                        {
                            if (await GameImage.Covers.LoadAsync(id, kind, token, refresh: true) != null)
                                updated++;
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            DesktopInfo.Record("artwork-refresh", e);
                        }
                    }
                    return updated;
                },
                token
            );
            await Task.WhenAll(details, artwork);
            if (token.IsCancellationRequested)
                return;
            var images = await artwork;
            if (images > 0)
                foreach (
                    var entry in Games.Where(g =>
                        StoreSearch.IsId(g.AppIdText, out var other) && other == key
                    )
                )
                    entry.RefreshArtwork();
            Success(
                (images + await details) switch
                {
                    5 => "Metadata updated",
                    0 => "Metadata unavailable · cached data kept",
                    _ => "Metadata partially updated · other data kept",
                }
            );
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            await DesktopInfo.ReportAsync(
                dialogs,
                "metadata-refresh",
                "Cannot refresh metadata",
                error,
                session.Token
            );
        }
        finally
        {
            refreshing.Remove(key);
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
                    // Refresh once per drop so a stale cached entry cannot swallow a new game.
                    var entry = AddOrSelect(folder, refresh: last == null);
                    last = entry.Id;
                    if (entry.Added)
                        count++;
                }
                return (last, count);
            });
            if (session.Stopping)
                return;
            ClearFilters();
            if (await ReloadAsync(result.last) == null && (result.last.HasValue || LoadFailed))
                return;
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
            await DesktopInfo.ReportAsync(dialogs, "library-drop", "Cannot add folders", e, session.Token);
        }
    }
}
