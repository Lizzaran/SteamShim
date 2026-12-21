using System.Globalization;
using Avalonia.Media;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Launcher.ViewModels;

public sealed class GameCardViewModel : ObservableObject
{
    private static readonly IBrush[] Colors =
    [
        Brush.Parse("#51418D"),
        Brush.Parse("#23586B"),
        Brush.Parse("#814664"),
        Brush.Parse("#484C80"),
        Brush.Parse("#2D665C"),
        Brush.Parse("#804830"),
    ];
    public GameRecord Record { get; }
    internal CardDetails LibraryDetails { get; }
    private CardDetails details;

    public GameCardViewModel(GameRecord record)
    {
        Record = record;
        IsStandalone = GameProfiles.UsesGameIni(record);
        if (!IsStandalone)
            details = LibraryDetails = ProfileIndex.LibraryDetails(record);
    }

    public string Title => string.IsNullOrWhiteSpace(Record.Title) ? Record.Folder : Record.Title;
    public string Initial => StringInfo.GetNextTextElement(Title).ToUpperInvariant();
    public int ArtworkVariant => (int)((Record.Id - 1) % Colors.Length);
    public IBrush TileBrush => Colors[ArtworkVariant];
    private int detailVersion;
    public string AppIdText => string.IsNullOrEmpty(details.Id) ? "—" : details.Id;
    public string Arch => string.IsNullOrWhiteSpace(Record.Arch) ? "—" : Record.Arch;
    public bool IsStandalone { get; }
    public bool IsManaged => !IsStandalone;
    public string DetailsSummary => $"{(IsStandalone ? "In game folder" : "In library")} · {Arch}";
    public bool IsFavorite => Record.Favorite;
    public string FavoriteAction => IsFavorite ? "Unpin from favorites" : "Pin to favorites";
    public string ModeHint =>
        IsStandalone
            ? "Settings are saved in SteamShim.ini in the game folder."
            : "Settings are saved in your library.";

    public string? LastPlayedAt =>
        Record.LastPlayed?.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture);

    public string LastPlayedText
    {
        get
        {
            if (Record.LastPlayed is not { } last)
                return "Not played yet";
            var local = last.ToLocalTime();
            return (DateTime.Today - local.Date).Days switch
            {
                0 => "Last played today",
                1 => "Last played yesterday",
                _ => "Last played " + local.ToString("d MMM yyyy", CultureInfo.InvariantCulture),
            };
        }
    }

    public string Executable => details.Exe ?? "";
    public string ExeName => Path.GetFileName(Executable);
    public string DisplayExe => string.IsNullOrEmpty(ExeName) ? "—" : ExeName;
    public string Subtitle => string.IsNullOrEmpty(ExeName) ? Record.Folder : ExeName;

    internal bool RuntimeUpdateAvailable { get; init; }
    internal string? RuntimeRecoveryError { get; init; }
    public string? Warning =>
        RuntimeRecoveryError != null
            ? "Interrupted update"
            : details.Warning ?? (RuntimeUpdateAvailable ? "Update available" : null);
    public bool HasWarning => Issue != null || RuntimeUpdateAvailable;
    internal ProfileIssue? Issue =>
        RuntimeRecoveryError != null ? ProfileIssue.RuntimeRecovery : details.Issue;
    public string? WarningDetail =>
        Issue switch
        {
            ProfileIssue.RuntimeRecovery => RuntimeRecoveryError,
            ProfileIssue.MissingIni => "SteamShim.ini is missing. Restore the file in the game folder.",
            ProfileIssue.UnreadableIni => "Cannot read SteamShim.ini. Check file access and try again.",
            ProfileIssue.InvalidIni or ProfileIssue.InvalidLibraryProfile => $"{Warning}. {details.Reason}",
            null when RuntimeUpdateAvailable => "The SteamShim files in this game folder need updating.",
            _ => Warning,
        };
    public string? WarningAction =>
        Issue switch
        {
            ProfileIssue.RuntimeRecovery => "Try again",
            ProfileIssue.FolderUnavailable => "Change folder…",
            ProfileIssue.MissingIni => "Open folder",
            ProfileIssue.InvalidIni => "Edit in Notepad",
            ProfileIssue.InvalidLibraryProfile => "Open library folder",
            ProfileIssue.UnreadableIni => "Try again",
            null when RuntimeUpdateAvailable => "Update files…",
            _ => null,
        };
    internal QuickValues? Quick => details.Quick;

    internal void RefreshArtwork() => RaiseAll();

    internal async Task LoadDetailsAsync(GameLibrary library, ProfileIndex index, CancellationToken token)
    {
        if (!IsStandalone)
            return;
        var version = ++detailVersion;
        var details = await Task.Run(() => index.Read(library, Record), token);
        token.ThrowIfCancellationRequested();
        if (version == detailVersion)
            ApplyDetails(details);
    }

    internal void ApplyDetails(CardDetails details)
    {
        detailVersion++;
        var previous = this.details;
        this.details = details;
        if (previous.Quick != details.Quick)
            Raise(nameof(Quick));
        if (details.Issue != previous.Issue || details.Reason != previous.Reason)
        {
            Raise(nameof(Warning));
            Raise(nameof(HasWarning));
            Raise(nameof(WarningDetail));
            Raise(nameof(WarningAction));
        }
        if ((previous.Id, previous.Exe) == (details.Id, details.Exe))
            return;
        Raise(nameof(AppIdText));
        Raise(nameof(Executable));
        Raise(nameof(ExeName));
        Raise(nameof(DisplayExe));
        Raise(nameof(Subtitle));
    }
}
