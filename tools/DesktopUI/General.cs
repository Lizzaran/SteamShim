using System.Collections.ObjectModel;
using SteamShim.DesktopUI;

namespace SteamShim.Shell.ViewModels;

public sealed class InterfaceChoice(string name, bool enabled, Action changed) : ObservableObject
{
    private bool selected = enabled;
    public string Name => name;
    public bool Enabled
    {
        get => selected;
        set => Set(ref selected, value, changed);
    }
}

public sealed class AddOnRow(AddOn initial, Action changed, Action<AddOnRow> remove) : ObservableObject
{
    private string id = initial.Id;
    private string name = initial.Name;
    public string Id
    {
        get => id;
        set => Set(ref id, value ?? "", changed);
    }
    public string Name
    {
        get => name;
        set => Set(ref name, value ?? "", changed);
    }
    public RelayCommand RemoveCommand => new(() => remove(this));
    public AddOn Value => new(Id, Name);
}

public sealed class ConfigEditorViewModel : ObservableObject
{
    private IDialogs? dialogs;
    private Profile profile;
    private Preferences draft = new();
    private CancellationTokenSource? dlcRequest;
    private bool updatingInterfaces;
    private AddOn[]? previousDlc;
    private string? importResult;

    public ConfigEditorViewModel()
        : this(new Profile()) { }

    internal ConfigEditorViewModel(Profile source)
    {
        profile = source;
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
        AddDlcCommand = new RelayCommand(() =>
        {
            Dlcs.Add(Row(new AddOn("", "")));
            DlcEdited();
        });
        UndoDlcCommand = new RelayCommand(() =>
        {
            if (previousDlc is { } rows)
                ReplaceRows(rows);
            DlcEdited();
        });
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
    public RelayCommand AddDlcCommand { get; }
    public RelayCommand UndoDlcCommand { get; }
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

    public ObservableCollection<AddOnRow> Dlcs { get; private set; } = [];
    public bool HasDlc => Dlcs.Count > 0;
    public bool CanClearDlc => HasDlc && dlcRequest == null;
    public string DlcHeading => $"Add-ons ({Dlcs.Count})";
    public bool CanImportDlc => StoreSearch.IsId(AppId, out _) && AppId == AppId.Trim();
    public bool CanUndoDlcChange => previousDlc != null && dlcRequest == null;
    public string ImportButton => dlcRequest == null ? "Add all DLC" : "Cancel";
    public string ImportSource => CanImportDlc ? $"Steam App ID {AppId}" : "Steam App ID required";
    public string ImportHint =>
        dlcRequest != null
            ? "Looking up DLC in the Steam Store…"
            : importResult
                ?? (
                    CanImportDlc
                        ? "Replace the entire list with public Steam Store results."
                        : "Enter the game's App ID under Steam Fix."
                );

    private void RefreshImport()
    {
        Raise(nameof(CanImportDlc));
        Raise(nameof(CanClearDlc));
        Raise(nameof(CanUndoDlcChange));
        Raise(nameof(ImportButton));
        Raise(nameof(ImportSource));
        Raise(nameof(ImportHint));
    }

    internal void CancelDlcImport()
    {
        var pending = dlcRequest;
        dlcRequest = null;
        pending?.Cancel();
        importResult = null;
        RefreshImport();
    }

    private void DlcEdited()
    {
        previousDlc = null;
        CancelDlcImport();
        NotifyDlcCount();
        Changed();
    }

    private void NotifyDlcCount()
    {
        Raise(nameof(HasDlc));
        Raise(nameof(DlcHeading));
    }

    private void ReplaceRows(IEnumerable<AddOn> rows)
    {
        Dlcs = new(rows.Select(Row));
        Raise(nameof(Dlcs));
        NotifyDlcCount();
    }

    internal void ClearDlc()
    {
        if (!CanClearDlc)
            return;
        previousDlc = Dlcs.Select(row => row.Value).ToArray();
        ReplaceRows([]);
        importResult = "List cleared. Save to keep the change.";
        RefreshImport();
        Changed();
    }

    internal async Task ImportAllDlcAsync(StoreSearch store)
    {
        if (dlcRequest != null)
        {
            CancelDlcImport();
            return;
        }
        if (!CanImportDlc || !StoreSearch.IsId(AppId, out var id))
            return;
        using var request = new CancellationTokenSource();
        dlcRequest = request;
        RefreshImport();
        try
        {
            var list = await store.AddOnsAsync(id, request.Token, allowDirectDlc: false);
            if (request.IsCancellationRequested)
                return;
            if (list.Items.Count == 0)
            {
                importResult = "No public DLC found. Check the game ID. List unchanged.";
                return;
            }
            var rows = list.Items.Select(item => new AddOn(item.IdText, item.Name)).ToArray();
            var current = Dlcs.Select(row => row.Value).ToArray();
            if (current.SequenceEqual(rows))
            {
                importResult = "The list already matches the Steam Store.";
                return;
            }
            previousDlc = current;
            ReplaceRows(rows);
            importResult =
                current.Length == 0
                    ? $"Loaded {rows.Length} from the Steam Store."
                    : $"Replaced {current.Length} with {rows.Length} Steam Store entries.";
            Changed();
        }
        catch (Exception e) when (StoreSearch.IsLookupError(e))
        {
            DesktopInfo.Record("catalog", e);
            if (!request.IsCancellationRequested)
                importResult = "Steam Store unavailable. List unchanged. Try again.";
        }
        finally
        {
            if (dlcRequest == request)
            {
                dlcRequest = null;
                RefreshImport();
            }
        }
    }

    internal HashSet<uint> ExistingIds() =>
        Dlcs.Select(row => StoreSearch.IsId(row.Id, out var id) ? id : 0u).Where(id => id != 0).ToHashSet();

    internal void AddFromCatalog(IEnumerable<StoreItem> items)
    {
        var existing = ExistingIds();
        var additions = items
            .Where(item => item.Id > 0 && existing.Add(item.Id))
            .Select(item => Row(new AddOn(item.IdText, item.Name)))
            .ToArray();
        if (additions.Length == 0)
            return;
        if (additions.Length == 1)
            Dlcs.Add(additions[0]);
        else
        {
            // Keep existing edits and notify the list once for a multi-selection.
            Dlcs = new(Dlcs.Concat(additions));
            Raise(nameof(Dlcs));
        }
        DlcEdited();
    }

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
            CancelDlcImport();
        }
    }
    public bool Overlay
    {
        get => draft.Overlay;
        set => Update(draft with { Overlay = value });
    }

    private IEnumerable<string> SelectedInterfaces => Interfaces.Where(i => i.Enabled).Select(i => i.Name);
    public bool IsDirty { get; private set; }

    private bool HasChanges()
    {
        var saved = profile.Saved;
        if (saved != draft || saved.Dlc.Length != Dlcs.Count)
            return true;
        foreach (var item in Interfaces)
            if (item.Enabled != saved.Interfaces.Contains(item.Name))
                return true;
        for (int i = 0; i < Dlcs.Count; i++)
            if (Dlcs[i].Id != saved.Dlc[i].Id || Dlcs[i].Name != saved.Dlc[i].Name)
                return true;
        return false;
    }

    public string FilePath => profile.Path ?? "";
    public string Status =>
        profile.IsStandaloneIni ? "Standalone   ·   Save updates SteamShim.ini in the game folder."
        : profile.IsManaged ? "Managed   ·   Save updates this game's profile in library.json."
        : "Local profile   ·   Saving does not launch a game or change Steam.";
    public string WindowTitle => "SteamShim Configurator" + (IsDirty ? " *" : "");

    private AddOnRow Row(AddOn item) => new(item, DlcEdited, row =>
        {
            Dlcs.Remove(row);
            DlcEdited();
        });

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
        var changed = HasChanges();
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

    private void Load(Profile source)
    {
        previousDlc = null;
        CancelDlcImport();
        profile = source;
        draft = source.Saved;
        Interfaces = Profile
            .InterfaceNames.Select(name => new InterfaceChoice(
                name,
                draft.Interfaces.Contains(name),
                InterfacesChanged
            ))
            .ToList();
        Dlcs = new(draft.Dlc.Select(Row));
        IsDirty = false;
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
            DesktopInfo.Record("profile", e);
            await dialogs.ShowError("Open failed", e.Message);
        }
    }

    public async Task<bool> SaveAsync(bool saveAs)
    {
        if (dialogs == null)
            return false;
        try
        {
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
            if (Path.GetExtension(path) == "")
                path += ".ini";
            profile.Save(
                path,
                draft with
                {
                    Interfaces = SelectedInterfaces.ToArray(),
                    Dlc = Dlcs.Select(x => x.Value).ToArray(),
                }
            );
            draft = profile.Saved;
            IsDirty = false;
            previousDlc = null;
            CancelDlcImport();
            RaiseAll();
            SaveCommand.RaiseCanExecuteChanged();
            return true;
        }
        catch (Exception e)
        {
            DesktopInfo.Record("profile", e);
            await dialogs.ShowError("Save failed", e.Message);
            return false;
        }
    }
}
