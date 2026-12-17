using SteamShim.Shell.Desktop;

namespace SteamShim.Launcher.ViewModels;

public sealed partial class LauncherViewModel
{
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
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        try
        {
            await InitialLoad;
            await Task.Delay(350, token);
            while (!token.IsCancellationRequested)
            {
                if (!IsLoading && !confirming && owner.IsVisible && owner.IsEnabled)
                {
                    try
                    {
                        await RefreshDetailsAsync(token);
                    }
                    catch (Exception error)
                        when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        DesktopInfo.Record("monitor", error);
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            DesktopInfo.Record("monitor", error);
        }
    }

    internal async Task RefreshDetailsAsync(CancellationToken token)
    {
        var cards = Games;
        if (session.Stopping)
            return;
        var changed = await session.LibraryChangedAsync(token);
        if (token.IsCancellationRequested || cards != Games || IsLoading || confirming)
            return;
        if (changed)
        {
            await ReloadAsync(Selected?.Record.Id);
            return;
        }
        if (activeSearch != null || cards.Count == 0)
            return;
        var details = await session.ReadDetailsAsync(cards, token);
        if (
            token.IsCancellationRequested
            || cards != Games
            || IsLoading
            || confirming
            || activeSearch != null
            || !owner.IsEnabled
        )
            return;
        for (int i = 0; i < cards.Count; i++)
            cards[i].ApplyDetails(details[i]);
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
