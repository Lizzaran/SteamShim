using System.Collections.ObjectModel;
using SteamShim.Launcher.Library;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Launcher.ViewModels;

/// <summary>
/// Add-game wizard state: folder scan, automatic configuration, executable
/// override, AppID lookup and an optional live test launch. All values the
/// wizard can derive are evidence-based; the user can override them before
/// the record is handed to the library.
/// </summary>
public sealed class AddGameViewModel : ObservableObject, IDisposable
{
    private const int ProbeSeconds = 25;
    private readonly SteamCatalog catalog = new();
    private readonly CancellationTokenSource lifetime = new();
    private string folder = "";
    private string title = "";
    private string appIdText = "";
    private string searchTerm = "";
    private string status = "Choose a game folder and scan it.";
    private string engineName = "";
    private ExeCandidate? selectedExe;
    private AppIdSuggestion? selectedSuggestion;
    private bool busy;
    private long folderVersion;
    private bool disposingFolder;
    private bool disposed;

    public ObservableCollection<ExeCandidate> Executables { get; } = [];
    public ObservableCollection<AppIdSuggestion> Suggestions { get; } = [];
    public ObservableCollection<DlcEntry> Dlc { get; } = [];
    public ObservableCollection<string> AutoNotes { get; } = [];
    public ObservableCollection<string> ProbeEvidence { get; } = [];

    public AutoConfigPlan? Plan { get; private set; }
    public bool HasExecutables => Executables.Count > 0;
    public bool HasSuggestions => Suggestions.Count > 0;
    public bool HasDlc => Dlc.Count > 0;
    public bool HasAnalysis => Plan is not null;
    public bool HasProbeEvidence => ProbeEvidence.Count > 0;
    public bool CanScan => !Busy && !string.IsNullOrWhiteSpace(Folder);
    public bool CanAdd => !Busy && Plan is not null && SelectedExe is not null;
    public bool CanTest => CanAdd;
    public string EngineName => engineName;
    public string EngineLabel => EngineName.Length == 0 ? "" : $"Detected engine: {EngineName}";

    public string Folder
    {
        get => folder;
        set
        {
            if (Set(ref folder, value ?? ""))
            {
                if (!disposingFolder)
                    Reset();
                Raise(nameof(CanScan));
            }
        }
    }

    public string Title
    {
        get => title;
        set => Set(ref title, value ?? "");
    }

    public string AppIdText
    {
        get => appIdText;
        set
        {
            if (Set(ref appIdText, value ?? "", () =>
                {
                    Dlc.Clear();
                    ProbeEvidence.Clear();
                }))
            {
                Raise(nameof(HasDlc));
                Raise(nameof(HasProbeEvidence));
            }
        }
    }

    public string SearchTerm
    {
        get => searchTerm;
        set => Set(ref searchTerm, value ?? "");
    }

    public string Status
    {
        get => status;
        private set => Set(ref status, value);
    }

    public ExeCandidate? SelectedExe
    {
        get => selectedExe;
        set
        {
            if (Set(ref selectedExe, value, () =>
                {
                    Raise(nameof(CanAdd));
                    Raise(nameof(CanTest));
                }))
            {
                ProbeEvidence.Clear();
                Raise(nameof(HasProbeEvidence));
            }
        }
    }

    public AppIdSuggestion? SelectedSuggestion
    {
        get => selectedSuggestion;
        set { if (Set(ref selectedSuggestion, value, () =>
                {
                    if (value is not null)
                    {
                        AppIdText = value.AppId.ToString();
                        if (string.IsNullOrWhiteSpace(Title))
                            Title = value.Name;
                        Status = $"Store match '{value.Name}' ({value.AppId}) applied.";
                    }
                })) { } }
    }

    public bool Busy
    {
        get => busy;
        private set
        {
            if (Set(ref busy, value, () =>
                {
                    Raise(nameof(CanScan));
                    Raise(nameof(CanAdd));
                    Raise(nameof(CanTest));
                }))
            {
                // A scan/search/update may have changed the collections.
                Raise(nameof(HasExecutables));
                Raise(nameof(HasSuggestions));
                Raise(nameof(HasDlc));
                Raise(nameof(HasAnalysis));
                Raise(nameof(HasProbeEvidence));
            }
        }
    }

    public RelayCommand ScanCommand { get; }
    public RelayCommand SearchAppIdCommand { get; }
    public RelayCommand FetchDlcCommand { get; }
    public RelayCommand TestLaunchCommand { get; }

    public AddGameViewModel()
    {
        Executables.CollectionChanged += (_, _) =>
        {
            Raise(nameof(HasExecutables));
            Raise(nameof(CanAdd));
            Raise(nameof(CanTest));
        };
        Suggestions.CollectionChanged += (_, _) => Raise(nameof(HasSuggestions));
        Dlc.CollectionChanged += (_, _) => Raise(nameof(HasDlc));
        AutoNotes.CollectionChanged += (_, _) => Raise(nameof(HasAnalysis));
        ProbeEvidence.CollectionChanged += (_, _) => Raise(nameof(HasProbeEvidence));
        ScanCommand = RelayCommand.Async(() => ScanAsync());
        SearchAppIdCommand = RelayCommand.Async(SearchAppIdAsync);
        FetchDlcCommand = RelayCommand.Async(FetchDlcAsync);
        TestLaunchCommand = RelayCommand.Async(TestLaunchAsync);
    }

    public async Task ScanAsync(string? folderOverride = null)
    {
        if (Busy)
            return;
        if (folderOverride is not null)
            Folder = folderOverride;
        if (disposed)
            return;

        string fullFolder;
        try
        {
            if (string.IsNullOrWhiteSpace(Folder))
            {
                Status = "Choose a game folder first.";
                return;
            }
            fullFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
            if (!Directory.Exists(fullFolder))
            {
                Status = "The selected folder does not exist.";
                return;
            }
        }
        catch (Exception error)
            when (error
                    is ArgumentException
                        or NotSupportedException
                        or PathTooLongException
                        or System.Security.SecurityException
            )
        {
            Status = $"The folder path is invalid: {error.Message}";
            return;
        }

        disposingFolder = true;
        Folder = fullFolder;
        disposingFolder = false;
        Reset();
        var version = ++folderVersion;
        Busy = true;
        try
        {
            Status = "Scanning executables and reading game evidence…";
            var candidates = await Task.Run(() => GameScanner.ScanExecutables(fullFolder));
            if (disposed || version != folderVersion)
                return;
            foreach (var candidate in candidates)
                Executables.Add(candidate);
            if (candidates.Count == 0)
            {
                Status = "No x64/x86 executable found - choose a different folder.";
                return;
            }

            var plan = await Task.Run(() => GameAutoConfig.Analyze(fullFolder, null, candidates));
            if (disposed || version != folderVersion)
                return;
            ApplyPlan(plan, keepForm: false);
            SelectedExe = FindExecutable(plan.Record.Exe, plan);
            Status =
                $"{Executables.Count} executable candidates found. Analysis completed for {plan.Engine}.";
        }
        catch (Exception error)
        {
            if (version == folderVersion)
            {
                Reset();
                Status = $"Scan or analysis failed: {error.Message}";
            }
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>
    /// Re-runs the analysis for the executable the user selected. The title
    /// and AppID the user already edited survive unless they still equal the
    /// previous automatic values.
    /// </summary>
    public async Task SelectExecutableAsync(ExeCandidate? candidate)
    {
        if (Busy || Plan is null || candidate is null || !Executables.Contains(candidate))
            return;
        if (SamePath(Plan.Record.Exe, candidate.Path))
            return;

        var version = folderVersion;
        var sourceFolder = Folder;
        var previousExe = Plan.Record.Exe;
        var available = Executables.ToArray();
        Busy = true;
        try
        {
            Status = $"Updating analysis for {Path.GetFileName(candidate.Path)}…";
            var plan = await Task.Run(() => GameAutoConfig.Analyze(sourceFolder, candidate.Path, available));
            if (disposed || version != folderVersion)
                return;
            ApplyPlan(plan, keepForm: true);
            SelectedExe = candidate;
            Status = $"Analysis updated for {Path.GetFileName(candidate.Path)} ({plan.Engine}).";
        }
        catch (Exception error)
        {
            if (version == folderVersion)
            {
                Status = $"Executable analysis failed: {error.Message}";
                SelectedExe = Executables.FirstOrDefault(entry => SamePath(entry.Path, previousExe));
            }
        }
        finally
        {
            Busy = false;
        }
    }

    public async Task SearchAppIdAsync()
    {
        if (Busy)
            return;
        var term = string.IsNullOrWhiteSpace(SearchTerm) ? Title : SearchTerm;
        term = term.Trim();
        if (term.Length == 0)
        {
            Status = "Enter a game name to search the Steam store.";
            return;
        }

        var version = folderVersion;
        Busy = true;
        Status = $"Searching the Steam store for '{term}'…";
        try
        {
            var suggestions = await catalog.SearchAppIdAsync(term, lifetime.Token);
            if (version != folderVersion || disposed)
                return;
            Suggestions.Clear();
            SelectedSuggestion = null;
            foreach (var suggestion in suggestions)
                Suggestions.Add(suggestion);

            // Only an exact name match is applied automatically. Approximate
            // hits stay a visible choice instead of silently owning the game
            // under the wrong AppID.
            var normalized = Normalize(term);
            var exact = suggestions.FirstOrDefault(suggestion => Normalize(suggestion.Name) == normalized);
            if (exact is not null)
                SelectedSuggestion = exact;
            Status =
                suggestions.Count == 0 ? "No store matches - enter the AppID manually."
                : exact is not null
                    ? $"{suggestions.Count} matches found. Exact match '{exact.Name}' applied."
                : $"{suggestions.Count} matches found - select the correct game below.";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (version == folderVersion && !disposed)
                Status = $"Store search failed: {error.Message}";
        }
        finally
        {
            if (!disposed)
                Busy = false;
        }
    }

    public async Task FetchDlcAsync()
    {
        if (Busy)
            return;
        if (!TryParseAppId(out var appId))
        {
            Status = "Enter a positive numeric AppID before fetching DLC.";
            return;
        }

        var version = folderVersion;
        var appIdText = appId.ToString();
        Busy = true;
        Status = $"Fetching the DLC list for AppID {appId}…";
        try
        {
            var entries = await catalog.FetchDlcAsync(appId, lifetime.Token);
            if (version != folderVersion || disposed || AppIdText != appIdText)
                return;
            Dlc.Clear();
            foreach (var entry in entries)
                Dlc.Add(entry);
            Status =
                entries.Count == 0
                    ? "The store reports no DLC for this AppID."
                    : $"{entries.Count} DLC entries included in the proposed profile.";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (version == folderVersion && !disposed)
                Status = $"DLC fetch failed: {error.Message}";
        }
        finally
        {
            if (!disposed)
                Busy = false;
        }
    }

    /// <summary>
    /// Runs the real loader probe with the current form values. This never
    /// saves a library entry. The game may stay open after the test.
    /// </summary>
    public async Task TestLaunchAsync()
    {
        if (Busy)
            return;
        var record = ToRecord();
        if (record is null)
            return;

        Busy = true;
        ProbeEvidence.Clear();
        Status = "Test launch running (up to 25 s). The game may remain open.";
        try
        {
            var result = await GameAutoConfig.TestLaunchAsync(
                record,
                GameRunner.DefaultBundleFolder(),
                ProbeSeconds,
                lifetime.Token
            );
            if (disposed)
                return;
            foreach (var line in result.Evidence)
                ProbeEvidence.Add(line);
            Status = result.Passed
                ? "Test launch passed: shim attach, CreateInterface and process liveness confirmed."
                : "Test launch failed - review the evidence and adjust the settings.";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed)
                Status = $"Test launch failed: {error.Message}";
        }
        finally
        {
            if (!disposed)
                Busy = false;
        }
    }

    /// <summary>
    /// Validates the form and returns the record the library should insert.
    /// Returns null after setting <see cref="Status"/> when anything is
    /// missing. The imported/auto-generated INI is patched only for the fields
    /// the user can edit (AppID and DLC) and validated for accidental changes.
    /// </summary>
    public GameRecord? ToRecord()
    {
        if (
            Busy
            || Plan is null
            || SelectedExe is null
            || !Executables.Contains(SelectedExe)
            || !File.Exists(SelectedExe.Path)
            || !Directory.Exists(Folder)
        )
        {
            Status = "Scan the folder and choose an executable first.";
            return null;
        }
        if (!SamePath(Plan.Record.Exe, SelectedExe.Path))
        {
            Status = "Wait for the analysis of the selected executable to finish.";
            return null;
        }

        long appId = 0;
        if (!string.IsNullOrWhiteSpace(AppIdText))
        {
            if (!ProfileNumbers.TryId(AppIdText.Trim(), out var parsed))
            {
                Status = "Enter a positive numeric AppID or leave the field blank.";
                return null;
            }
            appId = parsed;
        }
        else if (Plan.Record.AppId > 0)
        {
            Status =
                $"The analysis detected AppID {Plan.Record.AppId}. Enter it again or leave it empty only when no AppID is known.";
            return null;
        }

        try
        {
            var dlc = Dlc.Select(entry => new DlcRecord { AppId = entry.AppId, Name = entry.Name }).ToList();
            var iniText = GameAutoConfig.ApplyFormValues(Plan.Record.IniText, appId, dlc);
            LibraryImport.ValidateChanges(Plan.Record.IniText, iniText, appId, dlc);
            var record = Plan.Record.Copy();
            record.Title = string.IsNullOrWhiteSpace(Title)
                ? GameScanner.SuggestTitle(SelectedExe.Path)
                : Title.Trim();
            record.Exe = SelectedExe.Path;
            record.Arch = SelectedExe.Arch;
            record.AppId = appId;
            record.IniText = iniText;
            Status = appId > 0 ? "Ready to add the game." : "Ready to add the game (no AppID set).";
            return record;
        }
        catch (Exception error) when (error is InvalidDataException or FormatException or ArgumentException)
        {
            Status = $"The proposed profile is invalid: {error.Message}";
            return null;
        }
    }

    private void ApplyPlan(AutoConfigPlan plan, bool keepForm)
    {
        var previous = Plan;
        Plan = plan;
        engineName = plan.Engine;
        Raise(nameof(EngineName));
        Raise(nameof(EngineLabel));
        Raise(nameof(HasAnalysis));
        Raise(nameof(CanAdd));
        Raise(nameof(CanTest));
        AutoNotes.Clear();
        foreach (var note in plan.Notes)
            AutoNotes.Add(note);
        ProbeEvidence.Clear();

        // A changed title/AppID is a user edit. Only automatically populated
        // values are replaced by the new analysis.
        var preserveTitle = keepForm && previous is not null && Title != previous.Record.Title;
        var previousAppId =
            previous is not null && previous.Record.AppId > 0 ? previous.Record.AppId.ToString() : "";
        var preserveAppId = keepForm && previous is not null && AppIdText != previousAppId;
        if (!preserveTitle)
            Title = plan.Record.Title;
        if (!preserveAppId)
            AppIdText = plan.Record.AppId > 0 ? plan.Record.AppId.ToString() : "";

        Suggestions.Clear();
        SelectedSuggestion = null;
    }

    private ExeCandidate FindExecutable(string path, AutoConfigPlan plan)
    {
        var match = Executables.FirstOrDefault(candidate => SamePath(candidate.Path, path));
        if (match is not null)
            return match;

        // A configured executable can be outside the scanner's 200-entry
        // window. Still show it as the selected item instead of dropping it.
        match = new ExeCandidate
        {
            Path = plan.Record.Exe,
            Arch = plan.Record.Arch,
            SizeBytes = new FileInfo(plan.Record.Exe).Length,
        };
        Executables.Insert(0, match);
        return match;
    }

    private bool TryParseAppId(out long appId)
    {
        appId = 0;
        if (!ProfileNumbers.TryId(AppIdText.Trim(), out var parsed))
            return false;
        appId = parsed;
        return true;
    }

    private void Reset()
    {
        folderVersion++;
        Plan = null;
        engineName = "";
        SelectedExe = null;
        SelectedSuggestion = null;
        Title = "";
        AppIdText = "";
        SearchTerm = "";
        Suggestions.Clear();
        Dlc.Clear();
        AutoNotes.Clear();
        ProbeEvidence.Clear();
        Executables.Clear();
        Raise(nameof(EngineName));
        Raise(nameof(EngineLabel));
        Raise(nameof(HasAnalysis));
        Raise(nameof(HasExecutables));
        Raise(nameof(CanAdd));
        Raise(nameof(CanTest));
        Status = "Choose a game folder and scan it.";
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase
            );
        }
        catch
        {
            return false;
        }
    }

    private static string Normalize(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsLetterOrDigit(character))
                builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        lifetime.Cancel();
        catalog.Dispose();
        lifetime.Dispose();
    }
}
