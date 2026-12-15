using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Layout;

namespace SteamShim.Shell.Views;

/// <summary>Shares the application header with the Windows title bar.</summary>
public sealed class WindowHeader : ContentControl
{
    private Window? owner;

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
        WindowDrawnDecorations.SetTitleBarDecorations(window, TitleBarDecorations.None);
        window.ExtendClientAreaTitleBarHeightHint = 0;
        window.ExtendClientAreaToDecorationsHint = true;
        window.PropertyChanged += OnWindowChanged;
        SyncState(window);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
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
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        DockPanel.SetDock(header, Dock.Top);
        window.Content = new DockPanel { Children = { header, contents } };
    }
}
