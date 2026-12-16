using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace SteamShim.Shell.Desktop;

internal static class DesktopSession
{
    internal static bool IsCheck { get; private set; }

    internal static int Run(
        AppBuilder builder,
        string[] args,
        string version,
        string buildId,
        bool instanceCheck = false
    )
    {
        IsCheck = instanceCheck || args is ["--ui-check"];
        DesktopInfo.Initialize(version, buildId, IsCheck);
        if (
            IsCheck
            && Environment.GetEnvironmentVariable("STEAMSHIM_TEST_BUILD") is { } expected
            && !string.Equals(expected, buildId, StringComparison.Ordinal)
        )
            return 43;
        return builder.StartWithClassicDesktopLifetime(args);
    }

    internal static async Task<bool> CheckEditorLayoutAsync(Window editor) =>
        await CheckLayoutAsync(editor, 880, 600)
        && editor.GetVisualDescendants().OfType<TabControl>().SingleOrDefault()?.Items.Count == 6;

    internal static async Task<bool> CheckLayoutAsync(Window main, double minWidth, double minHeight)
    {
        var screen = main.Screens.ScreenFromWindow(main);
        var width = screen == null ? minWidth : Math.Min(minWidth, screen.WorkingArea.Width / screen.Scaling);
        var height =
            screen == null ? minHeight : Math.Min(minHeight, screen.WorkingArea.Height / screen.Scaling);
        // Try to shrink past both limits. Windows can add caption space to the final size.
        main.Width = 400;
        main.Height = 300;
        var bounds = await Dispatcher.UIThread.InvokeAsync(() => main.Bounds, DispatcherPriority.Background);
        return main.Icon != null
            && main.GetVisualDescendants().OfType<Image>().Any(image => image.Source != null)
            && main.MinWidth == width
            && main.MinHeight == height
            && bounds.Width >= width - 1
            && bounds.Height >= height - 1;
    }

    private static async Task<bool> CheckAboutAsync(Window owner)
    {
        var dialog = DesktopWindow.CreateAbout(owner);
        dialog.Opacity = 0;
        dialog.ShowActivated = false;
        var closed = dialog.ShowDialog(owner);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var controls = dialog.GetVisualDescendants().ToArray();
            var buttons = controls.OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
            var ok =
                dialog.WindowDecorations == WindowDecorations.None
                && !dialog.CanResize
                && buttons is [{ Name: "CloseWindow", IsEffectivelyEnabled: true }]
                && controls.OfType<Image>().Any(image => image.Source != null)
                && controls
                    .OfType<TextBlock>()
                    .Any(t => t.Text?.StartsWith(DesktopInfo.Version, StringComparison.Ordinal) == true);
            dialog.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            return ok && !dialog.IsVisible;
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
            await closed;
        }
    }

    internal static void CheckWindow(
        IClassicDesktopStyleApplicationLifetime life,
        Window main,
        Func<Task<bool>> verify,
        bool instanceCheck = false
    )
    {
        main.Opened += (_, _) =>
            Dispatcher.UIThread.Post(
                async () =>
                {
                    bool ok = main.GetVisualDescendants().OfType<TextBox>().Any();
                    ok &= await verify();
                    if (OperatingSystem.IsWindows())
                    {
                        ok &=
                            main.WindowDecorations == WindowDecorations.None
                            && main.IsExtendedIntoWindowDecorations;
                        if (!instanceCheck)
                            ok &= await CheckAboutAsync(main);
                        var buttons = main.GetVisualDescendants()
                            .OfType<Button>()
                            .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("caption"))
                            .ToArray();
                        ok &=
                            buttons.Length == 3
                            && buttons.Any(b => b.Name == "CloseWindow" && b.IsEffectivelyEnabled)
                            && buttons.Any(b => b.Name == "Maximize" && !b.IsEffectivelyEnabled)
                            && buttons.Any(b => b.Name == "Minimize" && b.IsEffectivelyEnabled)
                            && !main.CanMaximize
                            && main.CanResize
                            && main.MinWidth > 0
                            && main.MinWidth < main.MaxWidth
                            && double.IsFinite(main.MaxWidth)
                            && main.MinHeight > 0
                            && main.MinHeight < main.MaxHeight
                            && double.IsFinite(main.MaxHeight);
                    }
                    if (instanceCheck && ok)
                    {
                        DispatcherTimer.RunOnce(() => life.Shutdown(42), TimeSpan.FromSeconds(25));
                        return;
                    }
                    // An older executable cannot silently pass the fingerprint check.
                    life.Shutdown(
                        !ok ? 41
                        : Environment.GetEnvironmentVariable("STEAMSHIM_TEST_BUILD") != null ? 44
                        : 0
                    );
                },
                DispatcherPriority.Background
            );
    }
}
