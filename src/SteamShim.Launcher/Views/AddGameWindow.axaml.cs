using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Store;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.Views;

/// <summary>
/// Add-game wizard. The window only bridges controls to
/// <see cref="AddGameViewModel"/>; scanning, validation and persistence stay
/// in the shared library layer.
/// </summary>
public partial class AddGameWindow : Window
{
    public static FuncValueConverter<string, string?> FileName { get; } = new(Path.GetFileName);
    public static FuncValueConverter<long, string> FileSize { get; } =
        new(bytes => bytes >= 1024 * 1024 ? $"{bytes / 1048576d:N1} MiB" : $"{bytes / 1024d:N0} KiB");
    private readonly AddGameViewModel viewModel = new();
    private readonly string? initialFolder;
    private bool opened;

    public GameRecord? Candidate { get; private set; }

    public AddGameWindow()
    {
        InitializeComponent();
        _ = new DesktopWindow(this);
        DataContext = viewModel;
        DlcFilter.TextChanged += (_, _) => DlcScroll.Offset = default;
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
            _ = viewModel.OpenFolderAsync(initialFolder, StoreSearch.Default);
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || viewModel.Busy || e.KeyModifiers != KeyModifiers.Control)
            return;
        if (e.Key == Key.F && DlcTab.IsSelected && viewModel.Dlc.HasItems)
        {
            DlcFilter.Focus();
            DlcFilter.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.O)
        {
            e.Handled = true;
            await BrowseFolderAsync();
        }
    }

    private async void OnFolderKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await viewModel.ScanAsync();
    }

    private void OnFilterKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || viewModel.Dlc.Filter.Length == 0)
            return;
        e.Handled = true;
        OnClearFilter(sender, e);
    }

    private void OnClearFilter(object? sender, RoutedEventArgs e)
    {
        viewModel.Dlc.Filter = "";
        DlcFilter.Focus();
    }

    private void OnResetTitle(object? sender, RoutedEventArgs e) =>
        viewModel.Title = viewModel.Plan?.Record.Title ?? "";

    private void OnResetApp(object? sender, RoutedEventArgs e) =>
        viewModel.AppIdText = viewModel.DetectedAppId;

    private async void OnFindApp(object? sender, RoutedEventArgs e)
    {
        viewModel.CancelAppLookup();
        var picker = new StorePicker();
        picker.Query.Text = string.IsNullOrWhiteSpace(viewModel.Title)
            ? viewModel.AppIdText
            : viewModel.Title;
        var results = await picker.ShowDialog<StoreItem[]?>(this);
        if (results is not [var item])
            return;
        viewModel.AppIdText = item.IdText;
        if (string.IsNullOrWhiteSpace(viewModel.Title))
            viewModel.Title = item.Name;
    }

    private async void OnBrowseFolder(object? sender, RoutedEventArgs args) => await BrowseFolderAsync();

    private async Task BrowseFolderAsync()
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
            {
                Sections.SelectedIndex = 0;
                await viewModel.OpenFolderAsync(path, StoreSearch.Default);
            }
        }
        catch (Exception error)
        {
            await new EditorDialogs(this).ShowError("Cannot open folder", error.Message);
        }
    }

    private async void OnExecutableChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (sender is not ComboBox { SelectedItem: ExeCandidate candidate })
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
