using System.Collections.ObjectModel;

namespace SteamShim.Shell.ViewModels;

public sealed class InterfaceChoice(string name, bool enabled, Action changed) : ObservableObject
{
    private bool selected = enabled;
    public string Name => name;
    private bool original = enabled;
    internal bool Original
    {
        get => original;
        set
        {
            original = value;
            Raise(nameof(Modified));
        }
    }
    public bool Modified => Enabled != Original;
    public bool Enabled
    {
        get => selected;
        set => Set(ref selected, value, () =>
            {
                Raise(nameof(Modified));
                changed();
            });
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
    public AddOn Value => new(Id, Name);
}

public sealed partial class ConfigEditorViewModel
{
    internal event Action? SavedSuccessfully;
    public RelayCommand ResetCommand { get; }
    private static readonly string[] Languages =
    [
        "english",
        "german",
        "french",
        "italian",
        "spanish",
        "latam",
        "brazilian",
        "portuguese",
        "dutch",
        "swedish",
        "danish",
        "norwegian",
        "finnish",
        "polish",
        "czech",
        "hungarian",
        "romanian",
        "bulgarian",
        "greek",
        "turkish",
        "russian",
        "ukrainian",
        "japanese",
        "koreana",
        "schinese",
        "tchinese",
        "thai",
        "vietnamese",
        "indonesian",
    ];
    public ObservableCollection<string> LanguageOptions { get; } = new(Languages);
    public string? BuildError => Preferences.BuildError(BuildId);
    public string? AppError => Preferences.AppError(AppId);

    private static string? CheckPath(string path)
    {
        if (path.Length == 0)
            return null;
        var span = path.AsSpan();
        if (span.StartsWith(@"\\?\"))
            span = span[4..];
        if (span.Length >= 2 && char.IsAsciiLetter(span[0]) && span[1] == ':')
            span = span[2..];
        if (span.IndexOfAny("<>\"|?*:") >= 0 || path.Any(char.IsControl))
            return "This path contains invalid Windows characters.";
        return null;
    }

    public string? InstallError => CheckPath(InstallDir);
    public string? DataError => CheckPath(DataDirectory);
    public string? WorkingError => CheckPath(WorkingFolder);
    public string? ExecutableError => CheckPath(Executable);

    // Existing profiles can contain placeholders that are not Windows paths.
    // Require a valid path when the user has edited that particular field.
    internal string? InvalidEditedPath =>
        InstallChanged && InstallError != null ? "Installation directory"
        : DataChanged && DataError != null ? "Data directory"
        : WorkingChanged && WorkingError != null ? "Working directory"
        : ExecutableChanged && ExecutableError != null ? "Game executable"
        : null;
    public bool LanguageChanged => Language != profile.Saved.Language;
    public bool BuildChanged => BuildId != profile.Saved.BuildId;
    public bool InstallChanged => InstallDir != profile.Saved.InstallDir;
    public bool DataChanged => DataDirectory != profile.Saved.DataDirectory;
    public bool ExecutableChanged => Executable != profile.Saved.Executable;
    public bool ArgumentsChanged => Arguments != profile.Saved.Arguments;
    public bool WorkingChanged => WorkingFolder != profile.Saved.WorkingFolder;
    public bool AppChanged => AppId != profile.Saved.AppId;
    public bool OverlayChanged => Overlay != profile.Saved.Overlay;
    public bool GeneralDirty => LanguageChanged || BuildChanged || InstallChanged || DataChanged;
    public bool GameDirty => ExecutableChanged || ArgumentsChanged || WorkingChanged;
    public bool StoreDirty => AppChanged || OverlayChanged;
    public bool InterfacesDirty => Interfaces.Any(i => i.Modified);
    public bool DlcDirty => Dlcs.Count != profile.Saved.Dlc.Length || Dlcs.Any(d => d.Modified);

    private void Reset(string? key)
    {
        var defaults = new Preferences();
        switch (key)
        {
            case nameof(Language):
                Language = defaults.Language;
                break;
            case nameof(BuildId):
                BuildId = defaults.BuildId;
                break;
            case nameof(InstallDir):
                InstallDir = defaults.InstallDir;
                break;
            case nameof(DataDirectory):
                DataDirectory = defaults.DataDirectory;
                break;
            case nameof(Executable):
                Executable = defaults.Executable;
                break;
            case nameof(WorkingFolder):
                WorkingFolder = defaults.WorkingFolder;
                break;
            case nameof(Arguments):
                Arguments = defaults.Arguments;
                break;
            case nameof(AppId):
                AppId = defaults.AppId;
                break;
            case nameof(Overlay):
                Overlay = defaults.Overlay;
                break;
        }
    }

    private static readonly string[] FieldNames =
    [
        nameof(BuildError),
        nameof(AppError),
        nameof(InstallError),
        nameof(DataError),
        nameof(WorkingError),
        nameof(ExecutableError),
        nameof(LanguageChanged),
        nameof(BuildChanged),
        nameof(InstallChanged),
        nameof(DataChanged),
        nameof(ExecutableChanged),
        nameof(ArgumentsChanged),
        nameof(WorkingChanged),
        nameof(AppChanged),
        nameof(OverlayChanged),
        nameof(GeneralDirty),
        nameof(GameDirty),
        nameof(StoreDirty),
        nameof(InterfacesDirty),
        nameof(DlcDirty),
    ];

    private void ValidateRows()
    {
        var known = new Dictionary<uint, AddOnRow>();
        for (int i = 0; i < Dlcs.Count; i++)
        {
            var row = Dlcs[i];
            row.Modified =
                i >= profile.Saved.Dlc.Length
                || row.Id != profile.Saved.Dlc[i].Id
                || row.Name != profile.Saved.Dlc[i].Name;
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

    private void UpdateFields(bool rows = true)
    {
        if (rows)
            ValidateRows();
        foreach (var name in FieldNames)
            Raise(name);
    }
}
