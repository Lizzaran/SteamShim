using SteamShim.Launcher.Library;
using SteamShim.Launcher.Views;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Store;

namespace SteamShim.Launcher.ViewModels;

public sealed partial class LauncherViewModel
{
    internal async Task PlayAsync(GameCardViewModel card)
    {
        if (confirming || IsLoading || !Games.Contains(card))
            return;
        try
        {
            var launched = await WriteAsync(() =>
            {
                var game = library.LoadGames().FirstOrDefault(entry => entry.Id == card.Record.Id)
                    ?? throw new InvalidOperationException("This game is no longer in the library.");
                if (!Directory.Exists(game.Folder))
                    throw new DirectoryNotFoundException($"The game folder is missing.\n\n{game.Folder}");

                var standalone = GameProfiles.UsesGameIni(game);
                var launch = GameProfiles.ForLaunch(game, library);
                if (!standalone && string.IsNullOrWhiteSpace(launch.Exe))
                    throw new InvalidOperationException(
                        "No game executable is configured. Choose the executable in the Configurator first."
                    );

                // The loader may correct the standalone [Loader] Exe value and
                // thereby change the receipt of the game INI. Persist that
                // change while the write operation still owns the library.
                var loaderFolder = standalone ? launch.Folder : GameRunner.DefaultBundleFolder();
                var startedAt = DateTime.UtcNow;
                using var process = standalone
                    ? GameRunner.LaunchStandalone(launch)
                    : GameRunner.LaunchManaged(launch, loaderFolder);
                if (standalone && !GameProfiles.SameReceipts(launch.FileHashes, game.FileHashes))
                {
                    game.FileHashes = launch.FileHashes is null
                        ? null
                        : new Dictionary<string, string>(launch.FileHashes, StringComparer.OrdinalIgnoreCase);
                    library.Update(game);
                }
                library.MarkPlayed(game.Id);
                return (
                    Id: process.Id,
                    StartedAt: startedAt,
                    Folder: launch.Folder,
                    Exe: launch.Exe,
                    LoaderPath: Path.Combine(loaderFolder, "SteamShim.Loader.exe")
                );
            });
            await ReloadAsync(card.Record.Id);
            _ = GameWindowActivator.ActivateAsync(
                launched.Folder,
                launched.Exe,
                launched.StartedAt,
                owner.TryGetPlatformHandle()?.Handle ?? 0,
                launched.LoaderPath,
                session.Token
            );
            Success($"Game launched · PID {launched.Id}");
        }
        catch (Exception error)
        {
            if (session.Stopping)
                return;
            await ReloadAsync(card.Record.Id);
            await DesktopInfo.ReportAsync(dialogs, "game-launch", "Cannot launch game", error, session.Token);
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
