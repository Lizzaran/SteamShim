using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace SteamShim.Shell.ViewModels;

public sealed class DlcEntry : ObservableObject
{
    private string _id = "";
    private string _name = "";

    public string Id
    {
        get => _id;
        set => Set(ref _id, value);
    }

    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }
}

public sealed class InterfaceToggle : ObservableObject
{
    public InterfaceToggle(string name, bool enabled)
    {
        Name = name;
        _enabled = enabled;
    }

    public string Name { get; }

    private bool _enabled;

    public bool Enabled
    {
        get => _enabled;
        set => Set(ref _enabled, value);
    }
}

public sealed partial class ConfigEditorViewModel : ObservableObject
{
    // The loader's own options live in [Loader] ( named after the CONSUMER ).
    // The historical name [SteamShim] is read as a legacy fallback and its
    // keys are migrated into [Loader] on save.
    private const string LoaderSection = "Loader";
    private const string LegacyLoaderSection = "SteamShim";
    private const string MainSection = "Main";
    private const string MiscSection = "Misc";
    private const string InterfacesSection = "Interfaces";
    private const string DlcSection = "DLC";
    private const string WindowTitlePrefix = "SteamShim Configurator - ";

    private IniFile? _model;
    private IDialogs? _dialogs;

    public ConfigEditorViewModel()
    {
        foreach (string name in IniSchema.InterfaceKeys)
        {
            var toggle = new InterfaceToggle(name, enabled: true);
            toggle.PropertyChanged += (_, _) => IsDirty = true;
            Interfaces.Add(toggle);
        }

        Dlcs.CollectionChanged += (_, _) => IsDirty = true;

        OpenCommand = new RelayCommand(() => _ = OpenAsync());
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => IsDirty);
        SaveAsCommand = new RelayCommand(() => _ = SaveAsAsync());
        BrowseExeCommand = new RelayCommand(() =>
            _ = BrowseAsync(path => ExePath = path, "Choose the game executable", "Programs", "*.exe")
        );

        BrowseDllCommand = new RelayCommand(() =>
            _ = BrowseAsync(
                path => DllList = string.IsNullOrWhiteSpace(DllList) ? path : DllList + ";" + path,
                "Choose a DLL",
                "Libraries",
                "*.dll"
            )
        );

        BrowseWorkDirCommand = new RelayCommand(() =>
            _ = BrowseDirAsync(path => WorkDir = path, "Choose a working directory")
        );
        BrowseInstallDirCommand = new RelayCommand(() =>
            _ = BrowseDirAsync(path => InstallDir = path, "Choose the installation directory")
        );
        BrowseDataDirCommand = new RelayCommand(() =>
            _ = BrowseDirAsync(path => DataDirectory = path, "Choose the data directory")
        );
        AddDlcCommand = new RelayCommand(() => Dlcs.Add(TrackDlc(new DlcEntry())));
        RemoveDlcCommand = new RelayCommand(
            () =>
            {
                if (SelectedDlc is not null)
                {
                    Dlcs.Remove(SelectedDlc);
                    SelectedDlc = null;
                }
            },
            () => SelectedDlc is not null
        );

        CopyCliCommand = new RelayCommand(CopyCli);
        ResetToDefaults();
    }

    public ICommand OpenCommand { get; }

    public ICommand SaveCommand { get; }

    public ICommand SaveAsCommand { get; }

    public ICommand BrowseExeCommand { get; }

    public ICommand BrowseDllCommand { get; }

    public ICommand BrowseWorkDirCommand { get; }

    public ICommand BrowseInstallDirCommand { get; }

    public ICommand BrowseDataDirCommand { get; }

    public ICommand AddDlcCommand { get; }

    public ICommand RemoveDlcCommand { get; }

    public ICommand CopyCliCommand { get; }

    public ObservableCollection<InterfaceToggle> Interfaces { get; } = [];

    public ObservableCollection<DlcEntry> Dlcs { get; } = [];

    // ---- Loader section ----

    private string _exePath = "";
    private string _dllList = "";
    private string _injectPattern = "";
    private string _gameArgs = "";
    private string _workDir = "";
    private string _method = "auto";
    private string _bootstrapName = "SteamShim_Attach";
    private string _spoofParent = "explorer.exe";
    private bool _verify;
    private bool _debugMode;
    private string _skipPatterns = "";
    private string _pollMs = "25";
    private string _linger = "5";
    private bool _hidden;
    private bool _noWait;
    private bool _minimize;
    private string _logFile = "";
    private bool _removeSteamAppId;
    private bool _verbose;
    private bool _quiet;

    public string ExePath
    {
        get => _exePath;
        set => SetLoader(ref _exePath, value);
    }
    public string DllList
    {
        get => _dllList;
        set => SetLoader(ref _dllList, value);
    }
    public string InjectPattern
    {
        get => _injectPattern;
        set => SetLoader(ref _injectPattern, value);
    }
    public string GameArgs
    {
        get => _gameArgs;
        set => SetLoader(ref _gameArgs, value);
    }
    public string WorkDir
    {
        get => _workDir;
        set => SetLoader(ref _workDir, value);
    }
    public string Method
    {
        get => _method;
        set => SetLoader(ref _method, value);
    }
    public string BootstrapName
    {
        get => _bootstrapName;
        set => SetLoader(ref _bootstrapName, value);
    }
    public string SpoofParent
    {
        get => _spoofParent;
        set => SetLoader(ref _spoofParent, value);
    }
    public bool Verify
    {
        get => _verify;
        set => SetLoader(ref _verify, value);
    }
    public bool DebugMode
    {
        get => _debugMode;
        set => SetLoader(ref _debugMode, value);
    }
    public string SkipPatterns
    {
        get => _skipPatterns;
        set => SetLoader(ref _skipPatterns, value);
    }
    public string PollMs
    {
        get => _pollMs;
        set => SetLoader(ref _pollMs, value);
    }
    public string Linger
    {
        get => _linger;
        set => SetLoader(ref _linger, value);
    }
    public bool Hidden
    {
        get => _hidden;
        set => SetLoader(ref _hidden, value);
    }
    public bool NoWait
    {
        get => _noWait;
        set => SetLoader(ref _noWait, value);
    }
    public bool Minimize
    {
        get => _minimize;
        set => SetLoader(ref _minimize, value);
    }
    public string LogFile
    {
        get => _logFile;
        set => SetLoader(ref _logFile, value);
    }

    public string[] Methods => IniSchema.Methods;

    // ---- Steam fix sections ----

    private string _realAppId = "";
    private string _fakeAppId = "480";
    private string _language = "english";
    private string _buildId = "0";
    private string _installDir = "";
    private bool _unlockAllDlc;
    private bool _hideModule = true;
    private bool _overlay = true;
    private bool _photonIntegration;
    private bool _strictInterfaces;
    private string _dataDirectory = "";

    public string RealAppId
    {
        get => _realAppId;
        set => SetDirty(ref _realAppId, value);
    }
    public string FakeAppId
    {
        get => _fakeAppId;
        set => SetDirty(ref _fakeAppId, value);
    }
    public string Language
    {
        get => _language;
        set => SetDirty(ref _language, value);
    }
    public string BuildId
    {
        get => _buildId;
        set => SetDirty(ref _buildId, value);
    }
    public string InstallDir
    {
        get => _installDir;
        set => SetDirty(ref _installDir, value);
    }
    public bool UnlockAllDlc
    {
        get => _unlockAllDlc;
        set => SetDirty(ref _unlockAllDlc, value);
    }
    public bool HideModule
    {
        get => _hideModule;
        set => SetDirty(ref _hideModule, value);
    }
    public bool Overlay
    {
        get => _overlay;
        set => SetDirty(ref _overlay, value);
    }
    public bool PhotonIntegration
    {
        get => _photonIntegration;
        set => SetDirty(ref _photonIntegration, value);
    }

    // Steam relaunch handling ( loader ): GoldSrc and friends relaunch
    // themselves through Steam when a shipped steam_appid.txt is present;
    // moving that file aside ( RemoveSteamAppId ) is the defense. The
    // historical write option was removed.
    public bool RemoveSteamAppId
    {
        get => _removeSteamAppId;
        set => SetLoader(ref _removeSteamAppId, value);
    }

    public bool Verbose
    {
        get => _verbose;
        set => SetLoader(ref _verbose, value);
    }

    public bool Quiet
    {
        get => _quiet;
        set => SetLoader(ref _quiet, value);
    }

    // Strict switches ( fix ): conservative modes for compatibility testing.
    public bool StrictInterfaces
    {
        get => _strictInterfaces;
        set => SetDirty(ref _strictInterfaces, value);
    }

    /// <summary>[Reconstruction] DataDirectory override ( empty = default ).</summary>
    public string DataDirectory
    {
        get => _dataDirectory;
        set => SetDirty(ref _dataDirectory, value);
    }

    // ---- State ----

    private DlcEntry? _selectedDlc;
    private bool _isDirty;
    private string _filePath = "";
    private string _status = "New configuration";
    private string _warnings = "";
    private string _cliPreview = "";
    private string _windowTitle = WindowTitlePrefix + "untitled";

    public DlcEntry? SelectedDlc
    {
        get => _selectedDlc;
        set
        {
            if (Set(ref _selectedDlc, value))
            {
                (RemoveDlcCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsDirty
    {
        get => _isDirty;
        private set
        {
            if (Set(ref _isDirty, value))
            {
                (SaveCommand as RelayCommand)?.RaiseCanExecuteChanged();
                Raise(nameof(WindowTitle));
            }
        }
    }

    public string FilePath
    {
        get => _filePath;
        private set => Set(ref _filePath, value);
    }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public string Warnings
    {
        get => _warnings;
        private set => Set(ref _warnings, value);
    }

    public string CliPreview
    {
        get => _cliPreview;
        private set => Set(ref _cliPreview, value);
    }

    public string WindowTitle
    {
        get => _windowTitle;
        private set => Set(ref _windowTitle, value);
    }

    public void AttachDialogs(IDialogs dialogs) => _dialogs = dialogs;

    private DlcEntry TrackDlc(DlcEntry entry)
    {
        entry.PropertyChanged += (_, _) => IsDirty = true;
        return entry;
    }

    // ---- Logic ----

    private bool SetLoader<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        bool changed = SetDirty(ref field, value, name);
        if (changed)
        {
            UpdateCliPreview();
        }

        return changed;
    }

    private bool SetDirty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        bool changed = Set(ref field, value, name);
        if (changed)
        {
            IsDirty = true;
        }

        return changed;
    }

    private void ResetToDefaults()
    {
        _model = null;
        FilePath = "";
        WindowTitle = WindowTitlePrefix + "untitled";
        RealAppId = "";
        FakeAppId = "480";
        Language = "english";
        BuildId = "0";
        InstallDir = "";
        UnlockAllDlc = false;
        HideModule = true;
        Overlay = true;
        PhotonIntegration = false;
        foreach (InterfaceToggle toggle in Interfaces)
        {
            toggle.Enabled = true;
        }

        Dlcs.Clear();
        ExePath = "";
        DllList = "";
        InjectPattern = "";
        GameArgs = "";
        WorkDir = "";
        Method = "auto";
        BootstrapName = "SteamShim_Attach";
        SpoofParent = "explorer.exe";
        Verify = true;
        DebugMode = false;
        SkipPatterns = "";
        PollMs = "25";
        Linger = "5";
        Hidden = false;
        NoWait = false;
        Minimize = false;
        LogFile = "";
        RemoveSteamAppId = false;
        Verbose = false;
        Quiet = false;
        StrictInterfaces = false;
        DataDirectory = "";
        IsDirty = false;
        Warnings = "";
        UpdateCliPreview();
    }

    public async Task<bool> CanLeaveAsync(Func<Task<bool>>? save = null)
    {
        if (!IsDirty)
        {
            return true;
        }
        if (_dialogs is null)
        {
            return false;
        }
        var choice = await _dialogs.AskUnsavedAsync();
        return choice switch
        {
            UnsavedChoice.Save => await (save ?? SaveAsync)(),
            UnsavedChoice.Discard => true,
            _ => false,
        };
    }

    public async Task OpenAsync(string? path = null)
    {
        try
        {
            if (path is null && _dialogs is not null)
            {
                path = await _dialogs.PickOpenFile("Open SteamShim.ini", "SteamShim configuration", "*.ini");
            }
            if (path is null || !await CanLeaveAsync())
            {
                return;
            }

            LoadFrom(path);
        }
        catch (Exception error)
        {
            await ReportFailureAsync("Open failed", error.Message);
        }
    }

    public void LoadFrom(string path) => LoadModel(IniFile.Load(path));

    public void LoadText(string text) => LoadModel(IniFile.Parse(text));

    private static void ValidateBooleans(IniFile ini)
    {
        void Check(string section, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (ini.Get(section, key) is { } raw && !IniSchema.IsValidBool(raw))
                {
                    throw new InvalidDataException(
                        $"Invalid [{section}] {key}. Use true/false, yes/no, on/off or 1/0."
                    );
                }
            }
        }
        foreach (var section in new[] { LoaderSection, LegacyLoaderSection })
        {
            Check(section, "Verify", "Debug", "Hidden", "NoWait", "RemoveSteamAppId", "Verbose", "Quiet");
        }
        Check(MainSection, "UnlockAllDLC");
        Check(MiscSection, "HideModule", "Overlay", "PhotonIntegration", "StrictInterfaces");
        Check(InterfacesSection, IniSchema.InterfaceKeys);
    }

    private void LoadModel(IniFile ini)
    {
        ini.ValidateForEditing();
        ValidateBooleans(ini);
        var path = ini.Path;
        _model = ini;
        Status = path.Length == 0 ? "Game settings" : $"Opened {Path.GetFileName(path)}";
        FilePath = path;
        WindowTitle = WindowTitlePrefix + Path.GetFileName(path);

        // Legacy INIs keep their loader keys under [SteamShim]: read from
        // there when [Loader] has no such key yet ( saves migrate them ).
        string LoaderKey(string key) =>
            ini.Get(LoaderSection, key) ?? ini.Get(LegacyLoaderSection, key) ?? "";

        ExePath = LoaderKey("Exe");
        DllList = LoaderKey("Dll");
        InjectPattern = LoaderKey("Inject");
        GameArgs = LoaderKey("Args");
        WorkDir = LoaderKey("WorkDir");
        Method = ini.Get(LoaderSection, "Method") ?? ini.Get(LegacyLoaderSection, "Method") ?? "auto";
        BootstrapName = ini.Get(LoaderSection, "Bootstrap")
            ?? ini.Get(LegacyLoaderSection, "Bootstrap")
            ?? "SteamShim_Attach";
        SpoofParent = ini.Get(LoaderSection, "SpoofParent")
            ?? ini.Get(LegacyLoaderSection, "SpoofParent")
            ?? "explorer.exe";
        Verify = IniSchema.FromIni(
            ini.Get(LoaderSection, "Verify") ?? ini.Get(LegacyLoaderSection, "Verify")
        );
        DebugMode = IniSchema.FromIni(
            ini.Get(LoaderSection, "Debug") ?? ini.Get(LegacyLoaderSection, "Debug")
        );
        SkipPatterns = LoaderKey("Skip");
        PollMs = ini.Get(LoaderSection, "PollMs") ?? ini.Get(LegacyLoaderSection, "PollMs") ?? "25";
        Linger = ini.Get(LoaderSection, "Linger") ?? ini.Get(LegacyLoaderSection, "Linger") ?? "5";
        Hidden = IniSchema.FromIni(
            ini.Get(LoaderSection, "Hidden") ?? ini.Get(LegacyLoaderSection, "Hidden")
        );
        NoWait = IniSchema.FromIni(
            ini.Get(LoaderSection, "NoWait") ?? ini.Get(LegacyLoaderSection, "NoWait")
        );
        LogFile = LoaderKey("Log");
        RemoveSteamAppId = IniSchema.FromIni(
            ini.Get(LoaderSection, "RemoveSteamAppId") ?? ini.Get(LegacyLoaderSection, "RemoveSteamAppId")
        );
        Verbose = IniSchema.FromIni(
            ini.Get(LoaderSection, "Verbose") ?? ini.Get(LegacyLoaderSection, "Verbose")
        );
        Quiet = IniSchema.FromIni(ini.Get(LoaderSection, "Quiet") ?? ini.Get(LegacyLoaderSection, "Quiet"));
        Minimize = IniSchema.FromIni(
            ini.Get(LoaderSection, "Minimize") ?? ini.Get(LegacyLoaderSection, "Minimize")
        );

        RealAppId = ini.Get(MainSection, "RealAppId") ?? "";
        FakeAppId = ini.Get(MainSection, "FakeAppId") ?? "480";
        Language = ini.Get(MainSection, "Language") ?? "english";
        BuildId = ini.Get(MainSection, "BuildId") ?? "0";
        InstallDir = ini.Get(MainSection, "InstallDir") ?? "";
        UnlockAllDlc = IniSchema.FromIni(ini.Get(MainSection, "UnlockAllDLC"));
        HideModule = IniSchema.FromIni(ini.Get(MiscSection, "HideModule"));
        Overlay = IniSchema.FromIni(ini.Get(MiscSection, "Overlay"));
        PhotonIntegration = IniSchema.FromIni(ini.Get(MiscSection, "PhotonIntegration"));
        StrictInterfaces = IniSchema.FromIni(ini.Get(MiscSection, "StrictInterfaces"));
        DataDirectory = ini.Get("Reconstruction", "DataDirectory") ?? "";

        foreach (InterfaceToggle toggle in Interfaces)
        {
            string? raw = ini.Get(InterfacesSection, toggle.Name);
            toggle.Enabled = raw is null || IniSchema.FromIni(raw);
        }

        SelectedDlc = null;
        Dlcs.Clear();
        foreach (KeyValuePair<string, string> entry in ini.Section(DlcSection))
        {
            Dlcs.Add(TrackDlc(new DlcEntry { Id = entry.Key, Name = entry.Value }));
        }

        IsDirty = false;
        Warnings = "";
        UpdateCliPreview();
    }

    public Task<bool> SaveAsync() =>
        string.IsNullOrEmpty(_model?.Path) ? SaveAsAsync() : SaveToAsync(_model.Path);

    public async Task<bool> SaveAsAsync()
    {
        if (_dialogs is null)
        {
            return false;
        }
        try
        {
            var path = await _dialogs.PickSaveFile(
                "Save SteamShim.ini",
                string.IsNullOrEmpty(_model?.Path) ? "SteamShim.ini" : Path.GetFileName(_model.Path),
                "SteamShim configuration",
                "*.ini"
            );
            return path is not null && await SaveToAsync(path);
        }
        catch (Exception error)
        {
            await ReportFailureAsync("Save failed", error.Message);
            return false;
        }
    }

    private async Task<IniFile?> PrepareSaveAsync()
    {
        var errors = Validate();
        if (errors.Count > 0)
        {
            await ReportFailureAsync("Invalid values", string.Join("\n", errors));
            return null;
        }

        try
        {
            var ini = _model?.Copy() ?? new IniFile();
            ApplyToModel(ini);
            return ini;
        }
        catch (ArgumentException error)
        {
            await ReportFailureAsync("Invalid values", error.Message);
            return null;
        }
    }

    private Task ReportFailureAsync(string title, string message)
    {
        Status = message;
        return _dialogs?.ShowError(title, message) ?? Task.CompletedTask;
    }

    public async Task<string?> GetValidatedTextAsync()
    {
        var ini = await PrepareSaveAsync();
        return ini?.ToString();
    }

    public async Task<bool> SaveToAsync(string path)
    {
        var ini = await PrepareSaveAsync();
        if (ini is null)
        {
            return false;
        }

        try
        {
            ini.Save(path);
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            )
        {
            await ReportFailureAsync("Save failed", error.Message);
            return false;
        }

        _model = ini;
        FilePath = ini.Path;
        WindowTitle = WindowTitlePrefix + Path.GetFileName(ini.Path);
        IsDirty = false;
        Warnings = BuildWarnings();
        Status = $"Saved {Path.GetFileName(path)}" + (Warnings.Length > 0 ? "  (with notes)" : "");
        return true;
    }

    /// <summary>Strict errors - these block saving.</summary>
    private List<string> Validate()
    {
        var errors = new List<string>();
        if (
            !string.IsNullOrWhiteSpace(RealAppId)
            && (!uint.TryParse(RealAppId, out uint realAppId) || realAppId == 0)
        )
        {
            errors.Add("[Main] RealAppId: must be a number greater than 0.");
        }

        if (!string.IsNullOrWhiteSpace(FakeAppId) && !uint.TryParse(FakeAppId, out _))
        {
            errors.Add("[Main] FakeAppId: must be a number.");
        }

        if (!string.IsNullOrWhiteSpace(BuildId) && !int.TryParse(BuildId, out _))
        {
            errors.Add("[Main] BuildId: must be a number.");
        }

        if (!IniSchema.IsValidMethod(Method))
        {
            errors.Add("[Loader] Method: allowed values are " + string.Join(", ", IniSchema.Methods) + ".");
        }

        if (!int.TryParse(PollMs, out _))
        {
            errors.Add("[Loader] PollMs: must be a number.");
        }

        if (!int.TryParse(Linger, out _))
        {
            errors.Add("[Loader] Linger: must be a number.");
        }

        var seenIds = new HashSet<uint>();
        foreach (DlcEntry dlc in Dlcs)
        {
            if (string.IsNullOrWhiteSpace(dlc.Id) && string.IsNullOrWhiteSpace(dlc.Name))
            {
                continue;
            }
            if (!uint.TryParse(dlc.Id, out var id))
            {
                errors.Add($"[DLC] '{dlc.Id}': enter a numeric ID or remove the row.");
            }
            else if (!seenIds.Add(id))
            {
                errors.Add($"[DLC] Duplicate entry '{dlc.Id}'.");
            }
        }

        return errors;
    }

    /// <summary>Soft hints - these do NOT block (paths may only exist later).</summary>
    private string BuildWarnings()
    {
        var notes = new List<string>();
        if (ExePath.Length > 0 && !File.Exists(ExePath))
        {
            notes.Add("Target executable does not exist (yet).");
        }

        foreach (
            string dll in DllList.Split(
                ';',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        )
        {
            if (!File.Exists(dll))
            {
                notes.Add($"DLL not found: {dll}");
            }
        }

        if (RealAppId.Length == 0)
        {
            notes.Add("RealAppId is empty - SteamShim.dll strictly requires it.");
        }

        if (!HideModule)
        {
            notes.Add("Module cloaking is off (HideModule=false).");
        }

        if (!Overlay)
        {
            notes.Add("Steam overlay is off (Overlay=false).");
        }

        return string.Join("   ", notes);
    }

    private void ApplyToModel(IniFile ini)
    {
        ini.Set(LoaderSection, "Exe", ExePath);
        ini.Set(LoaderSection, "Dll", DllList);
        ini.Set(LoaderSection, "Inject", InjectPattern);
        ini.Set(LoaderSection, "Method", string.IsNullOrWhiteSpace(Method) ? "auto" : Method);
        ini.Set(LoaderSection, "Bootstrap", BootstrapName);
        ini.Set(LoaderSection, "SpoofParent", SpoofParent);
        ini.Set(LoaderSection, "Verify", IniSchema.ToIni(Verify));
        ini.Set(LoaderSection, "Debug", IniSchema.ToIni(DebugMode));
        ini.Set(LoaderSection, "Args", GameArgs);
        ini.Set(LoaderSection, "WorkDir", WorkDir);
        ini.Set(LoaderSection, "Skip", SkipPatterns);
        ini.Set(LoaderSection, "PollMs", int.TryParse(PollMs, out int pollMs) ? pollMs.ToString() : "25");
        ini.Set(LoaderSection, "Linger", int.TryParse(Linger, out int linger) ? linger.ToString() : "5");
        ini.Set(LoaderSection, "Hidden", IniSchema.ToIni(Hidden));
        ini.Set(LoaderSection, "NoWait", IniSchema.ToIni(NoWait));
        ini.Set(LoaderSection, "Log", LogFile);
        ini.Set(LoaderSection, "RemoveSteamAppId", IniSchema.ToIni(RemoveSteamAppId));
        ini.Set(LoaderSection, "Verbose", IniSchema.ToIni(Verbose));
        ini.Set(LoaderSection, "Quiet", IniSchema.ToIni(Quiet));
        ini.Set(LoaderSection, "Minimize", IniSchema.ToIni(Minimize));

        // The write option died ( no-op under injection ): scrub the dead key
        // wherever an earlier build left it ( current and legacy section ).
        ini.Remove(LoaderSection, "SteamAppIdFile");
        ini.Remove(LegacyLoaderSection, "SteamAppIdFile");

        // Migrate legacy loader keys: everything the editor manages moves into
        // [Loader]; stale [SteamShim] copies would only confuse later reads.
        foreach (
            string loaderKey in new[]
            {
                "Exe",
                "Dll",
                "Inject",
                "Args",
                "WorkDir",
                "Method",
                "Bootstrap",
                "SpoofParent",
                "Skip",
                "PollMs",
                "Linger",
                "Hidden",
                "NoWait",
                "Minimize",
                "Log",
                "RemoveSteamAppId",
                "Verbose",
                "Quiet",
                "Verify",
                "Debug",
            }
        )
        {
            ini.Remove(LegacyLoaderSection, loaderKey);
        }

        ini.Set(MainSection, "RealAppId", RealAppId);
        ini.Set(MainSection, "FakeAppId", FakeAppId);
        ini.Set(MainSection, "Language", Language);
        ini.Set(MainSection, "BuildId", BuildId);
        ini.Set(MainSection, "InstallDir", InstallDir);
        ini.Set(MainSection, "UnlockAllDLC", IniSchema.ToIni(UnlockAllDlc));

        ini.Set(MiscSection, "HideModule", IniSchema.ToIni(HideModule));
        ini.Set(MiscSection, "Overlay", IniSchema.ToIni(Overlay));
        ini.Set(MiscSection, "PhotonIntegration", IniSchema.ToIni(PhotonIntegration));
        ini.Set(MiscSection, "StrictInterfaces", IniSchema.ToIni(StrictInterfaces));
        if (DataDirectory.Trim().Length > 0)
        {
            ini.Set("Reconstruction", "DataDirectory", DataDirectory.Trim());
        }
        else
        {
            ini.Remove("Reconstruction", "DataDirectory");
        }

        foreach (InterfaceToggle toggle in Interfaces)
        {
            ini.Set(InterfacesSection, toggle.Name, IniSchema.ToIni(toggle.Enabled));
        }

        // Keep original positions, comments and explicit empty names.
        var keys = Dlcs.Select(d => d.Id.Trim()).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in ini.Section(DlcSection).Where(e => !keys.Contains(e.Key)).ToList())
        {
            ini.Remove(DlcSection, entry.Key);
        }

        foreach (DlcEntry dlc in Dlcs.Where(d => d.Id.Trim().Length > 0))
        {
            ini.SetValue(DlcSection, dlc.Id.Trim(), dlc.Name);
        }
    }

    private async Task BrowseAsync(
        Action<string> apply,
        string title,
        string patternName,
        params string[] patterns
    )
    {
        string? path = await (
            _dialogs?.PickOpenFile(title, patternName, patterns) ?? Task.FromResult<string?>(null)
        );
        if (path is not null)
        {
            apply(path);
        }
    }

    private async Task BrowseDirAsync(Action<string> apply, string title)
    {
        string? path = await (_dialogs?.PickDirectory(title) ?? Task.FromResult<string?>(null));
        if (path is not null)
        {
            apply(path);
        }
    }

    private void CopyCli()
    {
        try
        {
            if (CliPreview.Length > 0)
            {
                var clipboard =
                    Avalonia.Application.Current?.ApplicationLifetime
                    as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
                // Avalonia 12: SetTextAsync moved to ClipboardExtensions.
                if (clipboard?.MainWindow?.Clipboard is { } target)
                {
                    Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(target, CliPreview);
                }
                Status = "CLI command copied to the clipboard.";
            }
        }
        catch
        {
            // The clipboard can fail on some platforms - not critical.
        }
    }

    private void UpdateCliPreview() =>
        CliPreview = IniSchema.BuildCli(
            "SteamShimLoader.exe",
            ExePath,
            DllList,
            InjectPattern,
            Method,
            BootstrapName,
            SpoofParent,
            Verify,
            DebugMode,
            GameArgs,
            SkipPatterns,
            int.TryParse(Linger, out int linger) ? linger : 5,
            Hidden,
            NoWait,
            LogFile,
            RemoveSteamAppId,
            Verbose,
            Quiet,
            Minimize,
            WorkDir,
            int.TryParse(PollMs, out int pollMs) ? pollMs : 25
        );
}
