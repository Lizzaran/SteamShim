using Avalonia.Controls;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.Views;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Profiles;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.ViewModels;

public sealed partial class LauncherViewModel : ObservableObject
{
    private readonly Window owner;
    private readonly GameLibrary library;
    private readonly EditorDialogs dialogs;
    private readonly LibrarySession session;
    private readonly DesktopWindow placement;
    private LibrarySort sortOrder;
    private string? launchStatus;
    private string search = "";
    private CancellationTokenSource? activeSearch;
    private bool applyingSearchResults;
    internal Task SearchCompletion { get; private set; } = Task.CompletedTask;
    private GameCardViewModel? selected;

    // An empty search result temporarily clears the ListBox selection.
    private long? lastSelectedId;
    private string? loadError;
    private bool canRestore;
    private bool confirming;
    private bool loading;
    private readonly Queue<long> playRequests = new();
    private bool processingPlayRequests;
    public Task InitialLoad { get; }
    public bool IsLoading
    {
        get => loading;
        private set => Set(ref loading, value, () =>
            {
                Raise(nameof(Status));
                Raise(nameof(ShowWelcome));
            });
    }
    public bool ShowWelcome => !IsLoading && !LoadFailed;
    internal string LibraryFolder => Path.GetDirectoryName(library.LibraryPath)!;

    public IReadOnlyList<GameCardViewModel> Games { get; private set; } = [];
    public IReadOnlyList<GameCardViewModel> VisibleGames { get; private set; } = [];
    public int SortIndex
    {
        get => (int)sortOrder;
        set
        {
            var order = (LibrarySort)value;
            if (!Enum.IsDefined(order) || !Set(ref sortOrder, order))
                return;
            placement.SortOrder = order.ToString();
            Games = order.Apply(Games);
            Raise(nameof(Games));
            ShowMatches(Selected, search.Trim());
        }
    }

    public GameAbout About { get; }
    public GameCardViewModel? Selected
    {
        get => selected;
        set => Set(ref selected, value, () =>
            {
                if (value != null)
                    lastSelectedId = value.Record.Id;
                Raise(nameof(HasSelection));
                About.Select(value);
                _ = session.SelectAsync(applyingSearchResults ? null : value);
            });
    }
    public string SearchText
    {
        get => search;
        set => Set(ref search, value ?? "", () => Filter(Selected));
    }
    public bool HasGames => Games.Count > 0;
    public bool HasSearch => search.Length > 0;
    public bool NoMatches => HasGames && VisibleGames.Count == 0;
    public string EmptySearchText =>
        activeSearch != null ? "Searching profiles in game folders…"
        : FavoritesOnly && !HasLocationFilter && !HasSearch ? "No favorites yet"
        : "No matching games";
    public bool HasSelection => Selected != null;
    public bool LoadFailed => loadError != null;
    public bool CanRestore => canRestore;
    public string RecoveryHint =>
        canRestore
            ? "A previous version is available. Check the game count before restoring. Any damaged file will be kept."
            : "Resolve the issue below, then try again. Your saved library has been left unchanged.";
    public string Status =>
        launchStatus
        ?? (IsLoading ? "Loading library…" : loadError ?? "Library changes are saved automatically.");
    public RelayCommand ClearSearchCommand { get; }
    public RelayCommand ClearFiltersCommand { get; }
    public RelayCommand OpenEditorCommand { get; }
    public RelayCommand RetryCommand { get; }
    public RelayCommand RestoreCommand { get; }
    public RelayCommand AddCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand PlayCommand { get; }
    public RelayCommand FavoriteCommand { get; }
    public RelayCommand ChangeModeCommand { get; }

    public LauncherViewModel(Window window, GameLibrary library)
    {
        owner = window;
        this.library = library;
        session = new LibrarySession(owner, library);
        About = new GameAbout(session.Token, DesktopInfo.LogToDisk ? GameAbout.Store : null);
        owner.Closed += StopMonitoring;
        dialogs = new EditorDialogs(owner);
        ClearSearchCommand = new RelayCommand(() => SearchText = "");
        ClearFiltersCommand = new RelayCommand(ClearFilters);
        RetryCommand = RelayCommand.Async(() => ReloadAsync());
        RestoreCommand = RelayCommand.Async(RestoreAsync);
        OpenEditorCommand = RelayCommand.Async(file => ShowEditor(null, file as string));
        EditCommand = RelayCommand.Async(async () =>
        {
            if (Selected is { } card)
                await ShowEditor(card);
        });
        PlayCommand = RelayCommand.Async(async () =>
        {
            if (Selected is { } card)
                await PlayAsync(card);
        });
        AddCommand = RelayCommand.Async(PickFolderAsync);
        FavoriteCommand = RelayCommand.Async(async () =>
        {
            if (Selected is { } card)
                await ToggleFavoriteAsync(card);
        });
        ChangeModeCommand = RelayCommand.Async(async choice =>
        {
            if (Selected is { } card && choice is string mode)
                await ConfirmModeChangeAsync(card, mode);
        });
        placement = new DesktopWindow(window, "launcher", () => lastSelectedId);
        lastSelectedId = placement.SelectedId;
        sortOrder = LibraryOrdering.Restore(placement.SortOrder);
        InitialLoad = ReloadAsync(lastSelectedId);
        _ = MonitorAsync(session.Token);
    }

    private async Task ConfirmModeChangeAsync(GameCardViewModel card, string mode)
    {
        if (
            confirming
            || mode is not ("Managed" or "Standalone")
            || card.IsStandalone == (mode == "Standalone")
        )
            return;
        confirming = true;
        try
        {
            var toStandalone = mode == "Standalone";
            var bundleFolder = GameRunner.DefaultBundleFolder();
            var applyMove = await ReadAsync(() =>
                GameProfiles.PrepareMove(library, card.Record, toStandalone, bundleFolder)
            );
            var details = toStandalone
                ? "The profile will move from library.json to SteamShim.ini in the game folder. The SteamShim runtime files (loader, shim, overlay and configurator) will be copied there as well. Any existing INI will be backed up and replaced."
                : "SteamShim.ini will be backed up. After the profile has been saved and verified in library.json, the INI and the SteamShim runtime files (loader, shim, overlay and configurator) will be removed from the game folder.";
            var destination = toStandalone ? "in the game folder" : "in the library";
            if (
                !await dialogs.Confirm(
                    "Move game settings",
                    $"Save settings for “{card.Title}” {destination}?\n\n{details}",
                    "Move settings",
                    "Cancel"
                )
            )
                return;

            await WriteAsync(() =>
            {
                applyMove();
                return true;
            });
            session.Index.Forget(card.Record.Folder);
            ModeFilter = 0;
            await ReloadAsync(card.Record.Id);
            Success($"Settings saved {destination}");
        }
        catch (Exception e)
        {
            await ReloadAsync(card.Record.Id);
            await DesktopInfo.ReportAsync(
                dialogs,
                "profile-move",
                "Could not move game settings",
                e,
                session.Token
            );
        }
        finally
        {
            confirming = false;
        }
    }

    internal async Task<GameCardViewModel?> ReloadAsync(long? preferredId = null)
    {
        if (session.Stopping || IsLoading)
            return null;
        CancelSearch();
        _ = session.SelectAsync(null);
        canRestore = false;
        try
        {
            var loaded = await BusyAsync(session.LoadAsync);
            Games = sortOrder.Apply(loaded);
            loadError = null;
        }
        catch (Exception e)
        {
            if (session.Stopping)
                return null;
            DesktopInfo.Record("library-load", e);
            Games = [];
            loadError = e.Message;
            canRestore = e is InvalidDataException && library.HasBackup;
        }
        Raise(nameof(ShowWelcome));
        Raise(nameof(Games));
        Raise(nameof(HasGames));
        Raise(nameof(LoadFailed));
        Raise(nameof(CanRestore));
        Raise(nameof(RecoveryHint));
        Raise(nameof(Status));
        if (!LoadFailed && lastSelectedId.HasValue && !Games.Any(g => g.Record.Id == lastSelectedId))
            lastSelectedId = null;
        var preferred = Games.FirstOrDefault(g => g.Record.Id == (preferredId ?? lastSelectedId));
        Filter(preferred);
        return preferred;
    }

    /// <summary>
    /// Queues a launch requested by a desktop shortcut or another launcher
    /// invocation. The request is resolved against the current library and
    /// profile mode when this window reaches it.
    /// </summary>
    internal void RequestPlay(long gameId)
    {
        if (session.Stopping)
            return;
        playRequests.Enqueue(gameId);
        if (!processingPlayRequests)
            _ = ProcessPlayRequestsAsync();
    }

    private async Task ProcessPlayRequestsAsync()
    {
        processingPlayRequests = true;
        try
        {
            await InitialLoad;
            while (!session.Stopping && playRequests.Count > 0)
            {
                var gameId = playRequests.Dequeue();
                while (!session.Stopping && (IsLoading || confirming))
                    await Task.Delay(100, session.Token);
                if (session.Stopping)
                    return;

                ClearFilters();
                var card = await ReloadAsync(gameId);
                if (card == null)
                {
                    await DesktopInfo.ReportAsync(
                        dialogs,
                        "shortcut-launch",
                        "Cannot launch game",
                        LoadFailed
                            ? new InvalidDataException(loadError ?? "The library could not be loaded.")
                            : new InvalidOperationException("This game is no longer in the library."),
                        session.Token
                    );
                    continue;
                }
                await PlayAsync(card);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            DesktopInfo.Record("shortcut-launch", error);
        }
        finally
        {
            processingPlayRequests = false;
        }
    }

    private Task<T> WriteAsync<T>(Func<T> work) => BusyAsync(() => session.WriteAsync(work));

    private Task<T> ReadAsync<T>(Func<T> work) => BusyAsync(() => session.ReadAsync(work));

    private async Task<T> BusyAsync<T>(Func<Task<T>> work)
    {
        IsLoading = true;
        try
        {
            var result = await work();
            session.Token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            if (!session.Stopping)
                IsLoading = false;
        }
    }

    private async Task RestoreAsync()
    {
        if (!CanRestore || confirming)
            return;
        confirming = true;
        try
        {
            var backup = await ReadAsync(library.PreviewPrevious);
            var count = backup.Count == 1 ? "1 game" : $"{backup.Count} games";
            if (
                !await dialogs.Confirm(
                    "Restore library",
                    $"Restore {count} from the previous library.json?\n\nAny damaged library will be kept as a separate file. Changes after the backup will not appear in the restored library.",
                    "Restore",
                    "Cancel"
                )
            )
                return;
            await WriteAsync(() => library.RestorePrevious(backup));
            ClearFilters();
            await ReloadAsync();
        }
        catch (Exception e)
        {
            await ReloadAsync();
            await DesktopInfo.ReportAsync(
                dialogs,
                "library-restore",
                "Cannot restore library",
                e,
                session.Token
            );
        }
        finally
        {
            confirming = false;
        }
    }

    private async Task PickFolderAsync()
    {
        try
        {
            if (await dialogs.PickDirectory("Choose a game folder") is string folder)
                await ShowAddWizardAsync(folder);
        }
        catch (Exception e)
        {
            await ReloadAsync(Selected?.Record.Id);
            await DesktopInfo.ReportAsync(dialogs, "library-add", "Cannot add game", e, session.Token);
        }
    }

    /// <summary>
    /// The primary add flow: a selected folder opens the wizard with the
    /// automatic analysis already running. An already-known folder is only
    /// selected so it cannot be added twice.
    /// </summary>
    private async Task ShowAddWizardAsync(string folder)
    {
        if (IsLoading)
            return;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var known = await ReadAsync(() => library.FindByFolder(path, refresh: true));
        if (known is not null)
        {
            ClearFilters();
            if (await ReloadAsync(known.Id) != null)
                Success("Game already in library - selected");
            return;
        }

        var dialog = new AddGameWindow(path);
        await dialog.ShowDialog(owner);
        if (dialog.Candidate is not { } candidate)
            return;

        var id = await WriteAsync(() => library.Insert(candidate));
        ClearFilters();
        if (await ReloadAsync(id) != null)
            Success("Game added with automatic settings");
    }

    private (long Id, bool Added) AddOrSelect(DirectoryInfo folder, bool refresh)
    {
        var path = Path.TrimEndingDirectorySeparator(folder.FullName);
        if (library.FindByFolder(path, refresh) is { } known)
            return (known.Id, false);
        // Drag-and-drop adds the folder immediately; the same analysis that
        // powers the wizard fills executable, engine and AppID without making
        // the user open the dialog first. A folder without a usable
        // executable still becomes an editable bare entry.
        GameRecord record;
        try
        {
            record = GameAutoConfig.Analyze(path).Record;
        }
        catch (Exception error)
            when (error
                    is InvalidOperationException
                        or IOException
                        or InvalidDataException
                        or UnauthorizedAccessException
                        or NotSupportedException
                        or System.Text.DecoderFallbackException
            )
        {
            record = new GameRecord
            {
                Title = folder.Name,
                Folder = path,
                Arch = "",
            };
        }

        var id = library.Insert(record);
        return (id, true);
    }

    internal async Task AddFolderAsync(string path)
    {
        var folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        var (id, _) = await WriteAsync(() => AddOrSelect(folder, refresh: true));
        ClearFilters();
        if (await ReloadAsync(id) != null)
            Success("Game selected");
    }

    internal async Task RemoveAsync(GameCardViewModel card)
    {
        if (confirming || !Games.Contains(card))
            return;
        var confirmed = card.Record.Copy();
        confirming = true;
        try
        {
            if (
                !await dialogs.Confirm(
                    "Remove from library",
                    $"Remove “{card.Title}” from the library?\n\nThe game folder and its files will stay on this computer.",
                    "Remove",
                    "Cancel"
                )
            )
                return;
            await WriteAsync(() =>
            {
                library.Delete(confirmed);
                return true;
            });
            await ReloadAsync();
            if (!HasGames)
                ClearFilters();
            Success("Removed from library");
        }
        catch (Exception e)
        {
            await ReloadAsync(card.Record.Id);
            await DesktopInfo.ReportAsync(dialogs, "library-remove", "Cannot remove game", e, session.Token);
        }
        finally
        {
            confirming = false;
        }
    }

    private void Filter(GameCardViewModel? preferred)
    {
        CancelSearch();
        if (session.Stopping)
            return;
        var term = search.Trim();
        if (
            ModeFilter != 1
            && term.Length > 0
            && Games.Any(g => g.IsStandalone && (!FavoritesOnly || g.IsFavorite))
        )
            activeSearch = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        Raise(nameof(EmptySearchText));
        ShowMatches(preferred, term);
        if (activeSearch is { } request)
            SearchCompletion = SearchProfilesAsync(Games, term, request, preferred);
    }

    private void CancelSearch()
    {
        activeSearch?.Cancel();
        activeSearch = null;
        SearchCompletion = Task.CompletedTask;
    }

    // Show title and folder matches immediately. Read INIs only after the user pauses typing.
    private async Task SearchProfilesAsync(
        IReadOnlyList<GameCardViewModel> cards,
        string term,
        CancellationTokenSource request,
        GameCardViewModel? preferred
    )
    {
        var token = request.Token;
        var initial = Selected;
        var onlyPinned = FavoritesOnly;
        try
        {
            await Task.Delay(180, token);
            var results = await Task.Run(
                () =>
                {
                    var rows = new List<(GameCardViewModel Card, CardDetails Details)>();
                    foreach (var card in cards)
                    {
                        token.ThrowIfCancellationRequested();
                        if (card.IsStandalone && (!onlyPinned || card.IsFavorite))
                            rows.Add((card, session.Index.Read(library, card.Record)));
                    }
                    return rows;
                },
                token
            );
            if (token.IsCancellationRequested)
                return;
            foreach (var row in results)
                row.Card.ApplyDetails(row.Details);
            // Automatic selection already has fresh details from this pass.
            applyingSearchResults = true;
            // A reload cannot match a standalone executable until its INI has been read.
            // Keep a newer user selection if they picked a different item in the meantime.
            ShowMatches(Selected == initial ? preferred ?? Selected : Selected, term);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            applyingSearchResults = false;
            if (activeSearch == request && !session.Stopping)
            {
                activeSearch = null;
                Raise(nameof(EmptySearchText));
            }
            request.Dispose();
        }
    }

    private void ShowMatches(GameCardViewModel? preferred, string term)
    {
        var matches =
            term.Length == 0 && !HasLocationFilter && !FavoritesOnly
                ? Games
                : Games
                    .Where(g =>
                        (!FavoritesOnly || g.IsFavorite)
                        && (!HasLocationFilter || g.IsStandalone == (ModeFilter == 2))
                        && (
                            term.Length == 0
                            || g.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                            || g.Record.Folder.Contains(term, StringComparison.OrdinalIgnoreCase)
                            || g.ExeName.Contains(term, StringComparison.OrdinalIgnoreCase)
                            || g.AppIdText.Contains(term, StringComparison.OrdinalIgnoreCase)
                        )
                    )
                    .ToArray();
        if (!VisibleGames.SequenceEqual(matches))
        {
            VisibleGames = matches;
            Raise(nameof(VisibleGames));
        }
        Raise(nameof(ResultCount));
        Raise(nameof(HasSearch));
        Raise(nameof(NoMatches));
        if (preferred == null && lastSelectedId.HasValue)
            preferred = VisibleGames.FirstOrDefault(g => g.Record.Id == lastSelectedId);
        Selected =
            preferred != null && VisibleGames.Contains(preferred) ? preferred : VisibleGames.FirstOrDefault();
    }

    private async Task ShowEditor(GameCardViewModel? card, string? file = null)
    {
        try
        {
            Profile profile;
            if (card == null)
            {
                file ??= await dialogs.PickOpenFile("Open profile", "Profiles", "*.ini", "*.json");
                if (file == null)
                    return;
                profile = await ReadAsync(() => Profile.Open(file));
            }
            else
            {
                // Refresh the mode and folder, but never open the next game if this one was removed.
                card = await ReloadAsync(card.Record.Id);
                if (LoadFailed)
                    return;
                if (card == null)
                    throw new InvalidOperationException("This game is no longer in the library.");
                profile = await ReadAsync(() => GameProfiles.ForGame(card.Record, library));
            }
            var editor = new ProfileEditorViewModel(profile);
            await new ProfileEditorWindow(editor).ShowDialog(owner);
            if (card != null)
            {
                if (card.IsStandalone)
                    session.Index.Forget(card.Record.Folder);
                await ReloadAsync(card.Record.Id);
            }
        }
        catch (Exception e)
        {
            await DesktopInfo.ReportAsync(dialogs, "profile-edit", "Cannot open profile", e, session.Token);
        }
    }
}
