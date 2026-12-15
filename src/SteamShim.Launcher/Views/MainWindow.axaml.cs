using Avalonia.Controls;
using Avalonia.Input;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Library;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.Views;

public partial class MainWindow : Window
{
    private readonly LauncherViewModel viewModel;

    public MainWindow()
        : this(new LauncherViewModel()) { }

    internal MainWindow(LauncherViewModel model)
    {
        InitializeComponent();
        viewModel = model;
        DataContext = viewModel;
        viewModel.Dialogs = new LauncherDialogs(this);
        Opened += async (_, _) => await viewModel.OfferRecoveryAsync();
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.F && args.KeyModifiers == KeyModifiers.Control && viewModel.HasGames)
            {
                LibrarySearch.Focus();
                LibrarySearch.SelectAll();
                args.Handled = true;
            }
            else if (args.Key == Key.Escape && viewModel.HasSearch && LibrarySearch.IsFocused)
            {
                viewModel.SearchText = "";
                args.Handled = true;
            }
        };
    }

    private void OnPlayCard(object? sender, TappedEventArgs args)
    {
        if (sender is Control { DataContext: GameCardViewModel card })
        {
            viewModel.Selected = card;
            viewModel.PlayCommand.Execute(card);
        }
    }

    /// <summary>Dialog surface for the launcher: folder picker, add and edit flows.</summary>
    private sealed class LauncherDialogs(Window owner) : LauncherViewModel.ILauncherDialogs
    {
        private readonly EditorDialogs dialogs = new(owner);

        public Task<string?> PickFolder(string title) => dialogs.PickDirectory(title);

        public Task ShowError(string title, string message) => dialogs.ShowError(title, message);

        public Task ShowInfo(string title, string message) => dialogs.ShowMessage(title, message);

        public Task<bool> Confirm(string title, string message) => dialogs.Confirm(title, message);

        public async Task<LauncherViewModel.GameCandidate?> AddGame()
        {
            var dialog = new AddGameWindow();
            return await dialog.ShowDialog<LauncherViewModel.GameCandidate?>(owner);
        }

        public async Task<bool> EditGame(GameRecord game, Action<GameRecord> save)
        {
            var dialog = new EditGameWindow(game, save);
            return await dialog.ShowDialog<bool?>(owner) == true;
        }
    }
}
