using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SteamShim.Shell.Views;

namespace SteamShim.DesktopUI;

internal sealed record DesktopPlacement(int Left, int Top, double Width, double Height, long? SelectedId);

[JsonSerializable(typeof(DesktopPlacement))]
internal sealed partial class PlacementContext : JsonSerializerContext;

internal sealed class DesktopWindow
{
    private readonly Window window;
    private readonly string? path;
    private readonly Func<long?>? selection;
    private readonly double minimumWidth;
    private readonly double minimumHeight;
    private DesktopPlacement? last;
    private readonly Size initialSize;
    private readonly PixelPoint? initialPosition;
    internal long? SelectedId => last?.SelectedId;

    internal DesktopWindow(Window window, string name, Func<long?>? selection = null)
    {
        this.window = window;
        this.selection = selection;
        minimumWidth = window.MinWidth;
        minimumHeight = window.MinHeight;
        window.KeyDown += OnKey;
        window.Closed += Closed;
        if (!DesktopInfo.LogToDisk)
            return;
        path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SteamShim",
            "desktop-" + name + ".json"
        );
        try
        {
            if (File.Exists(path))
                last = JsonSerializer.Deserialize(
                    File.ReadAllBytes(path),
                    PlacementContext.Default.DesktopPlacement
                );
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            DesktopInfo.Record("window-load", e);
        }
        var screen = last is { } state
            ? window.Screens.ScreenFromPoint(new PixelPoint(state.Left, state.Top))
            : null;
        Fit(screen ?? window.Screens.Primary, true);
        if (screen != null && last is { } prior)
        {
            var area = screen.WorkingArea;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            initialPosition = Clamp(area, screen.Scaling, prior.Left, prior.Top, window.Width, window.Height);
            window.Position = initialPosition.Value;
        }
        initialSize = new Size(window.Width, window.Height);
        window.Opened += Opened;
        window.PositionChanged += Capture;
        window.SizeChanged += Capture;
        window.ScalingChanged += Scale;
    }

    internal static PixelPoint Clamp(
        PixelRect area,
        double scale,
        int x,
        int y,
        double width,
        double height
    ) =>
        new(
            Math.Clamp(x, area.X, Math.Max(area.X, area.Right - (int)Math.Ceiling(width * scale))),
            Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - (int)Math.Ceiling(height * scale)))
        );

    private void Fit(Avalonia.Platform.Screen? screen, bool restore)
    {
        if (screen == null || screen.Scaling <= 0 || screen.WorkingArea.Height <= 0)
            return;
        var width = Math.Min(window.MaxWidth, screen.WorkingArea.Width / screen.Scaling);
        var height = Math.Min(window.MaxHeight, screen.WorkingArea.Height / screen.Scaling);
        window.MinWidth = Math.Min(minimumWidth, width);
        window.MinHeight = Math.Min(minimumHeight, height);
        window.Width = Math.Clamp(
            restore && last?.Width > 0 ? last.Width : window.Width,
            window.MinWidth,
            width
        );
        window.Height = Math.Clamp(
            restore && last?.Height > 0 ? last.Height : window.Height,
            window.MinHeight,
            height
        );
    }

    private void Scale(object? sender, EventArgs e) => Fit(window.Screens.ScreenFromWindow(window), false);

    private void Opened(object? sender, EventArgs e)
    {
        // Windows extends the client area into the caption during the first layout.
        // The first layout can also recenter a window after its XAML has been initialized.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!window.IsVisible)
                    return;
                window.Width = initialSize.Width;
                window.Height = initialSize.Height;
                var target = initialPosition is { } saved ? window.Screens.ScreenFromPoint(saved) : null;
                var screen = target ?? window.Screens.ScreenFromWindow(window);
                Fit(screen, false);
                if (screen != null)
                {
                    var position = target != null && initialPosition is { } prior ? prior : window.Position;
                    window.Position = Clamp(
                        screen.WorkingArea,
                        screen.Scaling,
                        position.X,
                        position.Y,
                        window.Width,
                        window.Height
                    );
                }
                Capture(window, EventArgs.Empty);
            },
            DispatcherPriority.Loaded
        );
    }

    private void Capture(object? sender, EventArgs e)
    {
        if (
            !window.IsVisible
            || window.WindowState != WindowState.Normal
            || window.Bounds.Width < 1
            || window.Bounds.Height < 1
        )
            return;
        last = new(
            window.Position.X,
            window.Position.Y,
            window.Bounds.Width,
            window.Bounds.Height,
            last?.SelectedId
        );
    }

    private void Closed(object? sender, EventArgs args)
    {
        window.Opened -= Opened;
        window.PositionChanged -= Capture;
        window.SizeChanged -= Capture;
        window.ScalingChanged -= Scale;
        window.KeyDown -= OnKey;
        window.Closed -= Closed;
        if (path == null || last == null)
            return;
        try
        {
            AtomicFile.Write(
                path,
                JsonSerializer.SerializeToUtf8Bytes(
                    last with
                    {
                        SelectedId = selection == null ? last.SelectedId : selection(),
                    },
                    PlacementContext.Default.DesktopPlacement
                )
            );
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DesktopInfo.Record("window-save", e);
        }
    }

    private static void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F1 || e.Handled || sender is not Window owner)
            return;
        e.Handled = true;
        About(owner);
    }

    internal static async void About(Window owner)
    {
        var dialog = new Window
        {
            Title = "About SteamShim",
            Width = 475,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            CanMaximize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var close = new Button
        {
            Content = "Close",
            IsCancel = true,
            IsDefault = true,
            Classes = { "primary" },
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        close.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = "SteamShim Desktop  " + DesktopInfo.Version,
                    FontSize = 23,
                    FontWeight = FontWeight.Bold,
                },
                new TextBlock
                {
                    Text = "Local library and profile editor  ·  Windows x64",
                    Classes = { "subtle" },
                },
                new TextBlock { Text = "Build ID", FontWeight = FontWeight.SemiBold },
                new SelectableTextBlock { Text = DesktopInfo.BuildId, TextWrapping = TextWrapping.Wrap },
                new TextBlock
                {
                    Text = "F1   About     ·     Ctrl+F   Search     ·     Esc   Clear or cancel",
                    Classes = { "subtle" },
                    TextWrapping = TextWrapping.Wrap,
                },
                close,
            },
        };
        WindowHeader.StyleDialog(dialog);
        await dialog.ShowDialog(owner);
    }

    internal static void Notify(Window window, string message) =>
        window.GetVisualDescendants().OfType<Notice>().FirstOrDefault()?.Display(message);

    internal static async Task PathAction(Window owner, string path, bool copy)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new IOException("Choose a path first.");
            if (copy)
            {
                if (owner.Clipboard == null)
                    throw new IOException("Clipboard is unavailable.");
                await owner.Clipboard.SetTextAsync(path);
                Notify(owner, "Path copied");
            }
            else
            {
                if (!Path.IsPathFullyQualified(path))
                    throw new IOException("Choose an absolute path first.");
                var directory = Path.GetFullPath(path);
                if (File.Exists(directory))
                    directory = Path.GetDirectoryName(directory)!;
                if (!Directory.Exists(directory))
                    throw new DirectoryNotFoundException("The selected folder is unavailable.");
                using var process = Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        UseShellExecute = false,
                        ArgumentList = { directory },
                    }
                );
            }
        }
        catch (Exception e)
        {
            await DesktopInfo.ReportAsync(
                new EditorDialogs(owner),
                copy ? "path-copy" : "path-open",
                copy ? "Cannot copy path" : "Cannot open folder",
                e
            );
        }
    }
}

public sealed class AboutButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    public AboutButton()
    {
        Content = new PathIcon
        {
            Width = 17,
            Height = 17,
            Data = Geometry.Parse(
                "M12 1 A11 11 0 1 1 11.99 1 Z M12 3 A9 9 0 1 0 12.01 3 Z M11 10 H13 V18 H11 Z M11 6 H13 V8 H11 Z"
            ),
        };
        Classes.Add("flat");
        Padding = new Thickness(9);
        ToolTip.SetTip(this, "About SteamShim (F1)");
        Avalonia.Automation.AutomationProperties.SetName(this, "About SteamShim");
    }

    protected override void OnClick()
    {
        if (TopLevel.GetTopLevel(this) is Window window)
            DesktopWindow.About(window);
    }
}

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
