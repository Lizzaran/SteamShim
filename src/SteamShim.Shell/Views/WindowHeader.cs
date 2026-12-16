using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace SteamShim.Shell.Views;

/// <summary>Shares the application header with the Windows title bar.</summary>
public sealed class WindowHeader : ContentControl
{
    private Window? owner;
    private Control? resizeTarget;

    public WindowHeader()
    {
        AddHandler(Button.ClickEvent, (_, args) =>
        {
            if (owner is null || args.Source is not Button button)
            {
                return;
            }
            switch (WindowDecorationProperties.GetElementRole(button))
            {
                case WindowDecorationsElementRole.MinimizeButton:
                    owner.WindowState = WindowState.Minimized;
                    break;
                case WindowDecorationsElementRole.MaximizeButton:
                    if (!owner.CanMaximize)
                        return;
                    owner.WindowState =
                        owner.WindowState == WindowState.Maximized
                            ? WindowState.Normal
                            : WindowState.Maximized;
                    break;
                case WindowDecorationsElementRole.CloseButton:
                    owner.Close();
                    break;
                default:
                    return;
            }
            args.Handled = true;
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!OperatingSystem.IsWindows() || TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        owner = window;
        // A custom title bar alone leaves the Windows focus border on three sides.
        window.WindowDecorations = WindowDecorations.None;
        WindowDrawnDecorations.SetTitleBarDecorations(window, TitleBarDecorations.None);
        window.ExtendClientAreaTitleBarHeightHint = 0;
        window.ExtendClientAreaToDecorationsHint = true;
        if (window.CanResize && window.Content is Control content)
        {
            resizeTarget = content;
            AdornerLayer.SetAdorner(content, CreateResizeFrame());
        }
        window.PropertyChanged += OnWindowChanged;
        SyncState(window);
    }

    // Let Avalonia perform native resizing. Only the outer edges participate in hit testing.
    private static Panel CreateResizeFrame()
    {
        var frame = new Panel();
        void Grip(WindowDecorationsElementRole role, HorizontalAlignment x, VerticalAlignment y)
        {
            var grip = new Border
            {
                Background = Brushes.Transparent,
                HorizontalAlignment = x,
                VerticalAlignment = y,
            };
            if (x != HorizontalAlignment.Stretch)
                grip.Width = 6;
            if (y != VerticalAlignment.Stretch)
                grip.Height = 6;
            WindowDecorationProperties.SetElementRole(grip, role);
            frame.Children.Add(grip);
        }

        Grip(WindowDecorationsElementRole.ResizeW, HorizontalAlignment.Left, VerticalAlignment.Stretch);
        Grip(WindowDecorationsElementRole.ResizeE, HorizontalAlignment.Right, VerticalAlignment.Stretch);
        Grip(WindowDecorationsElementRole.ResizeN, HorizontalAlignment.Stretch, VerticalAlignment.Top);
        Grip(WindowDecorationsElementRole.ResizeS, HorizontalAlignment.Stretch, VerticalAlignment.Bottom);
        Grip(WindowDecorationsElementRole.ResizeNW, HorizontalAlignment.Left, VerticalAlignment.Top);
        Grip(WindowDecorationsElementRole.ResizeNE, HorizontalAlignment.Right, VerticalAlignment.Top);
        Grip(WindowDecorationsElementRole.ResizeSW, HorizontalAlignment.Left, VerticalAlignment.Bottom);
        Grip(WindowDecorationsElementRole.ResizeSE, HorizontalAlignment.Right, VerticalAlignment.Bottom);
        return frame;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (resizeTarget is not null)
        {
            AdornerLayer.SetAdorner(resizeTarget, null);
            resizeTarget = null;
        }
        if (owner is not null)
        {
            owner.PropertyChanged -= OnWindowChanged;
            owner = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (
            owner is not null
            && (
                args.Property == Window.WindowStateProperty
                || args.Property == Window.CanMaximizeProperty
                || args.Property.Name == nameof(Window.OffScreenMargin)
                || args.Property == Window.IsExtendedIntoWindowDecorationsProperty
            )
        )
        {
            SyncState(owner);
        }
    }

    private void SyncState(Window window)
    {
        if (!window.CanMaximize && window.WindowState == WindowState.Maximized)
            window.WindowState = WindowState.Normal;
        Classes.Set("integrated", window.IsExtendedIntoWindowDecorations);
        Classes.Set("limited", !window.CanMaximize);
        Classes.Set("maximized", window.WindowState == WindowState.Maximized);
        window.Padding = window.OffScreenMargin;
    }

    // Keep platform dialogs native. Application-owned prompts only need a close button.
    public static void StyleDialog(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.Content is not Control contents)
        {
            return;
        }
        window.Content = null;
        var header = new WindowHeader
        {
            Classes = { "compact" },
            Content = new TextBlock
            {
                Text = window.Title,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        DockPanel.SetDock(header, Dock.Top);
        window.Content = new DockPanel { Children = { header, contents } };
    }
}
