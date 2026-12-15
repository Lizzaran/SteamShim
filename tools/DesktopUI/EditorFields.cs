using System.Collections.ObjectModel;

namespace SteamShim.Shell.ViewModels;

public sealed class InterfaceChoice(string name, bool enabled, Action changed) : ObservableObject
{
    private bool selected = enabled;
    public string Name => name;
    public string Help =>
        name switch
        {
            "Apps" => "List the interface for game and add-on information in this profile.",
            "User" => "List the interface for player information in this profile.",
            "Utils" => "List the interface for general utilities such as language and time.",
            "Storage" => "List the interface for stored game files.",
            "UserStats" => "List the interface for player statistics and achievements.",
            "Friends" => "List the interface for friends and social features.",
            "UGC" => "List the interface for community content such as Workshop items.",
            "Inventory" => "List the interface for in-game inventory items.",
            "AppTicket" => "Include the AppTicket entry in the saved list. This only records the selection.",
            _ => $"Include {name} in the saved list.",
        };
    private RelayCommand? reset;
    public RelayCommand ResetCommand => reset ??= new(() => Enabled = false, () => Enabled);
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
                reset?.RaiseCanExecuteChanged();
                changed();
            });
    }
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
    public bool DlcDirty => AddOns.IsDirty;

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

    private void UpdateFields()
    {
        foreach (var name in FieldNames)
            Raise(name);
    }
}
