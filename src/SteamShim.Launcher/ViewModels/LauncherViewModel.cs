using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Avalonia.Media;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Launcher.ViewModels;

/// <summary>Card-shaped view of one library game.</summary>
public sealed class GameCardViewModel : ObservableObject
{
    private readonly LauncherViewModel owner;

    public GameCardViewModel(LauncherViewModel owner, GameRecord record)
    {
        this.owner = owner;
        Record = record;
    }

    public GameRecord Record { get; private set; }

    public void Refresh(GameRecord record)
    {
        Record = record;
        RaiseAll();
    }

    public string Title => Record.Title;

    public string Initial =>
        string.IsNullOrWhiteSpace(Title)
            ? "?"
            : StringInfo.GetNextTextElement(Title.TrimStart()).ToUpperInvariant();

    public int ArtworkVariant => (int)((Record.Id - 1) % 6);

    private static readonly IBrush[] TileBrushes =
    [
        Brush.Parse("#51418D"),
        Brush.Parse("#23586B"),
        Brush.Parse("#814664"),
        Brush.Parse("#484C80"),
        Brush.Parse("#2D665C"),
        Brush.Parse("#804830"),
    ];

    public IBrush TileBrush => TileBrushes[Math.Max(0, ArtworkVariant)];

    public string ModeName => Standalone ? "Standalone" : "Managed";

    public string AppIdText => AppId > 0 ? AppId.ToString() : "Not set";

    public string Arch => Record.Arch;

    public long AppId => Record.AppId;

    public bool Standalone => Record.Standalone;

    public string ExeName => Path.GetFileName(Record.Exe);

    public string LastPlayedText =>
        Record.LastPlayed is { } played
            ? "Last played   "
                + played.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture)
            : "Never played";

    /// <summary>True while the launched game process is alive.</summary>
    public bool IsRunning => running is not null && !running.HasExited;

    /// <summary>Play button label: reflects the running state.</summary>
    public string PlayLabel => IsRunning ? "Running…" : (Standalone ? "Play ( standalone )" : "Play");

    private Process? running;

    public RelayCommand PlayCommand => owner.PlayCommand;

    public void RaiseChanged() => RaiseAll();

    /// <summary>
    /// Registers the launched process and flips the card back to idle when
    /// the game exits ( background watch, no modal dialogs involved ).
    /// </summary>
    public void AttachProcess(Process process)
    {
        running = process;
        RaiseAll();
        process.Exited += (_, _) =>
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(running, process))
                {
                    running = null;
                    RaiseAll();
                }
                process.Dispose();
            });
        process.EnableRaisingEvents = true;
    }
}

/// <summary>
/// Root view model: loads the JSON library, exposes add / play /
/// standalone / revert / remove actions and owns the dialogs.
/// </summary>
public sealed class LauncherViewModel : ObservableObject
{
    private readonly GameLibrary library;
    private bool recoveryAvailable;
    private GameCardViewModel? selected;
    private long? lastSelection;
    private bool loadFailed;

    public bool LoadFailed
    {
        get => loadFailed;
        private set => Set(ref loadFailed, value);
    }

    public RelayCommand RetryCommand { get; }

    public ObservableCollection<GameCardViewModel> Games { get; } = [];

    public IReadOnlyList<GameCardViewModel> VisibleGames { get; private set; } = [];
    public bool HasGames => Games.Count != 0;
    public bool NoMatches => HasGames && VisibleGames.Count == 0;
    public bool HasSearch => searchText.Length != 0;
    private string searchText = "";

    public string SearchText
    {
        get => searchText;
        set
        {
            if (Set(ref searchText, value ?? ""))
            {
                Raise(nameof(HasSearch));
                FilterLibrary(Selected?.Record.Id);
            }
        }
    }

    public RelayCommand ClearSearchCommand { get; }

    private void FilterLibrary(long? selection)
    {
        var term = searchText.Trim();
        VisibleGames = Games
            .Where(card =>
                card.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                || card.ExeName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || card.AppIdText.Contains(term, StringComparison.OrdinalIgnoreCase)
            )
            .ToArray();
        Raise(nameof(VisibleGames));
        Raise(nameof(HasGames));
        Raise(nameof(NoMatches));
        Selected = VisibleGames.FirstOrDefault(card => card.Record.Id == (selection ?? lastSelection))
            ?? VisibleGames.FirstOrDefault();
    }

    public GameCardViewModel? Selected
    {
        get => selected;
        set
        {
            if (Set(ref selected, value))
            {
                if (value is not null)
                {
                    lastSelection = value.Record.Id;
                }
                Raise(nameof(HasSelection));
            }
        }
    }

    public bool HasSelection => Selected is not null;

    /// <summary>Transient feedback line in the main window ( never modal ).</summary>
    public string Status
    {
        get => status;
        private set => Set(ref status, value);
    }

    private string status = "";

    public RelayCommand AddCommand { get; }
    public RelayCommand SelectCommand { get; }
    public RelayCommand PlayCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand StandaloneCommand { get; }
    public RelayCommand RevertCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand BrowseBundleCommand { get; }

    /// <summary>Dialog surface supplied by the window ( folder pickers, errors ).</summary>
    public interface ILauncherDialogs
    {
        Task<string?> PickFolder(string title);

        Task ShowError(string title, string message);

        Task ShowInfo(string title, string message);

        Task<bool> Confirm(string title, string message);

        Task<GameCandidate?> AddGame();

        Task<bool> EditGame(GameRecord game, Action<GameRecord> save);
    }

    public ILauncherDialogs? Dialogs { get; set; }

    public LauncherViewModel()
        : this(new GameLibrary()) { }

    internal LauncherViewModel(GameLibrary library)
    {
        this.library = library;
        RetryCommand = new RelayCommand(async () =>
        {
            Reload();
            await OfferRecoveryAsync();
        });
        ClearSearchCommand = new RelayCommand(() => SearchText = "");
        AddCommand = new RelayCommand(() => _ = AddGame());
        PlayCommand = new RelayCommand(card => _ = PlayAsync(card as GameCardViewModel));
        EditCommand = new RelayCommand(card => _ = EditAsync(card as GameCardViewModel));
        SelectCommand = new RelayCommand(card => Selected = card as GameCardViewModel);
        StandaloneCommand = new RelayCommand(card => _ = DeployStandaloneAsync(card as GameCardViewModel));
        RevertCommand = new RelayCommand(card => _ = RevertStandaloneAsync(card as GameCardViewModel));
        RemoveCommand = new RelayCommand(card => _ = RemoveAsync(card as GameCardViewModel));
        BrowseBundleCommand = new RelayCommand(() => _ = BrowseBundle());
        Reload();
    }

    public string BundleFolder
    {
        get => GameRunner.DefaultBundleFolder();
        private set { }
    }

    internal void Reload()
    {
        recoveryAvailable = false;
        try
        {
            var selectedId = Selected?.Record.Id;
            var records = library.LoadGames();
            if (LoadFailed)
            {
                Status = "Library loaded.";
                LoadFailed = false;
            }
            var cards = Games.ToDictionary(card => card.Record.Id);
            Games.Clear();
            foreach (var game in records)
            {
                if (cards.TryGetValue(game.Id, out var card))
                {
                    card.Refresh(game);
                    Games.Add(card);
                }
                else
                {
                    Games.Add(new GameCardViewModel(this, game));
                }
            }

            FilterLibrary(selectedId);
            if (Games.Count == 0 && library.HasLegacyDatabase)
            {
                Status = "Legacy database found and left intact. See Library recovery in README.md.";
            }
        }
        catch (Exception error)
        {
            LoadFailed = true;
            recoveryAvailable = error is InvalidDataException && library.HasBackup;
            Status = error.Message;
        }
    }

    public async Task OfferRecoveryAsync()
    {
        if (!recoveryAvailable || Dialogs is null)
        {
            return;
        }

        if (
            await Dialogs.Confirm(
                "Cannot read the game library",
                "Restore the previous saved version? If a damaged file exists, a separate copy will be kept."
            )
        )
        {
            try
            {
                var copy = library.RestorePrevious();
                Reload();
                if (LoadFailed)
                {
                    return;
                }
                Status = copy is null
                    ? "Missing library restored from the previous version."
                    : $"Library restored. Damaged file preserved at {copy}";
            }
            catch (Exception error)
            {
                await Dialogs.ShowError("Library recovery failed", error.Message);
            }
        }
    }

    private async Task AddGame()
    {
        if (Dialogs is null)
        {
            return;
        }

        var candidate = await Dialogs.AddGame();
        if (candidate is null)
        {
            return;
        }

        try
        {
            var record = new GameRecord
            {
                Title = candidate.Title,
                Folder = candidate.Folder,
                Exe = candidate.Exe,
                Arch = candidate.Arch,
                AppId = candidate.AppId,
                IniText = candidate.IniText,
            };
            library.Insert(record, candidate.Dlc);
            SearchText = "";
            Reload();
            var added = Games.FirstOrDefault(g => g.Record.Id == record.Id);
            if (added is not null)
            {
                Selected = added;
            }

            Status =
                $"'{record.Title}' added"
                + (
                    record.AppId > 0
                        ? $" - AppID {record.AppId} applied."
                        : " - no AppID yet, open the settings and use the AppID search."
                );
        }
        catch (Exception error)
        {
            Reload();
            await Dialogs.ShowError("Could not add the game", error.Message);
        }
    }

    private async Task PlayAsync(GameCardViewModel? card)
    {
        if (card is null || Dialogs is null)
        {
            return;
        }

        if (card.IsRunning)
        {
            Status = $"'{card.Title}' is already running.";
            return;
        }

        try
        {
            var process = card.Record.Standalone
                ? GameRunner.LaunchStandalone(card.Record)
                : GameRunner.LaunchManaged(card.Record, BundleFolder);
            card.AttachProcess(process);
            try
            {
                card.Record.LastPlayed = library.MarkPlayed(card.Record.Id);
                card.RaiseChanged();
            }
            catch (Exception error)
            {
                await Dialogs.ShowError("Could not save play history", error.Message);
                return;
            }
            Status =
                $"'{card.Title}' launched ( PID {process.Id}, "
                + (card.Record.Standalone ? "standalone" : "managed")
                + " ).";
        }
        catch (Exception error)
        {
            await Dialogs.ShowError("Launch failed", error.Message);
        }
    }

    private async Task EditAsync(GameCardViewModel? card)
    {
        if (card is null || Dialogs is null)
        {
            return;
        }

        try
        {
            var edited = card.Record.Copy();
            if (await Dialogs.EditGame(edited, saved =>
                {
                    SynchronizeAppId(saved);
                    library.Update(saved);
                }))
            {
                Status = $"Settings of '{edited.Title}' saved.";
                Reload();
            }
        }
        catch (Exception error)
        {
            Reload();
            await Dialogs.ShowError("Could not save settings", error.Message);
        }
    }

    /// <summary>Keeps the display AppId in sync with the INI's RealAppId.</summary>
    private static void SynchronizeAppId(GameRecord record)
    {
        var value = IniFile.Parse(record.IniText).Get("Main", "RealAppId");
        record.AppId = uint.TryParse(value, out var appId) ? appId : 0;
    }

    private async Task DeployStandaloneAsync(GameCardViewModel? card)
    {
        if (card is null || Dialogs is null)
        {
            return;
        }

        try
        {
            GameRunner.DeployStandalone(card.Record, BundleFolder, includeConfigurator: true);
            card.Record.Standalone = true;
            library.Update(card.Record);
            card.RaiseChanged();
            await Dialogs.ShowInfo(
                "Standalone ready",
                $"The bundle was deployed into '{card.Record.Folder}'.\n"
                    + "SteamShimLoader.exe in that folder starts the game without the launcher."
            );
        }
        catch (Exception error)
        {
            await Dialogs.ShowError("Standalone deployment failed", error.Message);
        }
    }

    private async Task RevertStandaloneAsync(GameCardViewModel? card)
    {
        if (card is null || Dialogs is null)
        {
            return;
        }

        try
        {
            GameRunner.RevertStandalone(card.Record, removeConfigurator: true);
            card.Record.Standalone = false;
            library.Update(card.Record);
            card.RaiseChanged();
            await Dialogs.ShowInfo(
                "Back to managed",
                "Only unchanged files recorded by this installation were eligible for removal. Other files were kept."
            );
        }
        catch (Exception error)
        {
            await Dialogs.ShowError("Revert failed", error.Message);
        }
    }

    private async Task RemoveAsync(GameCardViewModel? card)
    {
        if (card is null || Dialogs is null)
        {
            return;
        }

        if (card.IsRunning)
        {
            Status = "Stop the game before removing it from the library.";
            return;
        }

        var question = $"Remove '{card.Title}' from the library? Game files will be kept.";
        if (card.Record.Standalone)
        {
            question += " To remove recorded files, cancel and use Revert first.";
        }
        if (!await Dialogs.Confirm("Remove game", question))
        {
            return;
        }

        // Removing a library entry must never delete files from a game folder.
        // The explicit Revert action is separate and checks file ownership.

        try
        {
            library.Delete(card.Record.Id);
            Status = $"'{card.Title}' removed.";
        }
        catch (Exception error)
        {
            await Dialogs.ShowError("Could not remove the game", error.Message);
        }

        Reload();
    }

    private async Task BrowseBundle()
    {
        if (Dialogs is null)
        {
            return;
        }

        await Dialogs.ShowInfo(
            "Bundle folder",
            $"The launcher expects its runtime bundle at:\n{BundleFolder}\n\n"
                + "Copy artifacts\\loader-dist and artifacts\\steamshim-dist there, or place a "
                + "full bundle next to the launcher exe."
        );
    }

    /// <summary>Data carrier between the AddGame dialog and the library.</summary>
    public sealed record GameCandidate(
        string Title,
        string Folder,
        string Exe,
        string Arch,
        long AppId,
        string IniText,
        IList<DlcRecord> Dlc
    );
}
