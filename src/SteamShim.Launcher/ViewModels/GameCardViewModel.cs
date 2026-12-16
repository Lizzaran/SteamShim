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
    public string Initial => System.Globalization.StringInfo.GetNextTextElement(Title).ToUpperInvariant();
    public int ArtworkVariant => (int)((Record.Id - 1) % Colors.Length);
    public IBrush TileBrush => Colors[ArtworkVariant];
    private int detailVersion;
    public string AppIdText => string.IsNullOrEmpty(details.Id) ? "—" : details.Id;
    public string Arch => string.IsNullOrWhiteSpace(Record.Arch) ? "—" : Record.Arch;
    public bool IsStandalone { get; }
    public bool IsManaged => !IsStandalone;
    public string ModeName => IsStandalone ? "Standalone" : "Managed";
    public string ModeHint =>
        IsStandalone
            ? "Settings are stored in the game folder’s SteamShim.ini."
            : "Settings are managed in library.json.";

    public string LastPlayedText =>
        Record.LastPlayed is { } whenPlayed
            ? $"Last played   {whenPlayed.ToLocalTime():d MMM yyyy, HH:mm}"
            : "No play history";
    public string Executable => details.Exe ?? "";
    public string ExeName => Path.GetFileName(Executable);
    public string DisplayExe => string.IsNullOrEmpty(ExeName) ? "—" : ExeName;
    public string Subtitle => string.IsNullOrEmpty(ExeName) ? Record.Folder : ExeName;

    public string? Warning => details.Warning;
    public bool HasWarning => Warning != null;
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
        if (details.Warning != previous.Warning)
        {
            Raise(nameof(Warning));
            Raise(nameof(HasWarning));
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
