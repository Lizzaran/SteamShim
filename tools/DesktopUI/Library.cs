using Avalonia.Controls;
using Avalonia.Input;
using SteamShim.DesktopUI;
using SteamShim.Launcher.Views;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.ViewModels
{
    public sealed partial class LauncherViewModel : ObservableObject
    {
        private readonly Window owner;
        private readonly GameLibrary library;
        private readonly EditorDialogs dialogs;
        private readonly LibrarySession session;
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

        public IReadOnlyList<GameCardViewModel> Games { get; private set; } = [];
        public IReadOnlyList<GameCardViewModel> VisibleGames { get; private set; } = [];
        public GameCardViewModel? Selected
        {
            get => selected;
            set => Set(ref selected, value, () =>
                {
                    if (value != null)
                        lastSelectedId = value.Record.Id;
                    Raise(nameof(HasSelection));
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
            activeSearch == null ? "No matching games" : "Searching standalone profiles…";
        public bool HasSelection => Selected != null;
        public bool LoadFailed => loadError != null;
        public bool CanRestore => canRestore;
        public string RecoveryHint =>
            canRestore
                ? "A previous version is available. Check the game count before restoring. Any damaged file will be kept."
                : "Resolve the issue below, then try again. Your saved library has been left unchanged.";
        public string Status =>
            IsLoading
                ? "Loading library…"
                : loadError
                    ?? "Library changes are saved automatically. Game launch and installation are unavailable.";
        public RelayCommand ClearSearchCommand { get; }
        public RelayCommand ClearFiltersCommand { get; }
        public RelayCommand OpenEditorCommand { get; }
        public RelayCommand RetryCommand { get; }
        public RelayCommand RestoreCommand { get; }
        public RelayCommand AddCommand { get; }
        public RelayCommand EditCommand { get; }
        public RelayCommand ChangeModeCommand { get; }

        public LauncherViewModel(Window window, GameLibrary library)
        {
            owner = window;
            this.library = library;
            session = new LibrarySession(owner, library);
            owner.Closed += StopMonitoring;
            dialogs = new EditorDialogs(owner);
            ClearSearchCommand = new RelayCommand(() => SearchText = "");
            ClearFiltersCommand = new RelayCommand(ClearFilters);
            RetryCommand = new RelayCommand(async () => await ReloadAsync());
            RestoreCommand = new RelayCommand(async () => await RestoreAsync());
            OpenEditorCommand = new RelayCommand(async () => await ShowEditor(null));
            EditCommand = new RelayCommand(async () =>
            {
                if (Selected is { } card)
                    await ShowEditor(card);
            });
            AddCommand = new RelayCommand(async () => await PickFolderAsync());
            ChangeModeCommand = new RelayCommand(async choice =>
            {
                if (Selected is { } card && choice is string mode)
                    await ConfirmModeChangeAsync(card, mode);
            });
            var placement = new DesktopWindow(window, "launcher", () => lastSelectedId);
            lastSelectedId = placement.SelectedId;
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
                var details = toStandalone
                    ? "The profile will move from library.json to SteamShim.ini in the game folder. Any existing INI will be backed up and replaced."
                    : "SteamShim.ini will be backed up. After the profile has been saved and verified in library.json, the INI will be removed from the game folder.";
                if (
                    !await dialogs.Confirm(
                        "Change settings mode",
                        $"Switch “{card.Title}” to {mode}?\n\n{details}",
                        "Change",
                        "Cancel"
                    )
                )
                    return;

                await WriteAsync(() =>
                {
                    Profile.MoveSettings(library, card.Record, toStandalone);
                    return true;
                });
                session.Index.Forget(card.Record.Folder);
                ModeFilter = 0;
                await ReloadAsync(card.Record.Id);
                Success("Settings moved to " + mode);
            }
            catch (Exception e)
            {
                await ReloadAsync(card.Record.Id);
                await DesktopInfo.ReportAsync(
                    dialogs,
                    "profile-move",
                    "Could not change settings mode",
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
                Games = await BusyAsync(session.LoadAsync);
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
                    await AddFolderAsync(folder);
            }
            catch (Exception e)
            {
                await ReloadAsync(Selected?.Record.Id);
                await DesktopInfo.ReportAsync(dialogs, "library-add", "Cannot add game", e, session.Token);
            }
        }

        private (long Id, bool Added) AddOrSelect(DirectoryInfo folder, bool refresh)
        {
            var path = Path.TrimEndingDirectorySeparator(folder.FullName);
            if (library.FindByFolder(path, refresh) is { } known)
                return (known.Id, false);
            var id = library.Insert(
                new GameRecord
                {
                    Title = folder.Name,
                    Folder = path,
                    Arch = "",
                }
            );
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
                    library.Delete(card.Record.Id);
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
                await DesktopInfo.ReportAsync(
                    dialogs,
                    "library-remove",
                    "Cannot remove game",
                    e,
                    session.Token
                );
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
            if (ModeFilter != 1 && term.Length > 0 && Games.Any(g => g.IsStandalone))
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
                            if (card.IsStandalone)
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
                term.Length == 0 && ModeFilter == 0
                    ? Games
                    : Games
                        .Where(g =>
                            (ModeFilter == 0 || g.IsStandalone == (ModeFilter == 2))
                            && (
                                g.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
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
                preferred != null && VisibleGames.Contains(preferred)
                    ? preferred
                    : VisibleGames.FirstOrDefault();
        }

        private async Task ShowEditor(GameCardViewModel? card)
        {
            try
            {
                if (card != null)
                {
                    // Refresh the mode and folder, but never open the next game if this one was removed.
                    card = await ReloadAsync(card.Record.Id);
                    if (LoadFailed)
                        return;
                    if (card == null)
                        throw new InvalidOperationException("This game is no longer in the library.");
                }
                var editor =
                    card == null
                        ? new ConfigEditorViewModel()
                        : new ConfigEditorViewModel(
                            await ReadAsync(() => Profile.ForGame(card.Record, library))
                        );
                await new SteamShim.Configurator.Views.MainWindow(editor).ShowDialog(owner);
                if (card != null)
                {
                    if (card.IsStandalone)
                        session.Index.Forget(card.Record.Folder);
                    await ReloadAsync(card.Record.Id);
                }
            }
            catch (Exception e)
            {
                await DesktopInfo.ReportAsync(
                    dialogs,
                    "profile-edit",
                    "Cannot open settings",
                    e,
                    session.Token
                );
            }
        }
    }
}

namespace SteamShim.Launcher.Views
{
    using SteamShim.Launcher.ViewModels;

    // The bound value changes only after confirmation and a successful save.
    public sealed class ModeOption : RadioButton
    {
        protected override Type StyleKeyOverride => typeof(RadioButton);

        protected override void Toggle() { }
    }

    public partial class MainWindow : Window
    {
        private readonly LauncherViewModel model;

        public MainWindow()
            : this(new GameLibrary()) { }

        internal MainWindow(GameLibrary library)
        {
            InitializeComponent();
            DataContext = model = new LauncherViewModel(this, library);
            Closed += (_, _) => library.Dispose();
            SetupActions();
            KeyDown += (_, key) =>
            {
                if (key.Key == Key.F && key.KeyModifiers == KeyModifiers.Control && model.HasGames)
                {
                    LibrarySearch.Focus();
                    LibrarySearch.SelectAll();
                    key.Handled = true;
                }
                else if (key.Key == Key.Escape && LibrarySearch.IsFocused && model.HasSearch)
                {
                    model.SearchText = "";
                    key.Handled = true;
                }
            };
        }

        private void OnEditCard(object? sender, TappedEventArgs args)
        {
            if (sender is Control { DataContext: GameCardViewModel card })
            {
                model.Selected = card;
                model.EditCommand.Execute(null);
            }
        }
    }
}
