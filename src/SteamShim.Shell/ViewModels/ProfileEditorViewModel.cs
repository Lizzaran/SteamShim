using System.Collections.ObjectModel;
using System.ComponentModel;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Profiles;

namespace SteamShim.Shell.ViewModels;

public sealed partial class ProfileEditorViewModel : ObservableObject
{
    private IDialogs? dialogs;
    private Profile profile;
    private Preferences draft = new();
    private bool updatingInterfaces;
    private bool documentBusy;

    // Dialogs can finish after the editor has switched documents, even when
    // the same Profile instance is loaded a second time.
    private long documentVersion;
    private long draftVersion;

    public ProfileEditorViewModel()
        : this(new Profile()) { }

    internal ProfileEditorViewModel(Profile source)
    {
        profile = source;
        ResetCommand = new RelayCommand(key => Reset(key as string));
        BrowseInstallDirCommand = Browse(
            d => d.PickDirectory("Installation directory"),
            nameof(InstallDir),
            p => InstallDir = p
        );
        BrowseDataDirCommand = Browse(
            d => d.PickDirectory("Data directory"),
            nameof(DataDirectory),
            p => DataDirectory = p
        );
        BrowseFolderCommand = Browse(
            d => d.PickDirectory("Working directory"),
            nameof(WorkingFolder),
            p => WorkingFolder = p
        );
        BrowseGameCommand = Browse(
            d => d.PickOpenFile("Select game file", "Application", "*.exe"),
            nameof(Executable),
            p => Executable = p
        );
        OpenCommand = RelayCommand.Async(OpenAsync, () => !documentBusy);
        SaveCommand = RelayCommand.Async(() => SaveAsync(false), () => IsDirty && !documentBusy);
        SaveAsCommand = RelayCommand.Async(() => SaveAsync(true), () => !documentBusy);
        AddOns = new AddOnEditor(() => AppId, Changed);
        Load(source);
    }

    private RelayCommand Browse(Func<IDialogs, Task<string?>> pick, string property, Action<string> assign) =>
        RelayCommand.Async(async () =>
        {
            if (dialogs is not { } host)
                return;
            var version = documentVersion;
            // A user may edit the field and then restore its original value.
            // Observe that field only so unrelated edits can still coexist.
            var edited = false;
            void FieldChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == property)
                    edited = true;
            }

            string? path;
            PropertyChanged += FieldChanged;
            try
            {
                path = await pick(host);
            }
            catch (Exception error)
            {
                if (!edited && version == documentVersion)
                    await DesktopInfo.ReportAsync(host, "profile-browse", "Selection failed", error);
                return;
            }
            finally
            {
                PropertyChanged -= FieldChanged;
            }
            if (path != null && !edited && version == documentVersion)
                assign(path);
        });

    public void AttachDialogs(IDialogs d)
    {
        if (ReferenceEquals(dialogs, d))
            return;
        dialogs = d;
        documentVersion++;
        draftVersion++;
    }

    internal void DetachDialogs(IDialogs owner)
    {
        if (!ReferenceEquals(dialogs, owner))
            return;
        dialogs = null;
        documentVersion++;
        draftVersion++;
    }

    // Opening, saving and closing all own the same document. Only the active
    // decision may request a nested save before switching or closing a profile.
    private async Task<bool> RunDocumentActionAsync(Func<Task<bool>> action)
    {
        if (documentBusy)
            return false;
        try
        {
            SetDocumentBusy(true);
            return await action();
        }
        finally
        {
            SetDocumentBusy(false);
        }
    }

    private void SetDocumentBusy(bool value)
    {
        documentBusy = value;
        OpenCommand.RaiseCanExecuteChanged();
        SaveCommand.RaiseCanExecuteChanged();
        SaveAsCommand.RaiseCanExecuteChanged();
    }

    public RelayCommand OpenCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand SaveAsCommand { get; }
    public RelayCommand BrowseInstallDirCommand { get; }
    public RelayCommand BrowseDataDirCommand { get; }
    public RelayCommand BrowseGameCommand { get; }
    public RelayCommand BrowseFolderCommand { get; }
    public IReadOnlyList<InterfaceChoice> Interfaces { get; private set; } = [];
    public bool AllInterfaces
    {
        get => Interfaces.Count > 0 && Interfaces.All(item => item.Enabled);
        set
        {
            if (updatingInterfaces || value == AllInterfaces)
                return;
            updatingInterfaces = true;
            try
            {
                foreach (var item in Interfaces)
                    item.Enabled = value;
            }
            finally
            {
                updatingInterfaces = false;
            }
            InterfacesChanged();
        }
    }

    public string InterfaceSummary =>
        $"{Interfaces.Count(item => item.Enabled)} of {Interfaces.Count} selected";
    public string InterfaceOffLabel => Interfaces.Any(item => item.Enabled) ? "Mixed" : "Off";

    private void InterfacesChanged()
    {
        if (updatingInterfaces)
            return;
        Raise(nameof(AllInterfaces));
        Raise(nameof(InterfaceSummary));
        Raise(nameof(InterfaceOffLabel));
        Changed();
    }

    public AddOnEditor AddOns { get; }
    public bool HasDlc => AddOns.HasDlc;
    public ObservableCollection<AddOnRow> Dlcs => AddOns.Dlcs;
    public RelayCommand AddDlcCommand => AddOns.AddDlcCommand;
    public RelayCommand UndoDlcCommand => AddOns.UndoDlcCommand;

    internal void ClearDlc() => AddOns.ClearDlc();

    public string Language
    {
        get => draft.Language;
        set => Update(draft with { Language = value ?? "" });
    }
    public string BuildId
    {
        get => draft.BuildId;
        set => Update(draft with { BuildId = value ?? "" });
    }
    public string InstallDir
    {
        get => draft.InstallDir;
        set => Update(draft with { InstallDir = value ?? "" });
    }
    public string DataDirectory
    {
        get => draft.DataDirectory;
        set => Update(draft with { DataDirectory = value ?? "" });
    }
    public string Executable
    {
        get => draft.Executable;
        set => Update(draft with { Executable = value ?? "" });
    }
    public string WorkingFolder
    {
        get => draft.WorkingFolder;
        set => Update(draft with { WorkingFolder = value ?? "" });
    }
    public string Arguments
    {
        get => draft.Arguments;
        set => Update(draft with { Arguments = value ?? "" });
    }
    public string AppId
    {
        get => draft.AppId;
        set
        {
            if (AppId == value)
                return;
            Update(draft with { AppId = value ?? "" });
            AddOns.CancelDlcImport();
        }
    }
    public bool Overlay
    {
        get => draft.Overlay;
        set => Update(draft with { Overlay = value });
    }

    // ---- Steam fix ----
    public string FakeAppId
    {
        get => draft.FakeAppId;
        set => Update(draft with { FakeAppId = value ?? "" });
    }
    public bool UnlockAllDlc
    {
        get => draft.UnlockAllDlc;
        set => Update(draft with { UnlockAllDlc = value });
    }
    public bool HideModule
    {
        get => draft.HideModule;
        set => Update(draft with { HideModule = value });
    }
    public bool PhotonIntegration
    {
        get => draft.PhotonIntegration;
        set => Update(draft with { PhotonIntegration = value });
    }

    // ---- Loader options ----
    public string Method
    {
        get => draft.Method;
        set => Update(draft with { Method = value ?? "auto" });
    }

    // Factual descriptions of the injection methods - the auto chain order is
    // the loader's Injector.cs fallback sequence ( loadlib -> nt -> apc -> hijack ).
    public string MethodHelp =>
        Method switch
        {
            "loadlib" =>
                "loadlib - the classic path: CreateRemoteThread calls LoadLibraryW inside the game. Works with most games; guards that block remote threads can stop it.",
            "nt" =>
                "nt - NtCreateThreadEx: the thread-creation syscall one level below CreateRemoteThread. The first fallback when loadlib is blocked.",
            "apc" =>
                "apc - QueueUserAPC: queues the start into an existing game thread instead of creating a new one. No new thread appears in the process.",
            "hijack" =>
                "hijack - thread-context hijack: borrows a suspended thread's registers and restores them after the call. The most delicate path - use for diagnostics only.",
            _ =>
                "auto - tries loadlib, then nt, apc and hijack: every step runs only when the previous one failed. The default and the proven matrix setting.",
        };

    public string Dlls
    {
        get => draft.Dlls;
        set => Update(draft with { Dlls = value ?? "" });
    }
    public string Inject
    {
        get => draft.Inject;
        set => Update(draft with { Inject = value ?? "" });
    }
    public string Bootstrap
    {
        get => draft.Bootstrap;
        set => Update(draft with { Bootstrap = value ?? "" });
    }
    public string SpoofParent
    {
        get => draft.SpoofParent;
        set => Update(draft with { SpoofParent = value ?? "" });
    }
    public string Log
    {
        get => draft.Log;
        set => Update(draft with { Log = value ?? "" });
    }
    public string PollMs
    {
        get => draft.PollMs;
        set => Update(draft with { PollMs = value ?? "" });
    }
    public string Linger
    {
        get => draft.Linger;
        set => Update(draft with { Linger = value ?? "" });
    }
    public bool Verify
    {
        get => draft.Verify;
        set => Update(draft with { Verify = value });
    }
    public bool Debug
    {
        get => draft.Debug;
        set => Update(draft with { Debug = value });
    }
    public bool ShowConsole
    {
        get => draft.ShowConsole;
        set => Update(draft with { ShowConsole = value });
    }
    public bool Minimize
    {
        get => draft.Minimize;
        set => Update(draft with { Minimize = value });
    }
    public bool NoWait
    {
        get => draft.NoWait;
        set => Update(draft with { NoWait = value });
    }
    public bool Verbose
    {
        get => draft.Verbose;
        set => Update(draft with { Verbose = value });
    }
    public bool Quiet
    {
        get => draft.Quiet;
        set => Update(draft with { Quiet = value });
    }
    public bool RemoveSteamAppId
    {
        get => draft.RemoveSteamAppId;
        set => Update(draft with { RemoveSteamAppId = value });
    }

    private IEnumerable<string> SelectedInterfaces => Interfaces.Where(i => i.Enabled).Select(i => i.Name);
    public bool IsDirty { get; private set; }

    public string FilePath => profile.Path ?? "";

    public string DefaultDataDirectory =>
        ProfileNumbers.TryId(AppId, out var appId) ? DataDirectoryPath.Default(appId) : "";

    public string DataPath
    {
        get
        {
            var value = DataDirectory.Length == 0 ? DefaultDataDirectory : DataDirectory;
            if (value.Length == 0 || DataError != null)
                return "";
            try
            {
                return profile.ResolveDataPath(value);
            }
            catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException)
            {
                return "";
            }
        }
    }

    internal string ExplorerPath(string value) => profile.ExplorerPath(value, InstallDir);

    public string ProfileName =>
        !string.IsNullOrWhiteSpace(profile.GameTitle) ? profile.GameTitle
        : FilePath.Length > 0 ? Path.GetFileName(FilePath)
        : "Untitled configuration";
    public string ProfileMode =>
        profile.IsStandaloneIni ? "Standalone"
        : profile.IsManaged ? "Managed"
        : "Local profile";
    public string WindowTitle =>
        "SteamShim Configurator" + (FilePath.Length == 0 ? "" : " — " + ProfileName) + (IsDirty ? " *" : "");

    private void Update(
        Preferences next,
        [System.Runtime.CompilerServices.CallerMemberName] string? property = null
    )
    {
        if (draft == next)
            return;
        draft = next;
        Raise(property);
        Changed();
    }

    private void Changed()
    {
        draftVersion++;
        // One comparison per edit, independent of how often the UI reads the property.
        UpdateFields();
        var changed =
            LaunchDirty || EmulationDirty || StealthDirty || InjectionDirty || InterfacesDirty || DlcDirty;
        if (changed == IsDirty)
            return;
        IsDirty = changed;
        Raise(nameof(IsDirty));
        Raise(nameof(WindowTitle));
        SaveCommand.RaiseCanExecuteChanged();
    }

    // A response belongs to the exact draft shown to the user. Checking only the
    // number of rows would miss edits and replacements of equal-length lists.
    internal async Task<T> ReadDraftDialogAsync<T>(Func<Task<T>> show, T canceled, string errorTitle)
    {
        var version = draftVersion;
        var host = dialogs;
        try
        {
            var result = await show();
            return version == draftVersion && ReferenceEquals(host, dialogs) ? result : canceled;
        }
        catch (Exception error)
        {
            if (version == draftVersion && host != null && ReferenceEquals(host, dialogs))
                await DesktopInfo.ReportAsync(host, "profile-prompt", errorTitle, error);
            return canceled;
        }
    }

    public Task<bool> CanLeaveAsync() => RunDocumentActionAsync(ConfirmLeaveAsync);

    private async Task<bool> ConfirmLeaveAsync()
    {
        if (!IsDirty)
            return true;
        if (dialogs is not { } host)
            return false;
        var choice = await ReadDraftDialogAsync(
            host.AskUnsavedAsync,
            UnsavedChoice.Cancel,
            "Could not confirm changes"
        );
        return choice switch
        {
            UnsavedChoice.Save => await SaveCoreAsync(false) && !IsDirty,
            UnsavedChoice.Discard => true,
            _ => false,
        };
    }

    internal void Load(Profile source)
    {
        documentVersion++;
        draftVersion++;
        // Keep the bound collection stable. Replacing it lets the two-way ComboBox
        // write the old selection into a profile that has just been opened.
        if (!LanguageOptions.Contains(source.Saved.Language))
            LanguageOptions.Add(source.Saved.Language);
        profile = source;
        draft = source.Saved;
        Interfaces = Profile
            .InterfaceNames.Select(name => new InterfaceChoice(
                name,
                draft.Interfaces.Contains(name),
                InterfacesChanged
            ))
            .ToList();
        AddOns.Load(draft.Dlc);
        IsDirty = false;
        UpdateFields();
        RaiseAll();
        SaveCommand.RaiseCanExecuteChanged();
    }

    public Task OpenAsync() => RunDocumentActionAsync(OpenCoreAsync);

    private async Task<bool> OpenCoreAsync()
    {
        if (dialogs is not { } host)
            return false;
        var version = documentVersion;
        try
        {
            var active = profile;
            var path = await host.PickOpenFile("Open profile", "Profiles", "*.ini", "*.json");
            if (
                path == null
                || version != documentVersion
                || !await ConfirmLeaveAsync()
                || !ReferenceEquals(host, dialogs)
                || !ReferenceEquals(active, profile)
            )
                return false;
            // A save approved in the unsaved-changes prompt advances the version.
            version = documentVersion;
            Load(Profile.Open(path));
            return true;
        }
        catch (Exception e)
        {
            if (version == documentVersion && ReferenceEquals(host, dialogs))
                await DesktopInfo.ReportAsync(host, "profile-open", "Open failed", e);
            return false;
        }
    }

    private Preferences CurrentValues() =>
        draft with
        {
            Interfaces = SelectedInterfaces.ToArray(),
            Dlc = Dlcs.Select(x => x.Value).ToArray(),
        };

    public Task<bool> SaveAsync(bool saveAs) => RunDocumentActionAsync(() => SaveCoreAsync(saveAs));

    private async Task<bool> SaveCoreAsync(bool saveAs)
    {
        if (dialogs is not { } host)
            return false;
        var version = documentVersion;
        void ValidatePaths()
        {
            if (InvalidEditedPath is { } field)
                throw new InvalidDataException(
                    $"Correct the invalid Windows path in “{field}” before saving."
                );
        }
        try
        {
            ValidatePaths();
            var path = profile.Path;
            if (saveAs || path == null)
            {
                // Report input errors before asking for a destination or confirming an overwrite.
                CurrentValues().Validate();
                path = await host.PickSaveFile(
                    "Save profile",
                    "Preferences.ini",
                    "Profiles",
                    "*.ini",
                    "*.json"
                );
                if (path == null || version != documentVersion)
                    return false;
                // A field may have changed while the native picker was open.
                ValidatePaths();
            }
            // A picker cannot confirm overwriting a different filename we construct afterwards.
            var appendExtension = Path.GetExtension(path) == "";
            if (appendExtension)
                path += ".ini";
            // A pending catalog request can finish while the native picker is open.
            profile.Save(path, CurrentValues(), requireNew: appendExtension);
            documentVersion++;
            draftVersion++;
            draft = profile.Saved;
            foreach (var item in Interfaces)
                item.Original = item.Enabled;
            AddOns.AcceptChanges(draft.Dlc);
            IsDirty = false;
            UpdateFields();
            RaiseAll();
            SavedSuccessfully?.Invoke();
            return true;
        }
        catch (Exception e)
        {
            if (version == documentVersion && ReferenceEquals(host, dialogs))
                await DesktopInfo.ReportAsync(host, "profile-save", "Save failed", e);
            return false;
        }
    }
}
