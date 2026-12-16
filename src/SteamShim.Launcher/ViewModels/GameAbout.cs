using System.ComponentModel;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Store;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Launcher.ViewModels;

public sealed class GameAbout : ObservableObject
{
    internal static GameInfoStore Store { get; } =
        new(
            PublicStoreClient.CreateClient(),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SteamShim",
                "Metadata"
            )
        );
    private readonly CancellationToken stopping;
    private readonly GameInfoStore? store;
    private GameCardViewModel? card;
    private CancellationTokenSource? active;
    private uint id;
    private GameInfo? info;
    private bool loadingFromSteam;
    internal Task LoadCompletion { get; private set; } = Task.CompletedTask;

    internal GameAbout(CancellationToken stopping, GameInfoStore? store)
    {
        this.stopping = stopping;
        this.store = store;
    }

    public bool HasId => id > 0;
    public Uri? StoreUrl => HasId ? new($"https://store.steampowered.com/app/{id}/") : null;
    public Uri? CommunityUrl => HasId ? new($"https://steamcommunity.com/app/{id}/") : null;
    public Uri? GuidesUrl => HasId ? new($"https://steamcommunity.com/app/{id}/guides/") : null;
    public Uri? DatabaseUrl => HasId ? new($"https://steamdb.info/app/{id}/") : null;
    public string[] Tags => info?.Tags ?? [];
    public string Description =>
        info?.Description
        ?? (
            !HasId ? "Add a Steam App ID in Settings to see the description, tags and links."
            : loadingFromSteam ? "Loading game information…"
            : active != null ? ""
            : "No description available."
        );

    internal void Select(GameCardViewModel? selected)
    {
        if (card != null)
            card.PropertyChanged -= DetailsChanged;
        card = selected;
        if (card != null)
            card.PropertyChanged += DetailsChanged;
        UpdateId();
    }

    private void DetailsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GameCardViewModel.AppIdText))
            UpdateId();
    }

    private void UpdateId()
    {
        StoreSearch.IsId(card?.AppIdText ?? "", out var next);
        if (next == id)
            return;
        active?.Cancel();
        active = null;
        loadingFromSteam = false;
        info = null;
        id = next;
        LoadCompletion =
            HasId && store != null && !stopping.IsCancellationRequested
                ? LoadAsync(id, store)
                : Task.CompletedTask;
        RaiseAll();
    }

    private async Task LoadAsync(uint key, GameInfoStore source)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        active = request;
        var token = request.Token;
        try
        {
            var cached = await source.ReadCachedAsync(key, token);
            token.ThrowIfCancellationRequested();
            if (cached != null)
            {
                info = cached.Info;
                if (cached.IsFresh)
                    return;
                // Keep stale text and tags visible while Steam is contacted.
                Raise(nameof(Description));
                Raise(nameof(Tags));
            }

            // Debounce network requests only. A disk or memory hit never shows a loading label.
            await Task.Delay(150, token);
            token.ThrowIfCancellationRequested();
            if (info == null)
            {
                loadingFromSteam = true;
                Raise(nameof(Description));
            }
            var result = await Task.Run(() => source.FetchAsync(key, cached?.Info, token), token);
            if (!token.IsCancellationRequested)
                info = result.Info;
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            DesktopInfo.Record("game-info", e);
        }
        finally
        {
            if (active == request)
            {
                active = null;
                loadingFromSteam = false;
                Raise(nameof(Description));
                Raise(nameof(Tags));
            }
        }
    }

    internal async Task<int> RefreshAsync(uint key)
    {
        if (store == null || key == 0)
            return 0;
        if (key == id)
            active?.Cancel();
        var result = await Task.Run(() => store.LoadAsync(key, stopping, refresh: true), stopping);
        if (!stopping.IsCancellationRequested && id == key && result.Info != null)
        {
            active?.Cancel();
            info = result.Info;
            Raise(nameof(Description));
            Raise(nameof(Tags));
        }
        return result.Updated;
    }
}
