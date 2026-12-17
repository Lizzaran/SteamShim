using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Desktop;

namespace SteamShim.Launcher.Views;

public partial class GameDetails : UserControl
{
    public GameDetails() => InitializeComponent();

    private void LayoutFields(object? sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;
        var stacked = e.NewSize.Width < 632;
        Grid.SetColumnSpan(Storage, stacked ? 2 : 1);
        Grid.SetColumnSpan(Metadata, stacked ? 2 : 1);
        Grid.SetRow(Metadata, stacked ? 1 : 0);
        Grid.SetColumn(Metadata, stacked ? 0 : 1);
        Metadata.Margin = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(16, 0, 0, 0);
        Metadata.Padding = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(18, 0, 0, 0);
        Metadata.BorderThickness = stacked ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
        IdRow.ColumnDefinitions[0].Width = ExeRow.ColumnDefinitions[0].Width = new GridLength(
            stacked ? 122 : 110
        );
    }

    private async void FolderAction(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is LauncherViewModel { Selected: { } card }
            && TopLevel.GetTopLevel(this) is Window window
        )
            await DesktopWindow.PathAction(window, card.Record.Folder, sender is Button { Tag: "copy" });
    }
}
