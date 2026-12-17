using SteamShim.Launcher.Library;
using SteamShim.Shell.Store;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Launcher.ViewModels;

/// <summary>Local catalog edits for the proposed library entry. Filtering never changes the selection.</summary>
public sealed class WizardDlcSelection : ObservableObject
{
    private StoreItem[] imported = [];
    private StoreChoice[] choices = [];
    private bool fetched;
    private string filter = "";
    private bool updating;

    public StoreChoice[] Visible { get; private set; } = [];
    public bool HasItems => choices.Length != 0;
    public bool HasMatches => Visible.Length != 0;
    public string EmptyHeading =>
        HasItems ? "No matching DLC"
        : fetched ? "No DLC found"
        : "No DLC in this profile";
    public string EmptyHint =>
        HasItems ? "Try a different name or ID."
        : fetched ? "The store returned no entries for this App ID."
        : "Fetch DLC to review the available entries.";
    public bool CanSelect => Visible.Any(row => !row.Chosen);
    public bool CanClear => Visible.Any(row => row.Chosen);
    public string Count => $"{choices.Count(row => row.Chosen)} / {choices.Length}";
    public string Summary =>
        $"{Count} selected" + (Visible.Length == choices.Length ? "" : $"   ·   {Visible.Length} shown");
    public string SelectLabel => Visible.Length == choices.Length ? "Select all" : "Select visible";
    public string ClearLabel => Visible.Length == choices.Length ? "Clear all" : "Clear visible";
    public string Filter
    {
        get => filter;
        set => Set(ref filter, value ?? "", ApplyFilter);
    }

    public RelayCommand SelectCommand { get; }
    public RelayCommand ClearCommand { get; }

    public WizardDlcSelection()
    {
        SelectCommand = new(() => SetVisible(true));
        ClearCommand = new(() => SetVisible(false));
    }

    internal void LoadProfile(string iniText)
    {
        imported = LibraryImport
            .ReadCatalog(IniFile.Parse(iniText))
            .Values.Select(entry => new StoreItem((uint)entry.AppId, entry.Name))
            .ToArray();
        choices = [];
        ResetLookup();
    }

    internal void ResetLookup()
    {
        fetched = false;
        filter = "";
        Raise(nameof(Filter));
        ReplaceChoices(imported);
    }

    internal void SetResults(IEnumerable<DlcEntry> entries)
    {
        fetched = true;
        var results = entries.Select(entry => new StoreItem(checked((uint)entry.AppId), entry.Name));
        // Keep local names and the user's decisions when the store returns a different order.
        ReplaceChoices(imported.Concat(results).DistinctBy(item => item.Id));
    }

    private void ReplaceChoices(IEnumerable<StoreItem> items)
    {
        var previous = choices.ToDictionary(row => row.Item.Id, row => row.Chosen);
        updating = true;
        try
        {
            choices = items
                .Select(item => new StoreChoice(item, true, SelectionChanged)
                {
                    Chosen = previous.GetValueOrDefault(item.Id, true),
                })
                .ToArray();
        }
        finally
        {
            updating = false;
        }
        Raise(nameof(HasItems));
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var words = StoreSearch.FilterWords(Filter);
        Visible =
            words.Length == 0
                ? choices
                : choices.Where(row => StoreSearch.Matches(row.Item, words)).ToArray();
        Raise(nameof(Visible));
        Raise(nameof(HasMatches));
        Raise(nameof(EmptyHeading));
        Raise(nameof(EmptyHint));
        Raise(nameof(SelectLabel));
        Raise(nameof(ClearLabel));
        SelectionChanged();
    }

    private void SetVisible(bool chosen)
    {
        updating = true;
        try
        {
            foreach (var row in Visible)
                row.Chosen = chosen;
        }
        finally
        {
            updating = false;
        }
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        if (updating)
            return;
        Raise(nameof(Count));
        Raise(nameof(Summary));
        Raise(nameof(CanSelect));
        Raise(nameof(CanClear));
    }

    internal string ApplyTo(string original, long appId)
    {
        // Only remove explicitly unchecked rows from the draft. The source INI stays untouched.
        var excluded = choices.Where(row => !row.Chosen).Select(row => row.Item.Id).ToHashSet();
        if (imported.Any(item => excluded.Contains(item.Id)))
        {
            var document = IniFile.Parse(original);
            document.ValidateForEditing();
            document.RemoveKeys(
                (section, key) =>
                    section.Equals("DLC", StringComparison.OrdinalIgnoreCase)
                    && ProfileNumbers.TryId(key, out var id)
                    && excluded.Contains(id)
            );
            original = document.ToString();
        }

        var existing = imported.Select(item => item.Id).ToHashSet();
        var added = choices
            .Where(row => row.Chosen && !existing.Contains(row.Item.Id))
            .Select(row => new DlcRecord { AppId = row.Item.Id, Name = row.Item.Name })
            .ToArray();
        var proposed = GameAutoConfig.ApplyFormValues(original, appId, added);
        LibraryImport.ValidateChanges(original, proposed, appId, added);
        return proposed;
    }
}
