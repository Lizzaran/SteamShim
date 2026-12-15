using Avalonia.Controls;
using Avalonia.Interactivity;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.Views;

/// <summary>Each window owns an in-memory copy until validation succeeds.</summary>
public partial class EditGameWindow : Window
{
    private readonly ConfigEditorViewModel editor = new();

    private readonly Action<string>? commit;
    private bool committed;

    public EditGameWindow() => InitializeComponent();

    public EditGameWindow(GameRecord game, Action<GameRecord> save)
        : this()
    {
        commit = text =>
        {
            game.IniText = text;
            save(game);
        };
        editor.LoadText(game.IniText);
        editor.AttachDialogs(new EditorDialogs(this));
        Editor.DataContext = editor;
        DataContext = game;
        UnsavedChanges.Guard(
            this,
            () => !committed && editor.IsDirty,
            () => editor.CanLeaveAsync(TryCommitAsync),
            () => Close(committed)
        );
    }

    private async void OnSave(object? sender, RoutedEventArgs args)
    {
        if (await TryCommitAsync())
        {
            Close(true);
        }
    }

    private async Task<bool> TryCommitAsync()
    {
        try
        {
            if (commit is not null && await editor.GetValidatedTextAsync() is { } text)
            {
                commit(text);
                committed = true;
            }
        }
        catch (Exception error)
        {
            Status.Text = $"Save failed: {error.Message}";
        }
        return committed;
    }
}
