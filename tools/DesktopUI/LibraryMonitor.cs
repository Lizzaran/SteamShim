using SteamShim.DesktopUI;

namespace SteamShim.Launcher.ViewModels;

public sealed partial class LauncherViewModel
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly ProfileIndex index = new();
    private FileStamp observed;
    private int modeFilter;
    public string ResultCount =>
        VisibleGames.Count == Games.Count ? $"{Games.Count}" : $"{VisibleGames.Count}/{Games.Count}";
    public int ModeFilter
    {
        get => modeFilter;
        set
        {
            if (value is >= 0 and <= 2)
                Set(ref modeFilter, value, () => Filter(Selected));
        }
    }

    private void ClearFilters()
    {
        SearchText = "";
        ModeFilter = 0;
    }

    private void StopMonitoring(object? sender, EventArgs e)
    {
        owner.Closed -= StopMonitoring;
        CancelSearch();
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        try
        {
            await InitialLoad;
            await Task.Delay(350, token);
            while (!token.IsCancellationRequested)
            {
                if (!IsLoading && !confirming && owner.IsVisible && owner.IsEnabled && !LoadFailed)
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
    }

    internal async Task RefreshDetailsAsync(CancellationToken token)
    {
        var cards = Games;
        var stamp = await Task.Run(() => FileStamp.Read(library.LibraryPath), token);
        if (token.IsCancellationRequested || cards != Games || IsLoading || confirming)
            return;
        if (stamp != observed)
        {
            await ReloadAsync(Selected?.Record.Id);
            return;
        }
        if (activeSearch != null || cards.Count == 0)
            return;
        var details = await Task.Run(
            () =>
            {
                var rows = new CardDetails[cards.Count];
                var legacy = ProfileIndex.HasLegacyProfiles(library);
                for (int i = 0; i < cards.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var card = cards[i];
                    rows[i] = index.Read(library, card.Record, card.LibraryDetails, legacy);
                }
                return rows;
            },
            token
        );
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
        if (IsLoading || confirming)
            return;
        index.Clear();
        await ReloadAsync(Selected?.Record.Id);
        await SearchCompletion;
        if (!LoadFailed && !lifetime.IsCancellationRequested)
        {
            try
            {
                await RefreshDetailsAsync(lifetime.Token);
                Success("Library refreshed");
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                await dialogs.ShowError("Cannot refresh library", e.Message);
            }
        }
    }

    private void Success(string text) => DesktopWindow.Notify(owner, text);
}
