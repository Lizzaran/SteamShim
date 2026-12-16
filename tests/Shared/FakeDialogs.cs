using SteamShim.Shell.ViewModels;

internal sealed class FakeDialogs : IDialogs
{
    public UnsavedChoice Choice { get; set; }
    public int Prompts { get; private set; }
    public string? OpenPath { get; set; }
    public string? SavePath { get; set; }
    public string? DirectoryPath { get; set; }
    public string? Error { get; set; }

    public Task<UnsavedChoice> AskUnsavedAsync()
    {
        Prompts++;
        return Task.FromResult(Choice);
    }

    public Task<string?> PickOpenFile(string title, string patternName, params string[] patterns) =>
        Task.FromResult(OpenPath);

    public Task<string?> PickSaveFile(
        string title,
        string suggestedName,
        string patternName,
        params string[] patterns
    ) => Task.FromResult(SavePath);

    public Task<string?> PickDirectory(string title) => Task.FromResult(DirectoryPath);

    public Task ShowError(string title, string message)
    {
        Error = title;
        return Task.CompletedTask;
    }
}
