using System.Collections.ObjectModel;
using System.IO;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;
using DlcEntry = SteamShim.Shell.Library.DlcEntry;

namespace SteamShim.Launcher.ViewModels;

/// <summary>
/// Add-game wizard state: folder scan, executable choice, AppID detection
/// ( import, manual entry, online search ), DLC fetch and INI import.
/// </summary>
public sealed class AddGameViewModel : ObservableObject
{
    private readonly SteamCatalog catalog = new();

    private string folder = "";
    private string title = "";
    private string appIdText = "";
    private string searchTerm = "";
    private string status = "Pick the game folder to begin.";
    private ExeCandidate? selectedExe;
    private AppIdSuggestion? selectedSuggestion;
    private bool importExistingIni = true;
    private bool autoConfigure = true;
    private bool busy;

    public ObservableCollection<ExeCandidate> Executables { get; } = [];

    public ObservableCollection<AppIdSuggestion> Suggestions { get; } = [];

    public ObservableCollection<DlcEntry> Dlc { get; } = [];

    /// <summary>Analysis evidence lines ( engine, imports, applied keys ).</summary>
    public ObservableCollection<string> AutoNotes { get; } = [];

    /// <summary>Probe evidence lines of the last test launch.</summary>
    public ObservableCollection<string> ProbeEvidence { get; } = [];

    public string Folder
    {
        get => folder;
        set { Set(ref folder, value, () => Status = $"Scanning '{value}' …"); }
    }

    public string Title
    {
        get => title;
        set => Set(ref title, value);
    }

    public string AppIdText
    {
        get => appIdText;
        set => Set(ref appIdText, value);
    }

    public string SearchTerm
    {
        get => searchTerm;
        set => Set(ref searchTerm, value);
    }

    public string Status
    {
        get => status;
        private set => Set(ref status, value);
    }

    public ExeCandidate? SelectedExe
    {
        get => selectedExe;
        set { Set(ref selectedExe, value, () =>
            {
                if (value is null)
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(Title))
                {
                    Title = GameScanner.SuggestTitle(value.Path);
                }

                var detected = GameScanner.DetectAppId(Folder);
                if (detected > 0 && string.IsNullOrWhiteSpace(AppIdText))
                {
                    AppIdText = detected.ToString();
                    Status = $"AppID {detected} imported from the game folder.";
                }
            }); }
    }

    public AppIdSuggestion? SelectedSuggestion
    {
        get => selectedSuggestion;
        set { Set(ref selectedSuggestion, value, () =>
            {
                if (value is not null)
                {
                    AppIdText = value.AppId.ToString();
                    Title = string.IsNullOrWhiteSpace(Title) ? value.Name : Title;
                    Status = $"Suggestion '{value.Name}' applied ({value.AppId}).";
                }
            }); }
    }

    public bool ImportExistingIni
    {
        get => importExistingIni;
        set => Set(ref importExistingIni, value);
    }

    /// <summary>
    /// Auto-configure on scan ( recommended, on by default ): engine
    /// fingerprint, AppID import, GoldSrc relaunch keys.
    /// </summary>
    public bool AutoConfigure
    {
        get => autoConfigure;
        set => Set(ref autoConfigure, value);
    }

    public string EngineName { get; private set; } = "";

    public bool Busy
    {
        get => busy;
        private set => Set(ref busy, value);
    }

    public RelayCommand ScanCommand { get; }
    public RelayCommand SearchAppIdCommand { get; }
    public RelayCommand FetchDlcCommand { get; }
    public RelayCommand TestLaunchCommand { get; }

    /// <summary>The auto-analysis plan of the last scan ( null until then ).</summary>
    public AutoConfigPlan? Plan { get; private set; }

    public AddGameViewModel() =>
        (ScanCommand, SearchAppIdCommand, FetchDlcCommand, TestLaunchCommand) = (
            new RelayCommand(async _ => await ScanAsync()),
            new RelayCommand(async _ => await SearchAppIdAsync()),
            new RelayCommand(async _ => await FetchDlcAsync()),
            new RelayCommand(() => _ = TestLaunchAsync())
        );

    public async Task ScanAsync(string? folderOverride = null)
    {
        if (folderOverride is not null)
        {
            Folder = folderOverride;
        }

        if (string.IsNullOrWhiteSpace(Folder) || !Directory.Exists(Folder))
        {
            Status = "The folder does not exist.";
            return;
        }

        Busy = true;
        Status = "Scanning executables …";
        // A new folder invalidates everything derived from the previous one.
        Suggestions.Clear();
        Dlc.Clear();
        ProbeEvidence.Clear();
        Plan = null;
        await Task.Run(() =>
        {
            Executables.Clear();
            foreach (var candidate in GameScanner.ScanExecutables(Folder))
            {
                Executables.Add(candidate);
            }
        });
        SelectedExe = Executables.FirstOrDefault();
        Busy = false;
        Status =
            Executables.Count == 0
                ? "No x64/x86 executables found in the folder."
                : $"{Executables.Count} executables found - the best match is preselected.";

        if (AutoConfigure)
        {
            await RunAutoConfigAsync();
        }
    }

    /// <summary>
    /// Static auto-configuration: engine fingerprint, AppID import and
    /// engine-specific INI keys - everything derivable without a launch.
    /// </summary>
    public async Task RunAutoConfigAsync()
    {
        try
        {
            var plan = await Task.Run(() => GameAutoConfig.Analyze(Folder));
            Plan = plan;
            EngineName = plan.Engine;
            AutoNotes.Clear();
            foreach (var note in plan.Notes)
            {
                AutoNotes.Add(note);
            }

            if (plan.Record.AppId > 0)
            {
                AppIdText = plan.Record.AppId.ToString();
            }

            if (string.IsNullOrWhiteSpace(Title))
            {
                Title = plan.Record.Title;
            }

            Status = $"Auto-configured for {plan.Engine} - use 'Test launch' to prove the configuration.";
        }
        catch (Exception error)
        {
            Status = $"Auto-configuration failed: {error.Message}";
        }
    }

    /// <summary>
    /// Live probe: launches the game through the loader with the derived
    /// configuration and evaluates the shim trace ( attach, CreateInterface,
    /// errors, process liveness ). Non-destructive: steam_appid.txt files are
    /// restored and the game is stopped afterwards.
    /// </summary>
    public async Task TestLaunchAsync()
    {
        if (Plan is null)
        {
            Status = "Scan the folder first.";
            return;
        }

        if (Busy)
        {
            return;
        }

        Busy = true;
        ProbeEvidence.Clear();
        Status = "Test launch running - the game will start and stop again …";
        try
        {
            // The wizard state ( possibly edited AppID/DLC ) wins over the plan.
            long.TryParse(AppIdText.Trim(), out var appId);
            var effectiveAppId = appId > 0 ? appId : Plan.Record.AppId;
            var record = new GameRecord
            {
                Title = Plan.Record.Title,
                Folder = Plan.Record.Folder,
                Exe = Plan.Record.Exe,
                Arch = Plan.Record.Arch,
                AppId = effectiveAppId,
                IniText = AddGameViewModel.ApplyCandidateToIni(
                    Plan.Record.IniText,
                    effectiveAppId,
                    Dlc.Select(d => new DlcRecord { AppId = d.AppId, Name = d.Name })
                ),
            };

            var result = await GameAutoConfig.TestLaunchAsync(
                record,
                GameRunner.DefaultBundleFolder(),
                seconds: 25
            );
            ProbeEvidence.Clear();
            foreach (var line in result.Evidence)
            {
                ProbeEvidence.Add(line);
            }

            Status = result.Passed
                ? "TEST PASSED - the configuration works."
                : "TEST FAILED - check the evidence below and adjust the settings.";
        }
        catch (Exception error)
        {
            Status = $"Test launch failed: {error.Message}";
        }

        Busy = false;
    }

    private async Task SearchAppIdAsync()
    {
        var term = string.IsNullOrWhiteSpace(SearchTerm) ? Title : SearchTerm;
        if (string.IsNullOrWhiteSpace(term))
        {
            Status = "Enter a game name to search for the AppID.";
            return;
        }

        Busy = true;
        Status = $"Searching the Steam store for '{term}' …";
        try
        {
            var suggestions = await catalog.SearchAppIdAsync(term, CancellationToken.None);
            Suggestions.Clear();
            foreach (var suggestion in suggestions)
            {
                Suggestions.Add(suggestion);
            }

            SelectedSuggestion = Suggestions.FirstOrDefault();
            Status =
                suggestions.Count == 0
                    ? "No store matches - enter the AppID manually."
                    : $"{suggestions.Count} matches found.";
        }
        catch (Exception error)
        {
            Status = $"Store search failed: {error.Message}";
        }

        Busy = false;
    }

    private async Task FetchDlcAsync()
    {
        if (!long.TryParse(AppIdText.Trim(), out var appId) || appId <= 0)
        {
            Status = "Set a valid AppID before fetching DLC.";
            return;
        }

        Busy = true;
        Status = $"Fetching the DLC list for AppID {appId} …";
        try
        {
            var entries = await catalog.FetchDlcAsync(appId, CancellationToken.None);
            Dlc.Clear();
            foreach (var entry in entries)
            {
                Dlc.Add(entry);
            }

            Status =
                entries.Count == 0
                    ? "The store reports no DLC for this AppID."
                    : $"{entries.Count} DLC entries fetched.";
        }
        catch (Exception error)
        {
            Status = $"DLC fetch failed: {error.Message}";
        }

        Busy = false;
    }

    /// <summary>Validates the dialog state into a library candidate.</summary>
    public LauncherViewModel.GameCandidate? ToCandidate()
    {
        if (SelectedExe is null || string.IsNullOrWhiteSpace(Folder))
        {
            Status = "Pick a game folder and an executable first.";
            return null;
        }

        long.TryParse(AppIdText.Trim(), out var appId);
        var iniText = ImportExistingIni ? GameScanner.ImportExistingIni(Folder) : null;
        if (iniText is not null && appId <= 0)
        {
            // The imported INI already carries the emulated identity.
        }

        return new LauncherViewModel.GameCandidate(
            string.IsNullOrWhiteSpace(Title)
                ? Path.GetFileNameWithoutExtension(SelectedExe.Path)
                : Title.Trim(),
            Folder,
            SelectedExe.Path,
            SelectedExe.Arch,
            appId,
            iniText
                ?? GameRunner.DefaultIni(
                    new GameRecord
                    {
                        AppId = appId,
                        Exe = SelectedExe.Path,
                        Folder = Folder,
                    }
                ),
            Dlc.Select(entry => new DlcRecord { AppId = entry.AppId, Name = entry.Name }).ToList()
        );
    }

    /// <summary>Patches a candidate's imported/default INI with the chosen AppID and DLC.</summary>
    public static string ApplyCandidateToIni(string iniText, long appId, IEnumerable<DlcRecord> dlc)
    {
        var lines = iniText.Replace("\r\n", "\n").Split('\n').ToList();
        void UpsertValue(string key, string value)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].TrimStart().StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    var comment = lines[i].Contains('#') ? " #" + lines[i].Split('#', 2)[1] : "";
                    lines[i] = $"{key}={value}{comment}";
                    return;
                }
            }

            lines.Insert(0, $"{key}={value}");
        }

        if (appId > 0)
        {
            UpsertValue("RealAppId", appId.ToString());
        }

        var hasDlcSection = lines.Any(l => l.Trim().Equals("[DLC]", StringComparison.OrdinalIgnoreCase));
        if (dlc.Any())
        {
            if (!hasDlcSection)
            {
                lines.Add("");
                lines.Add("[DLC]");
            }

            foreach (var entry in dlc)
            {
                lines.Add($"{entry.AppId}={entry.Name}");
            }
        }

        return string.Join("\r\n", lines);
    }
}
