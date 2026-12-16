using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace SteamShim.Shell.Desktop;

public sealed class Notice : Border
{
    private readonly TextBlock label = new()
    {
        Foreground = Brushes.White,
        FontWeight = FontWeight.SemiBold,
        TextWrapping = TextWrapping.Wrap,
    };
    private IDisposable? hide;

    public Notice()
    {
        Child = label;
        IsHitTestVisible = false;
        IsVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(12, 0, 12, 46);
        Padding = new Thickness(16, 10);
        CornerRadius = new CornerRadius(10);
        Background = Brush.Parse("#453986");
        BorderBrush = Brush.Parse("#8F82EE");
        BorderThickness = new Thickness(1);
        ZIndex = 10;
        DetachedFromVisualTree += (_, _) => hide?.Dispose();
    }

    internal void Display(string text)
    {
        hide?.Dispose();
        label.Text = text;
        IsVisible = true;
        hide = DispatcherTimer.RunOnce(() => IsVisible = false, TimeSpan.FromSeconds(2.4));
    }
}
