using System.Collections.ObjectModel;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Store;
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
    private readonly SteamCatalog catalog;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? appLookup;
    private bool suggestedAppId;
    private string folder = "";
    private string title = "";
    private string appIdText = "";
    private string status = "Choose a game folder and scan it.";
    private string engineName = "";
    private ExeCandidate? selectedExe;
    private bool busy;
    private long folderVersion;
    private bool disposingFolder;
    private bool disposed;

    public ObservableCollection<ExeCandidate> Executables { get; } = [];
    public WizardDlcSelection Dlc { get; } = new();
    public ObservableCollection<string> AutoNotes { get; } = [];
    public ObservableCollection<string> ProbeEvidence { get; } = [];

    public AutoConfigPlan? Plan { get; private set; }
    public bool HasExecutables => Executables.Count > 0;

    public bool HasAnalysis => Plan is not null;
    public bool HasProbeEvidence => ProbeEvidence.Count > 0;
    public bool IsWorking => Busy || appLookup != null;
    public bool CanScan => !Busy && !string.IsNullOrWhiteSpace(Folder);
    public bool CanAdd => !Busy && Plan is not null && SelectedExe is not null && AppIdError == null;
    public bool CanFetchDlc => !Busy && TryParseAppId(out _);
    public string? AppIdError =>
        string.IsNullOrWhiteSpace(AppIdText)
            ? Plan?.Record.AppId > 0
                ? "Enter the detected App ID or choose another game."
                : null
            : TryParseAppId(out _)
                ? null
                : "Enter a positive numeric Steam App ID.";
    public string DetectedAppId => Plan?.Record.AppId > 0 ? Plan.Record.AppId.ToString() : "";
    public bool AppChanged => HasAnalysis && AppIdText != DetectedAppId;
    public bool TitleChanged => HasAnalysis && Title != Plan?.Record.Title;
    public string GameLabel => string.IsNullOrWhiteSpace(Title) ? "New library entry" : Title.Trim();
    public string DlcSource =>
        TryParseAppId(out var id) ? $"Steam App ID {id}" : "Enter an App ID in Game details.";
    public bool CanTest => CanAdd;
    public string TestLaunchLabel => $"Test launch ({GameAutoConfig.DefaultProbeSeconds} s)";
    public string EngineName => engineName;
    public string EngineLabel =>
        EngineName switch
        {
            "" => "",
            "Unknown" => "Engine not identified",
            _ => EngineName,
        };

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
        set => Set(ref title, value ?? "", () =>
            {
                CancelAppLookup();
                Raise(nameof(TitleChanged));
                Raise(nameof(GameLabel));
            });
    }

    public string AppIdText
    {
        get => appIdText;
        set
        {
            TryParseAppId(out var before);
            if (!Set(ref appIdText, value ?? ""))
                return;
            CancelAppLookup();
            suggestedAppId = false;
            TryParseAppId(out var after);
            if (before != after)
            {
                Dlc.ResetLookup();
                ProbeEvidence.Clear();
                Raise(nameof(HasProbeEvidence));
                if (!Busy && HasAnalysis)
                    Status = AppIdError ?? "App ID updated. Review the DLC list before adding the game.";
            }
            NotifyAppId();
        }
    }

    private void NotifyAppId()
    {
        Raise(nameof(AppChanged));
        Raise(nameof(AppIdError));
        Raise(nameof(CanAdd));
        Raise(nameof(CanTest));
        Raise(nameof(CanFetchDlc));
        Raise(nameof(DlcSource));
    }

    public string Status
    {
        get => appLookup != null ? "Looking up the Steam App ID…" : status;
        private set => Set(ref status, value);
    }

    public ExeCandidate? SelectedExe
    {
        get => selectedExe;
        set
        {
            if (Set(ref selectedExe, value, () =>
                {
                    CancelAppLookup();
                    Raise(nameof(CanAdd));
                    Raise(nameof(CanTest));
                }))
            {
                ProbeEvidence.Clear();
                Raise(nameof(HasProbeEvidence));
            }
        }
    }

    public bool Busy
    {
        get => busy;
        private set
        {
            if (Set(ref busy, value, () =>
                {
                    if (value)
                        CancelAppLookup();
                    Raise(nameof(IsWorking));
                    Raise(nameof(CanScan));
                    Raise(nameof(CanAdd));
                    Raise(nameof(CanTest));
                }))
            {
                // A scan/search/update may have changed the collections.
                Raise(nameof(HasExecutables));
                Raise(nameof(CanFetchDlc));
                Raise(nameof(HasAnalysis));
                Raise(nameof(HasProbeEvidence));
            }
        }
    }

    public RelayCommand ScanCommand { get; }
    public RelayCommand FetchDlcCommand { get; }
    public RelayCommand TestLaunchCommand { get; }

    public AddGameViewModel()
        : this(new SteamCatalog()) { }

    internal AddGameViewModel(SteamCatalog catalog)
    {
        this.catalog = catalog;
        Executables.CollectionChanged += (_, _) =>
        {
            Raise(nameof(HasExecutables));
            Raise(nameof(CanAdd));
            Raise(nameof(CanTest));
        };
        AutoNotes.CollectionChanged += (_, _) => Raise(nameof(HasAnalysis));
        ProbeEvidence.CollectionChanged += (_, _) => Raise(nameof(HasProbeEvidence));
        ScanCommand = RelayCommand.Async(() => ScanAsync());
        FetchDlcCommand = RelayCommand.Async(FetchDlcAsync);
        TestLaunchCommand = RelayCommand.Async(TestLaunchAsync);
    }

    // The local scan always wins. The optional store lookup leaves the form usable.
    internal async Task OpenFolderAsync(string folder, StoreSearch store)
    {
        if (Busy || disposed)
            return;
        await ScanAsync(folder);
        var query = Title.Trim();
        if (disposed || Plan == null || query.Length == 0 || AppIdText.Length != 0)
            return;

        using var lookup = new CancellationTokenSource();
        appLookup = lookup;
        Raise(nameof(IsWorking));
        Raise(nameof(Status));
        StoreItem? match;
        try
        {
            var games = await store.SearchGamesAsync(query, lookup.Token);
            if (lookup.IsCancellationRequested)
                return;
            match = UniqueGame(games, query);
        }
        catch (Exception error) when (StoreSearch.IsLookupError(error))
        {
            if (!lookup.IsCancellationRequested)
                Status = "Steam Store unavailable. Enter an App ID or try Find App ID.";
            return;
        }
        finally
        {
            if (appLookup == lookup)
            {
                appLookup = null;
                Raise(nameof(IsWorking));
                Raise(nameof(Status));
            }
        }

        if (match == null)
        {
            Status = "No unique Steam match. Use Find App ID or enter the ID manually.";
            return;
        }
        AppIdText = match.IdText;
        suggestedAppId = true;
        Status =
            $"Steam Store suggested {match.Name} (App ID {match.IdText}). Check the match before adding.";
        AutoNotes.Add(Status);
    }

    internal void CancelAppLookup() => appLookup?.Cancel();

    private static StoreItem? UniqueGame(IReadOnlyList<StoreItem> games, string query)
    {
        if (games is [var only])
            return only;
        var exact = games.Where(game => game.Name.Equals(query, StringComparison.OrdinalIgnoreCase));
        return exact.Take(2).ToArray() is [var match] ? match : null;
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
            Status = "Scanning the game folder…";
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
                Executables.Count == 1
                    ? "One executable found. You can now add the game or review its DLC."
                    : $"{Executables.Count} executables found. Check the selected file before adding the game.";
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
        if (SteamShimPaths.SamePath(Plan.Record.Exe, candidate.Path))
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
                SelectedExe = Executables.FirstOrDefault(entry =>
                    SteamShimPaths.SamePath(entry.Path, previousExe)
                );
            }
        }
        finally
        {
            Busy = false;
        }
    }

    public async Task FetchDlcAsync()
    {
        if (Busy || disposed)
            return;
        if (!TryParseAppId(out var appId))
        {
            Status = "Enter a valid Steam App ID in Game details to fetch DLC.";
            return;
        }

        var version = folderVersion;
        Busy = true;
        Status = $"Fetching DLC for App ID {appId}…";
        try
        {
            var entries = await catalog.FetchDlcAsync(appId, lifetime.Token);
            if (
                version != folderVersion
                || disposed
                || !TryParseAppId(out var currentId)
                || currentId != appId
            )
                return;
            Dlc.SetResults(entries);
            Status =
                entries.Count == 0
                    ? "No DLC found for this App ID."
                    : "DLC list updated. Only checked entries will be saved.";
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
        Status =
            $"Test launch running (up to {GameAutoConfig.DefaultProbeSeconds} s). The game may remain open.";
        try
        {
            var result = await GameAutoConfig.TestLaunchAsync(
                record,
                GameRunner.DefaultBundleFolder(),
                cancel: lifetime.Token
            );
            if (disposed)
                return;
            foreach (var line in result.Evidence)
                ProbeEvidence.Add(line);
            Status = result.Passed
                ? result.TraceSuppressed
                    ? "Test launch passed (HideModule: trace suppressed; attach/liveness checked, CreateInterface not trace-verified)."
                    : "Test launch passed: shim attach, CreateInterface and process liveness confirmed."
                : result.TraceSuppressed
                    ? "Test launch failed (HideModule: trace suppressed; attach/liveness not confirmed) - review the evidence."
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
        if (!SteamShimPaths.SamePath(Plan.Record.Exe, SelectedExe.Path))
        {
            Status = "Wait for the analysis of the selected executable to finish.";
            return null;
        }

        if (AppIdError is { } errorMessage)
        {
            Status = errorMessage;
            return null;
        }

        TryParseAppId(out var appId);
        try
        {
            var iniText = Dlc.ApplyTo(Plan.Record.IniText, appId);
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
        var preserveAppId = keepForm && previous is not null && !suggestedAppId && AppIdText != previousAppId;
        if (!preserveTitle)
            Title = plan.Record.Title;
        if (!preserveAppId)
            AppIdText = plan.Record.AppId > 0 ? plan.Record.AppId.ToString() : "";

        if (!keepForm)
            Dlc.LoadProfile(plan.Record.IniText);
        Raise(nameof(DetectedAppId));
        Raise(nameof(TitleChanged));
        NotifyAppId();
    }

    private ExeCandidate FindExecutable(string path, AutoConfigPlan plan)
    {
        var match = Executables.FirstOrDefault(candidate => SteamShimPaths.SamePath(candidate.Path, path));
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
        Title = "";
        AppIdText = "";
        Dlc.LoadProfile("");
        Raise(nameof(DetectedAppId));
        Raise(nameof(TitleChanged));
        NotifyAppId();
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

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        CancelAppLookup();
        lifetime.Cancel();
        catalog.Dispose();
        lifetime.Dispose();
    }
}
