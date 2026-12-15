using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Library;

namespace SteamShim.Launcher.Views;

public partial class MainWindow : Window
{
    private readonly LauncherViewModel viewModel = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.Dialogs = new LauncherDialogs(this);
        SelectFirstGame();
    }

    private void SelectFirstGame()
    {
        viewModel.Selected ??= viewModel.Games.FirstOrDefault();
        MarkSelectedCard();
    }

    /// <summary>Card click: select the game and highlight its card.</summary>
    private void OnSelectCard(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is Button { Tag: GameCardViewModel card })
        {
            viewModel.Selected = card;
            MarkSelectedCard();
        }
    }

    /// <summary>Card double-click: select AND play.</summary>
    private void OnPlayCard(object? sender, Avalonia.Input.TappedEventArgs args)
    {
        if (sender is Button { Tag: GameCardViewModel card })
        {
            viewModel.Selected = card;
            MarkSelectedCard();
            viewModel.PlayCommand.Execute(card);
        }
    }

    private void MarkSelectedCard()
    {
        foreach (var child in FindCards(this))
        {
            var isMatch = child.Tag is GameCardViewModel candidate && candidate == viewModel.Selected;
            child.Classes.Set("selected", isMatch);
        }
    }

    private static IEnumerable<Button> FindCards(Control root)
    {
        if (root is Button button && button.Classes.Contains("cardButton"))
        {
            yield return button;
        }

        foreach (var child in root.GetLogicalChildren())
        {
            if (child is Control control)
            {
                foreach (var card in FindCards(control))
                {
                    yield return card;
                }
            }
        }
    }

    /// <summary>Dialog surface for the launcher: folder picker, add and edit flows.</summary>
    private sealed class LauncherDialogs(Window owner) : LauncherViewModel.ILauncherDialogs
    {
        public async Task<string?> PickFolder(string title)
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = title, AllowMultiple = false }
            );
            return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
        }

        public Task ShowError(string title, string message) => InfoBox.Show(owner, title, message);

        public Task ShowInfo(string title, string message) => InfoBox.Show(owner, title, message);

        public Task<bool> Confirm(string title, string message) => YesNoBox.Show(owner, title, message);

        public async Task<LauncherViewModel.GameCandidate?> AddGame()
        {
            var dialog = new AddGameWindow();
            return await dialog.ShowDialog<LauncherViewModel.GameCandidate?>(owner);
        }

        public async Task<bool> EditGame(GameRecord game)
        {
            var dialog = new EditGameWindow(game);
            var saved = await dialog.ShowDialog<bool?>(owner);
            if (saved == true && dialog.SavedIniText is { } iniText)
            {
                game.IniText = iniText;
                return true;
            }

            return false;
        }
    }
}
