using SteamShim.Launcher.Library;
using SteamShim.Shell.Desktop;

namespace SteamShim.Launcher.ViewModels;

public sealed partial class LauncherViewModel
{
    private readonly LibraryMonitor monitor = new();
    internal static IReadOnlyList<string> Locations { get; } =
    ["All locations", "In library", "In game folder"];
    private int modeFilter;
    private bool favoritesOnly;
    public string ResultCount =>
        VisibleGames.Count == Games.Count ? $"{Games.Count}" : $"{VisibleGames.Count}/{Games.Count}";
    public bool FavoritesOnly
    {
        get => favoritesOnly;
        set => Set(ref favoritesOnly, value, () => Filter(Selected));
    }
    public bool HasLocationFilter => ModeFilter != 0;
    public string LocationLabel => Locations[ModeFilter];
    public int ModeFilter
    {
        get => modeFilter;
        set
        {
            if (value < 0 || value >= Locations.Count || !Set(ref modeFilter, value))
                return;
            Raise(nameof(HasLocationFilter));
            Raise(nameof(LocationLabel));
            Filter(Selected);
        }
    }

    private void ClearFilters()
    {
        SearchText = "";
        ModeFilter = 0;
        FavoritesOnly = false;
    }

    private void StopMonitoring(object? sender, EventArgs e)
    {
        owner.Closed -= StopMonitoring;
        CancelSearch();
        session.Dispose();
        monitor.Dispose();
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        try
        {
            await InitialLoad;
            monitor.RequestFull();
            while (!token.IsCancellationRequested)
            {
                var changes = await monitor.NextAsync(token);
                // Retain pending events while a dialog, edit or search owns the UI.
                while (
                    IsLoading || confirming || activeSearch != null || !owner.IsVisible || !owner.IsEnabled
                )
                    await Task.Delay(300, token);
                try
                {
                    if (changes.Full || changes.Folders)
                    {
                        var cards = Games;
                        await session.ReadAsync(() =>
                        {
                            monitor.Configure(library.LibraryPath, cards.Select(c => c.Record), token);
                            return true;
                        });
                        if (cards != Games)
                        {
                            monitor.RequestFull();
                            continue;
                        }
                    }
                    await RefreshDetailsAsync(token, changes);
                }
                catch (Exception error)
                    when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    DesktopInfo.Record("monitor", error);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            DesktopInfo.Record("monitor", error);
        }
    }

    internal async Task RefreshDetailsAsync(CancellationToken token, LibraryChanges? changes = null)
    {
        var cards = Games;
        if (session.Stopping)
            return;
        var full = changes == null || changes.Full;
        var changed = (full || changes!.Library) && await session.LibraryChangedAsync(token);
        bool Stale() => cards != Games || IsLoading || confirming || activeSearch != null || !owner.IsEnabled;
        if (token.IsCancellationRequested)
            return;
        if (Stale())
        {
            monitor.RequestFull();
            return;
        }
        if (changed)
        {
            await ReloadAsync(Selected?.Record.Id);
            return;
        }
        var affected = full ? cards : cards.Where(c => changes!.Games.Contains(c.Record.Id)).ToArray();
        if (affected.Count == 0)
            return;
        var details = await session.ReadDetailsAsync(affected, token);
        if (token.IsCancellationRequested)
            return;
        if (Stale())
        {
            monitor.RequestFull();
            return;
        }
        for (int i = 0; i < affected.Count; i++)
            affected[i].ApplyDetails(details[i]);
        if (HasSearch)
            ShowMatches(Selected, SearchText.Trim());
    }

    internal async Task RefreshAsync()
    {
        if (session.Stopping || IsLoading || confirming)
            return;
        session.Index.Clear();
        await ReloadAsync(Selected?.Record.Id);
        await SearchCompletion;
        if (!LoadFailed && !session.Stopping)
        {
            try
            {
                await RefreshDetailsAsync(session.Token);
                Success("Library refreshed");
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                await DesktopInfo.ReportAsync(
                    dialogs,
                    "library-refresh",
                    "Cannot refresh library",
                    e,
                    session.Token
                );
            }
        }
    }

    private void Success(string text)
    {
        if (!session.Stopping)
            DesktopWindow.Notify(owner, text);
    }
}
