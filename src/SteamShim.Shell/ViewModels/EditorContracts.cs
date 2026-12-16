using SteamShim.Shell.Profiles;

namespace SteamShim.Shell.ViewModels;

public enum UnsavedChoice
{
    Cancel,
    Save,
    Discard,
}

/// <summary>
/// Dialog contract shared by the profile editor, launcher and isolated tests.
/// </summary>
public interface IDialogs
{
    Task<string?> PickOpenFile(string title, string patternName, params string[] patterns);

    Task<string?> PickSaveFile(
        string title,
        string suggestedName,
        string patternName,
        params string[] patterns
    );

    Task<string?> PickDirectory(string title);

    Task ShowError(string title, string message);

    Task<UnsavedChoice> AskUnsavedAsync();
}
