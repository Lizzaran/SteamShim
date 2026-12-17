using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using SteamShim.Shell.Views;

namespace SteamShim.Launcher.Views;

internal static class RenameDialog
{
    internal static Task<string?> Ask(Window owner, string title)
    {
        var name = new TextBox { Text = title, MaxLength = 180 };
        var save = new Button
        {
            Content = "Rename",
            IsDefault = true,
            Classes = { "primary" },
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var window = new Window
        {
            Title = "Rename game",
            Width = 440,
            Content = new StackPanel
            {
                Spacing = 15,
                Margin = new Thickness(22),
                Children =
                {
                    new TextBlock { Text = "Name in your library" },
                    name,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, save },
                    },
                },
            },
        };
        name.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        save.Click += (_, _) => window.Close(name.Text?.Trim());
        cancel.Click += (_, _) => window.Close();
        window.Opened += (_, _) =>
        {
            name.Focus();
            name.SelectAll();
        };
        WindowHeader.StyleDialog(window, minHeight: 220, maxHeight: 300);
        return window.ShowDialog<string?>(owner);
    }
}
