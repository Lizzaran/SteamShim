using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.Views;

/// <summary>
/// Add-game wizard. The window only bridges controls to
/// <see cref="AddGameViewModel"/>; scanning, validation and persistence stay
/// in the shared library layer.
/// </summary>
public partial class AddGameWindow : Window
{
    private readonly AddGameViewModel viewModel = new();
    private readonly string? initialFolder;
    private bool opened;

    public GameRecord? Candidate { get; private set; }

    public AddGameWindow()
    {
        InitializeComponent();
        DataContext = viewModel;
        Closed += (_, _) => viewModel.Dispose();
    }

    public AddGameWindow(string folder)
        : this() => initialFolder = folder;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (opened)
            return;
        opened = true;
        if (initialFolder is not null)
            _ = viewModel.ScanAsync(initialFolder);
    }

    private async void OnBrowseFolder(object? sender, RoutedEventArgs args)
    {
        if (viewModel.Busy)
            return;
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { AllowMultiple = false, Title = "Choose a game folder" }
            );
            if (folders.Count == 0)
                return;
            if (folders[0].TryGetLocalPath() is { } path)
                await viewModel.ScanAsync(path);
        }
        catch (Exception error)
        {
            await new EditorDialogs(this).ShowError("Cannot open folder", error.Message);
        }
    }

    private async void OnExecutableChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (sender is not ListBox { SelectedItem: ExeCandidate candidate })
            return;
        // The binding normally updates SelectedExe first; assign it here too
        // so the analysis always runs for exactly the visible row.
        viewModel.SelectedExe = candidate;
        await viewModel.SelectExecutableAsync(candidate);
    }

    private void OnCancel(object? sender, RoutedEventArgs args) => Close(null);

    private async void OnAdd(object? sender, RoutedEventArgs args)
    {
        try
        {
            if (viewModel.ToRecord() is not { } candidate)
                return;
            Candidate = candidate;
            Close(candidate);
        }
        catch (Exception error)
        {
            await new EditorDialogs(this).ShowError("Cannot add game", error.Message);
        }
    }
}
