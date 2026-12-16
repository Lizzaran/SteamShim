using SteamShim.Shell.ViewModels;

internal sealed class FakeDialogs : IDialogs
{
    public UnsavedChoice Choice { get; set; }
    public int Prompts { get; private set; }
    public string? OpenPath { get; set; }
    public string? SavePath { get; set; }
    public Func<Task<string?>>? SavePicker { get; set; }
    public Func<Task<string?>>? OpenPicker { get; set; }
    public Func<Task<string?>>? DirectoryPicker { get; set; }
    public Func<Task<UnsavedChoice>>? UnsavedPrompt { get; set; }
    public string? DirectoryPath { get; set; }
    public string? Error { get; set; }
    public bool ErrorDialogUnavailable { get; set; }

    public Task<UnsavedChoice> AskUnsavedAsync()
    {
        Prompts++;
        return UnsavedPrompt?.Invoke() ?? Task.FromResult(Choice);
    }

    public Task<string?> PickOpenFile(string title, string patternName, params string[] patterns) =>
        OpenPicker?.Invoke() ?? Task.FromResult(OpenPath);

    public Task<string?> PickSaveFile(
        string title,
        string suggestedName,
        string patternName,
        params string[] patterns
    ) => SavePicker?.Invoke() ?? Task.FromResult(SavePath);

    public Task<string?> PickDirectory(string title) =>
        DirectoryPicker?.Invoke() ?? Task.FromResult(DirectoryPath);

    public Task ShowError(string title, string message)
    {
        if (ErrorDialogUnavailable)
            throw new InvalidOperationException("The owning window has closed.");
        Error = title;
        return Task.CompletedTask;
    }
}
