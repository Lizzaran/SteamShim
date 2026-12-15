using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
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

    public GameRecord Record { get; }

    public string Title => Record.Title;

    public string Arch => Record.Arch;

    public long AppId => Record.AppId;

    public bool Standalone => Record.Standalone;

    public string ExeName => Path.GetFileName(Record.Exe);

    public string LastPlayedText =>
        Record.LastPlayed is { } played ? played.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "never";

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
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            running = null;
            RaiseAll();
        };
    }
}

/// <summary>
/// Root view model: loads the library from SQLite, exposes add / play /
/// standalone / revert / remove actions and owns the dialogs.
/// </summary>
public sealed class LauncherViewModel : ObservableObject
{
    private readonly GameLibrary library = new();
    private readonly SteamCatalog catalog = new();
    private GameCardViewModel? selected;

    public ObservableCollection<GameCardViewModel> Games { get; } = [];

    public GameCardViewModel? Selected
    {
        get => selected;
        set
        {
            selected = value;
            Raise();
            Raise(nameof(HasSelection));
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

        Task<bool> EditGame(GameRecord game);
    }

    public ILauncherDialogs? Dialogs { get; set; }

    public LauncherViewModel()
    {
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

    private void Reload()
    {
        Games.Clear();
        foreach (var game in library.LoadGames())
        {
            Games.Add(new GameCardViewModel(this, game));
        }

        Selected ??= Games.FirstOrDefault();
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
            record.Id = library.Insert(record);
            library.SaveDlc(record.Id, candidate.Dlc);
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
            library.MarkPlayed(card.Record.Id);
            card.AttachProcess(process);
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

        if (await Dialogs.EditGame(card.Record))
        {
            // Persist the edited record BEFORE reloading - Reload() would
            // otherwise discard the in-memory changes ( the historic bug:
            // edited settings silently vanished ).
            SynchronizeAppId(card.Record);
            library.Update(card.Record);
            Reload();
            Status = $"Settings of '{card.Record.Title}' saved.";
        }
    }

    /// <summary>Keeps the display AppId in sync with the INI's RealAppId.</summary>
    private static void SynchronizeAppId(GameRecord record)
    {
        foreach (var line in record.IniText.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("RealAppId", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (long.TryParse(trimmed.Split('=', 2).Last().Trim(), out var appId) && appId > 0)
            {
                record.AppId = appId;
            }

            break;
        }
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
                "The deployed files were removed from the game folder."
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

        if (!await Dialogs.Confirm("Remove game", $"Remove '{card.Title}' from the library?"))
        {
            return;
        }

        // A standalone deployment is reverted first so the game folder stays
        // clean - the library entry alone is never enough to leave files behind.
        if (card.Record.Standalone)
        {
            try
            {
                GameRunner.RevertStandalone(card.Record, removeConfigurator: true);
            }
            catch (Exception error)
            {
                await Dialogs.ShowError("Revert before removal failed", error.Message);
                return;
            }
        }

        library.Delete(card.Record.Id);
        Reload();
        Status = $"'{card.Title}' removed.";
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
