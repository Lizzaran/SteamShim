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
using SteamShim.Shell.Profiles;
using SteamShim.Shell.Views;

namespace SteamShim.Shell.Desktop;

internal sealed record DesktopPlacement(
    int Left,
    int Top,
    double Width,
    double Height,
    long? SelectedId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SortOrder = null
);

[JsonSerializable(typeof(DesktopPlacement))]
internal sealed partial class PlacementContext : JsonSerializerContext;

internal readonly record struct WindowLimits(Size Minimum, Size Maximum)
{
    internal WindowLimits ForWorkArea(PixelSize pixels, double scaling)
    {
        var available = pixels.ToSize(scaling);
        return new(Minimum.Constrain(available), Maximum.Constrain(available));
    }
}

internal sealed class DesktopWindow
{
    private readonly Window window;
    private readonly Screens screens;
    private readonly string? path;
    private readonly Func<long?>? selection;
    private readonly WindowLimits limits;
    private DesktopPlacement? last;
    private readonly Size initialSize;
    private readonly PixelPoint? initialPosition;
    internal long? SelectedId => last?.SelectedId;
    internal string? SortOrder { get; set; }

    internal DesktopWindow(Window window, string? name = null, Func<long?>? selection = null)
    {
        this.window = window;
        screens = window.Screens;
        window.CanMaximize = false;
        if (DesktopSession.IsCheck)
        {
            // Keep modal dialogs hidden throughout the UI check.
            window.ShowInTaskbar = false;
            window.Opacity = 0;
            window.ShowActivated = false;
        }
        this.selection = selection;
        limits = new(
            new Size(window.MinWidth, window.MinHeight),
            new Size(window.MaxWidth, window.MaxHeight)
        );
        if (name != null)
            window.KeyDown += OnKey;
        window.Closed += Closed;
        // The isolated UI check must run the same sizing logic without touching user settings.
        if (name != null && DesktopInfo.LogToDisk)
        {
            path = Path.Combine(SteamShimPaths.LocalRoot, "desktop-" + name + ".json");
            try
            {
                if (File.Exists(path))
                    last = JsonSerializer.Deserialize(
                        File.ReadAllBytes(path),
                        PlacementContext.Default.DesktopPlacement
                    );
                SortOrder = last?.SortOrder;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                DesktopInfo.Record("window-load", e);
            }
        }
        var screen = last is { } state
            ? screens.ScreenFromPoint(new PixelPoint(state.Left, state.Top))
            : null;
        initialSize = new Size(
            last?.Width > 0 ? last.Width : window.Width,
            last?.Height > 0 ? last.Height : window.Height
        );
        if (window.WindowStartupLocation != WindowStartupLocation.CenterOwner)
            Fit(screen ?? screens.Primary, initialSize);
        if (screen != null && last is { } prior)
        {
            var area = screen.WorkingArea;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            initialPosition = Clamp(area, screen.Scaling, prior.Left, prior.Top, window.Width, window.Height);
            window.Position = initialPosition.Value;
        }
        window.Opened += Opened;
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

    private void Fit(Avalonia.Platform.Screen? screen, Size? requested = null)
    {
        if (
            screen == null
            || screen.Scaling <= 0
            || screen.WorkingArea.Width <= 0
            || screen.WorkingArea.Height <= 0
        )
            return;
        // Always start with the design limits so moving back to a larger monitor restores them.
        var (min, max) = limits.ForWorkArea(screen.WorkingArea.Size, screen.Scaling);
        if (requested == null && window.MaxWidth == max.Width && window.MaxHeight == max.Height)
            return;
        var size = requested ?? window.Bounds.Size;
        window.MinWidth = min.Width;
        window.MinHeight = min.Height;
        window.MaxWidth = max.Width;
        window.MaxHeight = max.Height;
        window.Width = Math.Clamp(size.Width, min.Width, max.Width);
        if (!window.SizeToContent.HasFlag(SizeToContent.Height))
            window.Height = Math.Clamp(size.Height, min.Height, max.Height);
    }

    private void ScreenChanged(object? sender, EventArgs e)
    {
        if (window.IsVisible && window.WindowState == WindowState.Normal)
            Fit(screens.ScreenFromWindow(window));
    }

    private void Opened(object? sender, EventArgs e)
    {
        // Windows extends the client area into the caption during the first layout.
        // The first layout can also recenter a window after its XAML has been initialized.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!window.IsVisible)
                    return;
                var target = initialPosition is { } saved ? screens.ScreenFromPoint(saved) : null;
                var screen = target ?? screens.ScreenFromWindow(window);
                Fit(screen, initialSize);
                if (screen != null)
                {
                    var position = target != null && initialPosition is { } prior ? prior : window.Position;
                    window.Position = Clamp(
                        screen.WorkingArea,
                        screen.Scaling,
                        position.X,
                        position.Y,
                        window.Width,
                        window.SizeToContent.HasFlag(SizeToContent.Height)
                            ? window.Bounds.Height
                            : window.Height
                    );
                }
                window.PositionChanged += ScreenChanged;
                window.ScalingChanged += ScreenChanged;
                screens.Changed += ScreenChanged;
                if (path == null)
                    return;
                window.PositionChanged += Capture;
                window.SizeChanged += Capture;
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
        window.PositionChanged -= ScreenChanged;
        window.ScalingChanged -= ScreenChanged;
        screens.Changed -= ScreenChanged;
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
                        SortOrder = SortOrder,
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
        try
        {
            await CreateAbout(owner).ShowDialog(owner);
        }
        catch (Exception error)
        {
            await DesktopInfo.ReportAsync(
                new EditorDialogs(owner),
                "about-dialog",
                "Could not open About",
                error
            );
        }
    }

    internal static Window CreateAbout(Window owner)
    {
        var brand = owner.FindControl<AppTitle>("Brand");
        var dialog = new Window
        {
            Title = "About SteamShim",
            Icon = owner.Icon,
            Width = 420,
        };
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            e.Handled = true;
            dialog.Close();
        };
        var version = new TextBlock
        {
            Text = $"{DesktopInfo.Version}   ·   Windows x64   ·   Build {DesktopInfo.BuildId[..8]}",
            Classes = { "subtle" },
        };
        ToolTip.SetTip(version, DesktopInfo.Details);
        var repository = new HyperlinkButton
        {
            Classes = { "external" },
            Content = "View on GitHub",
            NavigateUri = new Uri("https://github.com/Lizzaran/SteamShim"),
        };
        ToolTip.SetTip(repository, repository.NavigateUri.AbsoluteUri);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 16,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 14,
                    Children =
                    {
                        new Image
                        {
                            Width = 46,
                            Height = 46,
                            Source = brand?.Logo,
                        },
                        new StackPanel
                        {
                            VerticalAlignment = VerticalAlignment.Center,
                            Spacing = 3,
                            Children =
                            {
                                new TextBlock
                                {
                                    Text = $"SteamShim {brand?.AppName}",
                                    FontSize = 21,
                                    FontWeight = FontWeight.Bold,
                                },
                                version,
                            },
                        },
                    },
                },
                new TextBlock
                {
                    Text = brand?.AppName switch
                    {
                        "Updater" =>
                            "Check for releases, update SteamShim and repair missing or damaged files.",
                        "Configurator" =>
                            "Edit settings for individual games and save your profiles as INI or JSON files.",
                        _ => "Organize your game library, browse game details, and edit each game's profile.",
                    },
                    LineHeight = 21,
                    TextWrapping = TextWrapping.Wrap,
                },
                repository,
            },
        };
        WindowHeader.StyleDialog(dialog, minHeight: 200, maxHeight: 320);
        return dialog;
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
