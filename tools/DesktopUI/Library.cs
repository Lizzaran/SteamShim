using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SteamShim.DesktopUI;
using SteamShim.Launcher.Views;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.ViewModels
{
    public sealed class GameCardViewModel(GameRecord record) : ObservableObject
    {
        private static readonly IBrush[] Colors =
        [
            Brush.Parse("#51418D"),
            Brush.Parse("#23586B"),
            Brush.Parse("#814664"),
            Brush.Parse("#484C80"),
            Brush.Parse("#2D665C"),
            Brush.Parse("#804830"),
        ];
        public GameRecord Record => record;
        public string Title => string.IsNullOrWhiteSpace(record.Title) ? record.Folder : record.Title;
        public string Initial => System.Globalization.StringInfo.GetNextTextElement(Title).ToUpperInvariant();
        public int ArtworkVariant => (int)((record.Id - 1) % Colors.Length);
        public IBrush TileBrush => Colors[ArtworkVariant];
        private int detailVersion;
        private string? standaloneId;
        private string? standaloneExe;

        private string ManagedValue(string key, string fallback)
        {
            if (
                record.GuiSettings is not { ValueKind: JsonValueKind.Object } json
                || !json.TryGetProperty(key, out var field)
            )
                return fallback;
            return field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : "";
        }

        public string AppIdText
        {
            get
            {
                var id = IsStandalone
                    ? standaloneId
                    : ManagedValue(
                        nameof(Preferences.AppId),
                        record.AppId > 0 ? record.AppId.ToString() : ""
                    );
                return string.IsNullOrEmpty(id) ? "—" : id;
            }
        }
        public string Arch => string.IsNullOrWhiteSpace(record.Arch) ? "—" : record.Arch;
        public bool IsStandalone { get; } = Profile.UsesGameIni(record);
        public bool IsManaged => !IsStandalone;
        public string ModeName => IsStandalone ? "Standalone" : "Managed";
        public string ModeHint =>
            IsStandalone
                ? "Settings are stored in the game folder’s SteamShim.ini."
                : "Settings are managed in library.json.";

        public string LastPlayedText =>
            record.LastPlayed is { } whenPlayed
                ? $"Last played   {whenPlayed.ToLocalTime():d MMM yyyy, HH:mm}"
                : "No play history";
        public string Executable =>
            IsStandalone ? standaloneExe ?? "" : ManagedValue(nameof(Preferences.Executable), record.Exe);
        public string ExeName => Path.GetFileName(Executable);
        public string Subtitle => string.IsNullOrEmpty(ExeName) ? record.Folder : ExeName;

        internal (string? Id, string? Exe) ReadDetails(GameLibrary library)
        {
            try
            {
                var saved = Profile.ForGame(record, library).Saved;
                return (saved.AppId, saved.Executable);
            }
            catch (Exception e)
                when (e
                        is IOException
                            or InvalidDataException
                            or UnauthorizedAccessException
                            or ArgumentException
                            or FormatException
                            or NotSupportedException
                            or OverflowException
                )
            {
                // Settings displays the file-specific error. Do not substitute stale library fields.
                return default;
            }
        }

        internal async Task LoadDetailsAsync(GameLibrary library)
        {
            if (!IsStandalone)
                return;
            var version = ++detailVersion;
            var details = await Task.Run(() => ReadDetails(library));
            if (version == detailVersion)
                ApplyDetails(details);
        }

        internal void ApplyDetails((string? Id, string? Exe) details)
        {
            detailVersion++;
            if ((standaloneId, standaloneExe) == details)
                return;
            (standaloneId, standaloneExe) = details;
            Raise(nameof(AppIdText));
            Raise(nameof(Executable));
            Raise(nameof(ExeName));
            Raise(nameof(Subtitle));
        }
    }

    public sealed class LauncherViewModel : ObservableObject
    {
        private readonly Window owner;
        private readonly GameLibrary library;
        private readonly EditorDialogs dialogs;
        private string search = "";
        private CancellationTokenSource? activeSearch;
        private bool applyingSearchResults;
        internal Task SearchCompletion { get; private set; } = Task.CompletedTask;
        private GameCardViewModel? selected;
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
                    Raise(nameof(HasSelection));
                    if (value is not null && !applyingSearchResults)
                        _ = value.LoadDetailsAsync(library);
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
        public RelayCommand OpenEditorCommand { get; }
        public RelayCommand RetryCommand { get; }
        public RelayCommand RestoreCommand { get; }
        public RelayCommand RemoveCommand { get; }
        public RelayCommand AddCommand { get; }
        public RelayCommand EditCommand { get; }
        public RelayCommand ChangeModeCommand { get; }

        public LauncherViewModel(Window window, GameLibrary library)
        {
            owner = window;
            this.library = library;
            owner.Closed += (_, _) => CancelSearch();
            dialogs = new EditorDialogs(owner);
            ClearSearchCommand = new RelayCommand(() => SearchText = "");
            RetryCommand = new RelayCommand(async () => await ReloadAsync());
            RestoreCommand = new RelayCommand(async () => await RestoreAsync());
            OpenEditorCommand = new RelayCommand(async () => await ShowEditor(null));
            EditCommand = new RelayCommand(async () =>
            {
                if (Selected is { } card)
                    await ShowEditor(card);
            });
            RemoveCommand = new RelayCommand(async card =>
            {
                if (card is GameCardViewModel game)
                    await RemoveAsync(game);
            });
            AddCommand = new RelayCommand(async () => await PickFolderAsync());
            ChangeModeCommand = new RelayCommand(async choice =>
            {
                if (Selected is { } card && choice is string mode)
                    await ConfirmModeChangeAsync(card, mode);
            });
            var placement = new DesktopWindow(window, "launcher", () => Selected?.Record.Id);
            InitialLoad = ReloadAsync(placement.SelectedId);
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

                await Background(() =>
                {
                    Profile.MoveSettings(library, card.Record, toStandalone);
                    return true;
                });
                await ReloadAsync(card.Record.Id);
            }
            catch (Exception e)
            {
                DesktopInfo.Record("library", e);
                await ReloadAsync(card.Record.Id);
                await dialogs.ShowError("Could not change settings mode", e.Message);
            }
            finally
            {
                confirming = false;
            }
        }

        internal async Task<GameCardViewModel?> ReloadAsync(long? preferredId = null)
        {
            if (IsLoading)
                return null;
            CancelSearch();
            canRestore = false;
            try
            {
                Games = await Background(() =>
                {
                    Profile.RecoverInterruptedMove(library);
                    return library.LoadGames().Select(g => new GameCardViewModel(g)).ToArray();
                });
                loadError = null;
            }
            catch (Exception e)
            {
                DesktopInfo.Record("library", e);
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
            var preferred = Games.FirstOrDefault(g => g.Record.Id == preferredId);
            Filter(preferred);
            return preferred;
        }

        private async Task<T> Background<T>(Func<T> work)
        {
            IsLoading = true;
            try
            {
                return await Task.Run(work);
            }
            finally
            {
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
                var backup = await Background(library.PreviewPrevious);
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
                await Background(() => library.RestorePrevious(backup));
                SearchText = "";
                await ReloadAsync();
            }
            catch (Exception e)
            {
                DesktopInfo.Record("library", e);
                await ReloadAsync();
                await dialogs.ShowError("Cannot restore library", e.Message);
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
                DesktopInfo.Record("library", e);
                await ReloadAsync(Selected?.Record.Id);
                await dialogs.ShowError("Cannot add game", e.Message);
            }
        }

        internal async Task AddFolderAsync(string path)
        {
            var folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
            var id = await Background(() =>
                library.FindByFolder(folder.FullName)?.Id
                ?? library.Insert(
                    new GameRecord
                    {
                        Title = folder.Name,
                        Folder = folder.FullName,
                        Arch = "",
                    }
                )
            );
            SearchText = "";
            await ReloadAsync(id);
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
                await Background(() =>
                {
                    library.Delete(card.Record.Id);
                    return true;
                });
                await ReloadAsync();
                if (!HasGames)
                    SearchText = "";
            }
            catch (Exception e)
            {
                DesktopInfo.Record("library", e);
                await ReloadAsync(card.Record.Id);
                await dialogs.ShowError("Cannot remove game", e.Message);
            }
            finally
            {
                confirming = false;
            }
        }

        private void Filter(GameCardViewModel? preferred)
        {
            CancelSearch();
            var term = search.Trim();
            if (term.Length > 0 && Games.Any(g => g.IsStandalone))
            {
                activeSearch = new CancellationTokenSource();
                SearchCompletion = SearchProfilesAsync(Games, term, activeSearch);
            }
            Raise(nameof(EmptySearchText));
            ShowMatches(preferred, term);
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
            CancellationTokenSource request
        )
        {
            var token = request.Token;
            try
            {
                await Task.Delay(180, token);
                var results = await Task.Run(
                    () =>
                    {
                        var rows = new List<(GameCardViewModel Card, (string? Id, string? Exe) Details)>();
                        foreach (var card in cards)
                        {
                            token.ThrowIfCancellationRequested();
                            if (card.IsStandalone)
                                rows.Add((card, card.ReadDetails(library)));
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
                ShowMatches(Selected, term);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                applyingSearchResults = false;
                if (activeSearch == request)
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
                term.Length == 0
                    ? Games
                    : Games
                        .Where(g =>
                            g.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                            || g.Record.Folder.Contains(term, StringComparison.OrdinalIgnoreCase)
                            || g.ExeName.Contains(term, StringComparison.OrdinalIgnoreCase)
                            || g.AppIdText.Contains(term, StringComparison.OrdinalIgnoreCase)
                        )
                        .ToArray();
            if (!VisibleGames.SequenceEqual(matches))
            {
                VisibleGames = matches;
                Raise(nameof(VisibleGames));
            }
            Raise(nameof(HasSearch));
            Raise(nameof(NoMatches));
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
                            await Background(() => Profile.ForGame(card.Record, library))
                        );
                await new SteamShim.Configurator.Views.MainWindow(editor).ShowDialog(owner);
                if (card != null)
                    await ReloadAsync(card.Record.Id);
            }
            catch (Exception e)
            {
                DesktopInfo.Record("library", e);
                await dialogs.ShowError("Cannot open settings", e.Message);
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
