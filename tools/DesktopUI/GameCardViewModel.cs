using System.Text.Json;
using Avalonia.Media;
using SteamShim.DesktopUI;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Launcher.ViewModels;

public sealed class GameCardViewModel(GameRecord record) : ObservableObject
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
    public GameRecord Record => record;
    public string Title => string.IsNullOrWhiteSpace(record.Title) ? record.Folder : record.Title;
    public string Initial => System.Globalization.StringInfo.GetNextTextElement(Title).ToUpperInvariant();
    public int ArtworkVariant => (int)((record.Id - 1) % Colors.Length);
    public IBrush TileBrush => Colors[ArtworkVariant];
    private int detailVersion;
    private string? standaloneId;
    private string? standaloneExe;

    private string ManagedValue(string key, string fallback)
    {
        if (
            record.GuiSettings is not { ValueKind: JsonValueKind.Object } json
            || !json.TryGetProperty(key, out var field)
        )
            return fallback;
        return field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : "";
    }

    public string AppIdText
    {
        get
        {
            var id = IsStandalone
                ? standaloneId
                : ManagedValue(nameof(Preferences.AppId), record.AppId > 0 ? record.AppId.ToString() : "");
            return string.IsNullOrEmpty(id) ? "—" : id;
        }
    }
    public string Arch => string.IsNullOrWhiteSpace(record.Arch) ? "—" : record.Arch;
    public bool IsStandalone { get; } = Profile.UsesGameIni(record);
    public bool IsManaged => !IsStandalone;
    public string ModeName => IsStandalone ? "Standalone" : "Managed";
    public string ModeHint =>
        IsStandalone
            ? "Settings are stored in the game folder’s SteamShim.ini."
            : "Settings are managed in library.json.";

    public string LastPlayedText =>
        record.LastPlayed is { } whenPlayed
            ? $"Last played   {whenPlayed.ToLocalTime():d MMM yyyy, HH:mm}"
            : "No play history";
    public string Executable =>
        IsStandalone ? standaloneExe ?? "" : ManagedValue(nameof(Preferences.Executable), record.Exe);
    public string ExeName => Path.GetFileName(Executable);
    public string DisplayExe => string.IsNullOrEmpty(ExeName) ? "—" : ExeName;
    public string Subtitle => string.IsNullOrEmpty(ExeName) ? record.Folder : ExeName;

    public string? Warning { get; private set; }
    public bool HasWarning => Warning != null;

    internal void RefreshArtwork() => RaiseAll();

    internal async Task LoadDetailsAsync(GameLibrary library, ProfileIndex index)
    {
        if (!IsStandalone)
            return;
        var version = ++detailVersion;
        var details = await Task.Run(() => index.Read(library, record));
        if (version == detailVersion)
            ApplyDetails(details);
    }

    internal void ApplyDetails(CardDetails details)
    {
        detailVersion++;
        if (details.Warning != Warning)
        {
            Warning = details.Warning;
            Raise(nameof(Warning));
            Raise(nameof(HasWarning));
        }
        if ((standaloneId, standaloneExe) == (details.Id, details.Exe))
            return;
        (standaloneId, standaloneExe) = (details.Id, details.Exe);
        Raise(nameof(AppIdText));
        Raise(nameof(Executable));
        Raise(nameof(ExeName));
        Raise(nameof(DisplayExe));
        Raise(nameof(Subtitle));
    }
}
