using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SteamShim.Launcher.ViewModels;

namespace SteamShim.Launcher.Views;

public partial class AddGameWindow : Window
{
    private readonly AddGameViewModel viewModel = new();

    public LauncherViewModel.GameCandidate? Candidate { get; private set; }

    public AddGameWindow() => InitializeComponent();

    public AddGameWindow(string folder)
        : this()
    {
        _ = viewModel.ScanAsync(folder);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (DataContext is null)
        {
            DataContext = viewModel;
        }
    }

    private async void OnBrowseFolder(object? sender, RoutedEventArgs args)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { AllowMultiple = false, Title = "Pick the game folder" }
        );
        if (folders.Count == 0)
        {
            return;
        }

        var path = folders[0].TryGetLocalPath();
        if (path is not null)
        {
            await viewModel.ScanAsync(path);
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs args) => Close(null);

    private void OnAdd(object? sender, RoutedEventArgs args)
    {
        var candidate = viewModel.ToCandidate();
        if (candidate is null)
        {
            return;
        }

        // Apply the chosen AppID + DLC onto the imported or default INI.
        var iniText = AddGameViewModel.ApplyCandidateToIni(candidate.IniText, candidate.AppId, candidate.Dlc);
        Candidate = candidate with { IniText = iniText };
        Close(Candidate);
    }
}
