using Avalonia.Controls;

namespace SteamShim.Launcher.Views;

/// <summary>Hand-built message box ( same pattern as the configurator ).</summary>
internal static class InfoBox
{
    public static Task Show(Window owner, string title, string message)
    {
        var completion = new TaskCompletionSource();
        var text = new TextBlock
        {
            Text = message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            MaxWidth = 460,
            Margin = new Avalonia.Thickness(4, 0, 4, 0),
        };
        var button = new Button
        {
            Content = "OK",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            MinWidth = 90,
        };
        var box = new Window
        {
            Title = title,
            Width = 500,
            SizeToContent = Avalonia.Controls.SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Content = new Avalonia.Controls.StackPanel
            {
                Margin = new Avalonia.Thickness(16),
                Spacing = 12,
                Children = { text, button },
            },
        };
        button.Click += (_, _) => box.Close();
        box.Closed += (_, _) => completion.TrySetResult();
        box.Show(owner);
        return completion.Task;
    }
}
