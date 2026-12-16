using SteamShim.Launcher.Library;
using SteamShim.Launcher.Views;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Store;

namespace SteamShim.Launcher.ViewModels;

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
