using System.Collections.ObjectModel;
using SteamShim.DesktopUI;

namespace SteamShim.Shell.ViewModels;

public sealed partial class ConfigEditorViewModel : ObservableObject
{
    private IDialogs? dialogs;
    private Profile profile;
    private Preferences draft = new();
    private bool updatingInterfaces;

    public ConfigEditorViewModel()
        : this(new Profile()) { }

    internal ConfigEditorViewModel(Profile source)
    {
        profile = source;
        ResetCommand = new RelayCommand(key => Reset(key as string));
        BrowseInstallDirCommand = Browse("Installation directory", p => InstallDir = p);
        BrowseDataDirCommand = Browse("Data directory", p => DataDirectory = p);
        BrowseFolderCommand = Browse("Working directory", p => WorkingFolder = p);
        BrowseGameCommand = new RelayCommand(async () =>
        {
            if (
                dialogs != null
                && await dialogs.PickOpenFile("Select game file", "Application", "*.exe") is string p
            )
                Executable = p;
        });
        OpenCommand = new RelayCommand(async () => await OpenAsync());
        SaveCommand = new RelayCommand(async () => await SaveAsync(false), () => IsDirty);
        SaveAsCommand = new RelayCommand(async () => await SaveAsync(true));
        AddOns = new AddOnEditor(() => AppId, Changed);
        Load(source);
    }

    private RelayCommand Browse(string title, Action<string> assign) =>
        new(async () =>
        {
            if (dialogs != null && await dialogs.PickDirectory(title) is string directory)
                assign(directory);
        });

    public void AttachDialogs(IDialogs d) => dialogs = d;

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

    private IEnumerable<string> SelectedInterfaces => Interfaces.Where(i => i.Enabled).Select(i => i.Name);
    public bool IsDirty { get; private set; }

    public string FilePath => profile.Path ?? "";

    internal string ExplorerPath(string value) => profile.ExplorerPath(value, InstallDir);

    public string Status =>
        profile.IsStandaloneIni ? "Standalone   ·   Save updates SteamShim.ini in the game folder."
        : profile.IsManaged ? "Managed   ·   Save updates this game's profile in library.json."
        : "Local profile   ·   Saving does not launch a game or change Steam.";
    public string WindowTitle => "SteamShim Configurator" + (IsDirty ? " *" : "");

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
        // One comparison per edit, independent of how often the UI reads the property.
        UpdateFields();
        var changed = GeneralDirty || GameDirty || StoreDirty || InterfacesDirty || DlcDirty;
        if (changed == IsDirty)
            return;
        IsDirty = changed;
        Raise(nameof(IsDirty));
        Raise(nameof(WindowTitle));
        SaveCommand.RaiseCanExecuteChanged();
    }

    public async Task<bool> CanLeaveAsync()
    {
        if (!IsDirty)
            return true;
        if (dialogs == null)
            return false;
        return await dialogs.AskUnsavedAsync() switch
        {
            UnsavedChoice.Save => await SaveAsync(false),
            UnsavedChoice.Discard => true,
            _ => false,
        };
    }

    internal void Load(Profile source)
    {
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

    public async Task OpenAsync()
    {
        if (dialogs == null)
            return;
        try
        {
            var path = await dialogs.PickOpenFile("Open profile", "Profiles", "*.ini", "*.gui.json");
            if (path == null || !await CanLeaveAsync())
                return;
            Load(Profile.Open(path));
        }
        catch (Exception e)
        {
            await DesktopInfo.ReportAsync(dialogs, "profile-open", "Open failed", e);
        }
    }

    public async Task<bool> SaveAsync(bool saveAs)
    {
        if (dialogs == null)
            return false;
        try
        {
            if (InvalidEditedPath is { } field)
                throw new InvalidDataException(
                    $"Correct the invalid Windows path in “{field}” before saving."
                );
            var path =
                saveAs || profile.Path == null
                    ? await dialogs.PickSaveFile(
                        "Save profile",
                        "Preferences.ini",
                        "Profiles",
                        "*.ini",
                        "*.gui.json"
                    )
                    : profile.Path;
            if (path == null)
                return false;
            // A picker cannot confirm overwriting a different filename we construct afterwards.
            var appendExtension = Path.GetExtension(path) == "";
            if (appendExtension)
                path += ".ini";
            profile.Save(
                path,
                draft with
                {
                    Interfaces = SelectedInterfaces.ToArray(),
                    Dlc = Dlcs.Select(x => x.Value).ToArray(),
                },
                requireNew: appendExtension
            );
            draft = profile.Saved;
            foreach (var item in Interfaces)
                item.Original = item.Enabled;
            AddOns.AcceptChanges(draft.Dlc);
            IsDirty = false;
            UpdateFields();
            RaiseAll();
            SaveCommand.RaiseCanExecuteChanged();
            SavedSuccessfully?.Invoke();
            return true;
        }
        catch (Exception e)
        {
            await DesktopInfo.ReportAsync(dialogs, "profile-save", "Save failed", e);
            return false;
        }
    }
}
