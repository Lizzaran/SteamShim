using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Store;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Shell.Views;

internal enum StoreTarget
{
    AppId,
    FakeAppId,
    Dlc,
}

public partial class StorePicker : Window
{
    private readonly StoreTarget target;
    private bool IsDlc => target == StoreTarget.Dlc;
    private string AppIdLabel => target == StoreTarget.FakeAppId ? "Fake App ID" : "Steam App ID";
    private readonly HashSet<uint> existing;
    private readonly StoreSearch store;
    private readonly CancellationTokenSource lifetime = new();
    private StoreChoice[] choices = [];
    private StoreChoice[] visible = [];
    private int duplicateCount;
    private bool selecting;
    private bool busy;
    private bool closed;
    private bool updating;

    public StorePicker()
        : this(StoreTarget.AppId, null, StoreSearch.Default) { }

    internal StorePicker(StoreTarget target, ProfileEditorViewModel? editor, StoreSearch store)
    {
        InitializeComponent();
        _ = new DesktopWindow(this);
        this.target = target;
        existing = IsDlc && editor != null ? editor.AddOns.ExistingIds() : [];
        this.store = store;
        Heading.Text = Title = IsDlc ? "Find DLC" : $"Find {AppIdLabel}";
        Query.PlaceholderText = IsDlc ? "DLC or game title, game App ID or DLC ID" : "Game name or App ID";
        Query.Text = target == StoreTarget.FakeAppId ? editor?.FakeAppId : editor?.AppId;
        StartView();
        Opened += (_, _) =>
        {
            Query.Focus();
            Query.SelectAll();
        };
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            lifetime.Dispose();
        };
    }

    internal void ApplySelection(ProfileEditorViewModel editor, StoreItem[]? results)
    {
        if (results is not { Length: > 0 })
            return;
        switch (target)
        {
            case StoreTarget.AppId:
                editor.AppId = results[0].IdText;
                break;
            case StoreTarget.FakeAppId:
                editor.FakeAppId = results[0].IdText;
                break;
            case StoreTarget.Dlc:
                editor.AddOns.AddFromCatalog(results);
                break;
        }
    }

    private void StartView()
    {
        selecting = false;
        FilterBar.IsVisible = DlcScroll.IsVisible = Apply.IsVisible = false;
        SearchBar.IsVisible = true;
        Section.Text = "Steam Store";
        Count.Text = "";
        Footer.Text = "Steam Store search uses this name or ID and your region.";
        Games.ItemsSource = null;
        Explain(
            IsDlc ? "Find DLC" : "Find a game",
            IsDlc
                ? "Search for a DLC by name or ID. Enter a game's full title or App ID for its DLC list."
                : "Search by title or App ID. Only games are shown."
        );
    }

    private void ShowGames(IReadOnlyList<StoreItem> hits)
    {
        Section.Text = "Games";
        Count.Text = $"{hits.Count} found";
        Footer.Text = $"Choose a game to fill in the {AppIdLabel} field.";
        Games.ItemsSource = hits;
        GameScroll.IsVisible = true;
        Empty.IsVisible = false;
    }

    private void Explain(string message, string hint)
    {
        GameScroll.IsVisible = DlcScroll.IsVisible = false;
        Message.Text = message;
        Hint.Text = hint;
        Empty.IsVisible = true;
    }

    private async Task LookupAsync(string query)
    {
        if (busy || closed || selecting)
            return;
        StartView();
        if (query.Length == 0)
        {
            Explain(
                "Enter a name or App ID",
                IsDlc ? "Try a DLC title or a game ID." : "Use a game title or its number in the Steam Store."
            );
            Query.Focus();
            return;
        }
        busy = true;
        Busy.IsVisible = true;
        SearchBar.IsEnabled = false;
        Section.Text = "Steam Store";
        Count.Text = "";
        Explain("Searching…", "Looking up public store information.");
        try
        {
            if (IsDlc)
            {
                var list = await store.SearchDlcAsync(query, lifetime.Token);
                if (closed)
                    return;
                if (list.Items.Count == 0)
                {
                    Explain("No public DLC found", "Try a DLC name, a full game title or a different ID.");
                    return;
                }
                choices = list
                    .Items.Select(row => new StoreChoice(row, !existing.Contains(row.Id), RefreshSelection))
                    .ToArray();
                duplicateCount = choices.Count(x => !x.Available);
                Section.Text = list.Title.Length > 0 ? list.Title : "DLC results";
                SearchBar.IsVisible = false;
                FilterBar.IsVisible = Apply.IsVisible = true;
                Filter.Text = "";
                selecting = true;
                UpdateFilter();
                Filter.Focus();
            }
            else
            {
                var found = await store.SearchGamesAsync(query, lifetime.Token);
                if (closed)
                    return;
                if (found.Count == 0)
                    Explain("No games found", "Try a different title or the App ID of the base game.");
                else
                {
                    ShowGames(found);
                    GameScroll.Offset = Vector.Zero;
                }
            }
        }
        catch (Exception e) when (StoreSearch.IsLookupError(e))
        {
            if (closed)
                return;
            DesktopInfo.Record("store", e);
            Explain(
                e is OperationCanceledException ? "Search timed out" : "Steam Store unavailable",
                "Try again or enter the details manually in the editor."
            );
        }
        finally
        {
            busy = false;
            if (!closed)
            {
                Busy.IsVisible = false;
                SearchBar.IsEnabled = true;
            }
        }
    }

    private async void OnQueryKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await LookupAsync(Query.Text?.Trim() ?? "");
    }

    private async void OnSearch(object? sender, RoutedEventArgs e) =>
        await LookupAsync(Query.Text?.Trim() ?? "");

    private void OnGame(object? sender, RoutedEventArgs e)
    {
        if (busy || IsDlc || sender is not Button { DataContext: StoreItem app })
            return;
        Close(new[] { app });
    }

    private void OnBack(object? sender, RoutedEventArgs e)
    {
        choices = visible = [];
        AddOns.ItemsSource = null;
        StartView();
        Query.Focus();
        Query.SelectAll();
    }

    private void OnFilter(object? sender, TextChangedEventArgs e)
    {
        if (selecting)
            UpdateFilter();
    }

    private void UpdateFilter()
    {
        var words = StoreSearch.FilterWords(Filter.Text ?? "");
        visible =
            words.Length == 0
                ? choices
                : choices.Where(row => StoreSearch.Matches(row.Item, words)).ToArray();
        AddOns.ItemsSource = visible;
        DlcScroll.Offset = Vector.Zero;
        DlcScroll.IsVisible = visible.Length != 0;
        Empty.IsVisible = false;
        if (visible.Length == 0)
            Explain("No matching DLC", "Try a different name or ID.");
        Count.Text = $"{visible.Length} of {choices.Length}";
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        if (updating)
            return;
        int n = choices.Count(x => x.Chosen);
        Apply.IsEnabled = n > 0;
        Apply.Content = n > 0 ? $"Add selected ({n})" : "Add selected";
        SelectAll.IsEnabled = visible.Any(x => x.Available);
        SelectAll.Content = visible.Any(x => x.Available && !x.Chosen) ? "Select visible" : "Clear visible";
        Footer.Text = $"{n} selected   ·   {duplicateCount} already in profile";
    }

    private void OnSelectVisible(object? sender, RoutedEventArgs e)
    {
        updating = true;
        bool select = visible.Any(x => x.Available && !x.Chosen);
        foreach (var row in visible)
            row.Chosen = select;
        updating = false;
        RefreshSelection();
    }

    private void OnApply(object? sender, RoutedEventArgs e)
    {
        var items = choices.Where(x => x.Available && x.Chosen).Select(x => x.Item).ToArray();
        if (items.Length > 0)
            Close(items);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
