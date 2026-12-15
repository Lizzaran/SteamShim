using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Configurator.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }
}

/// <summary>
/// File dialogs via Avalonia's StorageProvider - works identically on
/// Windows, Linux and macOS.
/// </summary>
internal sealed class MainWindowDialogs : IDialogs
{
    private readonly Window _owner;

    public MainWindowDialogs(Window owner)
    {
        _owner = owner;
    }

    public async Task<string?> PickOpenFile(string title, string patternName, params string[] patterns)
    {
        IReadOnlyList<IStorageFile> files = await _owner.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(patternName) { Patterns = patterns.ToList() },
                },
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
        IStorageFile? file = await _owner.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = suggestedName,
                FileTypeChoices = new[]
                {
                    new FilePickerFileType(patternName) { Patterns = patterns.ToList() },
                },
            }
        );
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickDirectory(string title)
    {
        IReadOnlyList<IStorageFolder> folders = await _owner.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = title, AllowMultiple = false }
        );
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
    }

    public async Task ShowError(string title, string message)
    {
        var completion = new TaskCompletionSource();
        var box = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            CanResize = false,
        };

        var text = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16, 16, 16, 8),
        };

        var ok = new Button
        {
            Content = "OK",
            HorizontalAlignment = HorizontalAlignment.Right,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 16, 16),
            MinWidth = 96,
        };
        ok.Click += (_, _) =>
        {
            completion.SetResult();
            box.Close();
        };

        box.Content = new StackPanel { Children = { text, ok } };
        await box.ShowDialog(_owner);
        await completion.Task;
    }
}
