using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SteamShim.Launcher.Views;

/// <summary>Hand-built yes/no confirmation box ( modal ).</summary>
internal static class YesNoBox
{
    public static async Task<bool> Show(Window owner, string title, string message)
    {
        var text = new TextBlock
        {
            Text = message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            MaxWidth = 460,
            Margin = new Avalonia.Thickness(4, 0, 4, 0),
        };
        var yes = new Button
        {
            Content = "Yes",
            MinWidth = 90,
            Classes = { "accent" },
        };
        var no = new Button { Content = "No", MinWidth = 90 };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Children = { no, yes },
        };
        var box = new Window
        {
            Title = title,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(16),
                Spacing = 12,
                Children = { text, buttons },
            },
        };
        yes.Click += (_, _) => box.Close(true);
        no.Click += (_, _) => box.Close(false);
        var result = await box.ShowDialog<bool?>(owner);
        return result == true;
    }
}
