using System.Collections.ObjectModel;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Profiles;
using SteamShim.Shell.Store;

namespace SteamShim.Shell.ViewModels;

public sealed class AddOnRow(AddOn initial, Action changed, Action<AddOnRow> remove) : ObservableObject
{
    private AddOn baseline = initial;
    private string id = initial.Id;
    private string name = initial.Name;
    public string Id
    {
        get => id;
        set => Set(ref id, value ?? "", Edited);
    }
    public string Name
    {
        get => name;
        set => Set(ref name, value ?? "", Edited);
    }
    private string? error;
    private bool modified;
    public string? Error
    {
        get => error;
        internal set => Set(ref error, value);
    }
    public bool Modified
    {
        get => modified;
        internal set => Set(ref modified, value);
    }
    private RelayCommand? removeCommand;
    public RelayCommand RemoveCommand => removeCommand ??= new(() => remove(this));
    private RelayCommand? revert;

    private bool CanRevert() => id != baseline.Id || name != baseline.Name;

    public RelayCommand RevertCommand => revert ??= new(Revert, CanRevert);

    private void Edited()
    {
        revert?.RaiseCanExecuteChanged();
        changed();
    }

    internal void AcceptChanges()
    {
        baseline = Value;
        revert?.RaiseCanExecuteChanged();
    }

    private void Revert()
    {
        if (!CanRevert())
            return;
        id = baseline.Id;
        name = baseline.Name;
        Raise(nameof(Id));
        Raise(nameof(Name));
        Edited();
    }

    public AddOn Value => new(Id, Name);
}

public sealed class AddOnEditor : ObservableObject
{
    private readonly Func<string> getId;
    private readonly Action changed;
    private string AppId => getId();
    private AddOn[] saved = [];
    private CancellationTokenSource? dlcRequest;
    private ObservableCollection<AddOnRow>? previousDlc;
    private string? importResult;
    public RelayCommand AddDlcCommand { get; }
    public RelayCommand UndoDlcCommand { get; }

    internal AddOnEditor(Func<string> getId, Action changed)
    {
        this.getId = getId;
        this.changed = changed;
        AddDlcCommand = new RelayCommand(() =>
        {
            Dlcs.Add(Row(new AddOn("", "")));
            DlcEdited();
        });
        UndoDlcCommand = new RelayCommand(() =>
        {
            if (previousDlc is not { } rows || dlcRequest != null)
                return;
            Dlcs = rows;
            Raise(nameof(Dlcs));
            DlcEdited();
        });
    }

    internal void Load(AddOn[] rows)
    {
        previousDlc = null;
        saved = rows;
        ReplaceRows(rows);
        // Refresh command availability against the newly loaded list.
        CancelDlcImport();
    }

    internal void AcceptChanges(AddOn[] rows)
    {
        saved = rows;
        previousDlc = null;
        foreach (var row in Dlcs)
            row.AcceptChanges();
        CancelDlcImport();
        ValidateRows();
    }

    public bool IsDirty => Dlcs.Count != saved.Length || Dlcs.Any(row => row.Modified);

    private AddOnRow Row(AddOn item) => new(item, DlcEdited, row =>
        {
            Dlcs.Remove(row);
            DlcEdited();
        });

    private void ValidateRows()
    {
        var known = new Dictionary<uint, AddOnRow>();
        for (int i = 0; i < Dlcs.Count; i++)
        {
            var row = Dlcs[i];
            row.Modified = i >= saved.Length || row.Id != saved[i].Id || row.Name != saved[i].Name;
            if (!Preferences.Number(row.Id, out var id) || id == 0)
                row.Error = "Positive ID required";
            else if (known.TryGetValue(id, out var first))
            {
                first.Error = row.Error = "Duplicate ID";
            }
            else
            {
                known.Add(id, row);
                row.Error = null;
            }
        }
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
        changed();
    }

    private void NotifyDlcCount()
    {
        ValidateRows();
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
        previousDlc = Dlcs;
        ReplaceRows([]);
        importResult = "List cleared. Save to keep the change.";
        RefreshImport();
        changed();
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
            previousDlc = Dlcs;
            ReplaceRows(rows);
            importResult =
                current.Length == 0
                    ? $"Loaded {rows.Length} from the Steam Store."
                    : $"Replaced {current.Length} with {rows.Length} Steam Store entries.";
            changed();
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
}
