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
    private long folderVersion;

    public ObservableCollection<ExeCandidate> Executables { get; } = [];

    public ObservableCollection<AppIdSuggestion> Suggestions { get; } = [];

    public ObservableCollection<DlcEntry> Dlc { get; } = [];

    public bool HasExecutables => Executables.Count > 0;
    public bool HasSuggestions => Suggestions.Count > 0;
    public bool HasDlc => Dlc.Count > 0;
    public bool CanAdd => !Busy && SelectedExe is not null;

    /// <summary>Analysis evidence lines ( engine, imports, applied keys ).</summary>
    public ObservableCollection<string> AutoNotes { get; } = [];

    /// <summary>Probe evidence lines of the last test launch.</summary>
    public ObservableCollection<string> ProbeEvidence { get; } = [];

    public string Folder
    {
        get => folder;
        set
        {
            if (Set(ref folder, value))
            {
                ResetSelection();
                Title = "";
                AppIdText = "";
                SearchTerm = "";
                Status = "Scan the new folder before adding a game.";
            }
        }
    }

    private void ResetSelection()
    {
        folderVersion++;
        Plan = null;
        EngineName = "";
        Raise(nameof(EngineName));
        SelectedExe = null;
        SelectedSuggestion = null;
        Executables.Clear();
        Suggestions.Clear();
        Dlc.Clear();
        ProbeEvidence.Clear();
        AutoNotes.Clear();
    }

    public string Title
    {
        get => title;
        set => Set(ref title, value);
    }

    public string AppIdText
    {
        get => appIdText;
        set
        {
            if (Set(ref appIdText, value))
            {
                Dlc.Clear();
                ProbeEvidence.Clear();
            }
        }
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
                Raise(nameof(CanAdd));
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
        private set => Set(ref busy, value, () => Raise(nameof(CanAdd)));
    }

    public RelayCommand ScanCommand { get; }
    public RelayCommand SearchAppIdCommand { get; }
    public RelayCommand FetchDlcCommand { get; }
    public RelayCommand TestLaunchCommand { get; }

    /// <summary>The auto-analysis plan of the last scan ( null until then ).</summary>
    public AutoConfigPlan? Plan { get; private set; }

    public AddGameViewModel()
    {
        Executables.CollectionChanged += (_, _) => Raise(nameof(HasExecutables));
        Suggestions.CollectionChanged += (_, _) => Raise(nameof(HasSuggestions));
        Dlc.CollectionChanged += (_, _) => Raise(nameof(HasDlc));
        (ScanCommand, SearchAppIdCommand, FetchDlcCommand, TestLaunchCommand) = (
            new RelayCommand(async _ => await ScanAsync()),
            new RelayCommand(async _ => await SearchAppIdAsync()),
            new RelayCommand(async _ => await FetchDlcAsync()),
            new RelayCommand(() => _ = TestLaunchAsync())
        );
    }

    public async Task ScanAsync(string? folderOverride = null)
    {
        if (Busy)
        {
            return;
        }

        if (folderOverride is not null)
        {
            Folder = folderOverride;
        }

        ResetSelection();
        if (string.IsNullOrWhiteSpace(Folder) || !Directory.Exists(Folder))
        {
            Status = "The folder does not exist.";
            return;
        }

        var folderToScan = Folder;
        var version = folderVersion;
        Busy = true;
        try
        {
            Status = "Scanning executables …";
            var candidates = await Task.Run(() => GameScanner.ScanExecutables(folderToScan));
            if (version != folderVersion)
            {
                return;
            }

            // Only the filesystem scan runs on a worker. Bindings belong to the UI thread.
            foreach (var candidate in candidates)
            {
                Executables.Add(candidate);
            }

            SelectedExe = Executables.FirstOrDefault();
            Status =
                Executables.Count == 0
                    ? "No x64/x86 executables found in the folder."
                    : $"{Executables.Count} candidates in the scanned files.";
            if (AutoConfigure && SelectedExe is not null)
            {
                await RunAutoConfigAsync();
            }
        }
        catch (Exception error)
        {
            if (version == folderVersion)
            {
                ResetSelection();
                Status = $"Scan failed: {error.Message}";
            }
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>
    /// Static auto-configuration: engine fingerprint, AppID import and
    /// engine-specific INI keys - everything derivable without a launch.
    /// </summary>
    public async Task RunAutoConfigAsync()
    {
        var version = folderVersion;
        var sourceFolder = Folder;
        try
        {
            var plan = await Task.Run(() => GameAutoConfig.Analyze(sourceFolder));
            if (version != folderVersion)
            {
                return;
            }
            Plan = plan;
            EngineName = plan.Engine;
            Raise(nameof(EngineName));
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

            Status =
                $"Analysis completed for {plan.Engine}. Changes to the form are separate from the analysis.";
        }
        catch (Exception error)
        {
            if (version == folderVersion)
            {
                Status = $"Auto-configuration failed: {error.Message}";
            }
        }
    }

    /// <summary>
    /// Live probe: launches the game through the loader with the derived
    /// configuration and evaluates the shim trace ( attach, CreateInterface,
    /// errors, process liveness ). A game may remain open afterwards.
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
        Status = "Test in progress. You may need to close the game afterwards.";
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
                ? "The test reported success for the analysis. It did not verify the saved entry."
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
        var version = folderVersion;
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
            if (version != folderVersion)
            {
                return;
            }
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
            if (version == folderVersion)
            {
                Status = $"Store search failed: {error.Message}";
            }
        }
        finally
        {
            Busy = false;
        }
    }

    private async Task FetchDlcAsync()
    {
        var version = folderVersion;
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
            if (version != folderVersion || !long.TryParse(AppIdText, out var current) || current != appId)
            {
                return;
            }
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
            if (version == folderVersion)
            {
                Status = $"DLC fetch failed: {error.Message}";
            }
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>Validates the dialog state into a library candidate.</summary>
    public LauncherViewModel.GameCandidate? ToCandidate()
    {
        if (
            Busy
            || SelectedExe is null
            || !Executables.Contains(SelectedExe)
            || !Directory.Exists(Folder)
            || !File.Exists(SelectedExe.Path)
        )
        {
            Status = "Pick a game folder and an executable first.";
            return null;
        }

        uint appId = 0;
        if (!string.IsNullOrWhiteSpace(AppIdText) && (!uint.TryParse(AppIdText, out appId) || appId == 0))
        {
            Status = "Enter a positive numeric AppID or leave the field blank.";
            return null;
        }
        var iniText = ImportExistingIni ? GameScanner.ImportExistingIni(Folder) : null;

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
        void UpsertValue(string section, string key, string value)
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

            // A new key must land INSIDE its section: inserting at the top of
            // the file would leave it outside [Main] where the shim never
            // reads it.
            var header = lines.FindIndex(l =>
                l.Trim().Equals($"[{section}]", StringComparison.OrdinalIgnoreCase)
            );
            if (header < 0)
            {
                lines.Insert(0, $"[{section}]");
                header = 0;
            }

            var insertAt = header + 1;
            for (int i = header + 1; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    break;
                }

                if (trimmed.Length > 0 && !trimmed.StartsWith(";") && !trimmed.StartsWith("#"))
                {
                    insertAt = i + 1;
                }
            }

            lines.Insert(insertAt, $"{key}={value}");
        }

        if (appId > 0)
        {
            UpsertValue("Main", "RealAppId", appId.ToString());
        }

        if (dlc.Any())
        {
            // New entries belong INSIDE [DLC]: appending at the file end would
            // land them in whatever section follows ( e.g. [Loader] ), where
            // the DLC reader never sees them.
            var header = lines.FindIndex(l => l.Trim().Equals("[DLC]", StringComparison.OrdinalIgnoreCase));
            if (header < 0)
            {
                lines.Add("");
                lines.Add("[DLC]");
                header = lines.Count - 1;
            }

            var insertAt = header + 1;
            for (int i = header + 1; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    break;
                }

                if (trimmed.Length > 0 && !trimmed.StartsWith(";") && !trimmed.StartsWith("#"))
                {
                    insertAt = i + 1;
                }
            }

            foreach (var entry in dlc)
            {
                lines.Insert(insertAt, $"{entry.AppId}={entry.Name}");
                insertAt++;
            }
        }

        return string.Join("\r\n", lines);
    }
}
