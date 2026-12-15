using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Launcher.Views;

/// <summary>
/// Per-game settings dialog: embeds the shared configuration editor and
/// round-trips the game's INI text through a scratch file. On save the
/// resulting text is returned to the library ( the INI stays the
/// authoritative shim configuration, the database stores this text ).
/// </summary>
public partial class EditGameWindow : Window
{
    private readonly GameRecord record;
    private readonly ConfigEditorViewModel editor = new();
    private readonly string scratchPath;

    public string? SavedIniText { get; private set; }

    public EditGameWindow()
    {
        InitializeComponent();
        scratchPath = "";
        record = new GameRecord();
    }

    public EditGameWindow(GameRecord game)
        : this()
    {
        record = game;
        scratchPath = Path.Combine(Path.GetTempPath(), $"steamshim-game-{game.Id}.ini");
        File.WriteAllText(scratchPath, game.IniText);
        editor.LoadFrom(scratchPath);
        editor.AttachDialogs(new EditorDialogs(this));
        Editor.DataContext = editor;
        DataContext = game;
    }

    private async void OnSave(object? sender, RoutedEventArgs args)
    {
        try
        {
            await editor.SaveToAsync(scratchPath);
            SavedIniText = File.ReadAllText(scratchPath);
            Close(true);
        }
        catch (Exception error)
        {
            Status.Text = $"Save failed: {error.Message}";
        }
    }

    /// <summary>Dialog surface for the shared editor ( file pickers, error box ).</summary>
    private sealed class EditorDialogs(Window owner) : IDialogs
    {
        public async Task<string?> PickOpenFile(string title, string patternName, params string[] patterns)
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = title,
                    AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType(patternName) { Patterns = patterns }],
                }
            );
            return files.Count == 0 ? null : files[0].TryGetLocalPath();
        }

        public async Task<string?> PickSaveFile(
            string title,
            string suggestedName,
            string patternName,
            params string[] patterns
        )
        {
            var file = await owner.StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions
                {
                    Title = title,
                    SuggestedFileName = suggestedName,
                    FileTypeChoices = [new FilePickerFileType(patternName) { Patterns = patterns }],
                }
            );
            return file?.TryGetLocalPath();
        }

        public async Task<string?> PickDirectory(string title)
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = title, AllowMultiple = false }
            );
            return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
        }

        public Task ShowError(string title, string message) => InfoBox.Show(owner, title, message);
    }
}
