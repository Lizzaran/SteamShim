using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SteamShim.Shell.Views;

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
        await CheckLayoutAsync(editor, new Size(880, 600), new Size(1280, 960))
        && editor.FindControl<AppTitle>("Brand") is { AppName: "Configurator", Logo: not null }
        && editor.FindControl<TextBlock>("ActiveProfile") is { Bounds.Width: > 0, Text: not null }
        && editor.GetVisualDescendants().OfType<TabControl>().SingleOrDefault()?.Items.Count == 6;

    internal static async Task<bool> CheckLayoutAsync(Window main, Size min, Size max) =>
        main.Icon != null
        && main.GetVisualDescendants().OfType<Image>().Any(image => image.Source != null)
        && await CheckLimitsAsync(main, min, max);

    private static async Task<bool> CheckLimitsAsync(Window window, Size min, Size max)
    {
        var resizable = min.Width < max.Width;
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        if (window.Screens.ScreenFromWindow(window) is { } screen)
        {
            var available = screen.WorkingArea.Size.ToSize(screen.Scaling);
            min = min.Constrain(available);
            max = max.Constrain(available);
        }
        // Allow one logical pixel for rounding on fractional display scales.
        bool HasSize(Size size) =>
            Math.Abs(window.Bounds.Width - size.Width) <= 1
            && Math.Abs(window.Bounds.Height - size.Height) <= 1;
        var initial = window.Bounds.Size;
        if (
            window.CanMaximize
            || window.CanResize != resizable
            || window.MinWidth != min.Width
            || window.MinHeight != min.Height
            || window.MaxWidth != max.Width
            || window.MaxHeight != max.Height
            || initial.Width < min.Width - 1
            || initial.Height < min.Height - 1
            || initial.Width > max.Width + 1
            || initial.Height > max.Height + 1
        )
            return false;
        window.WindowState = WindowState.Maximized;
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        if (window.WindowState != WindowState.Normal || !HasSize(initial))
            return false;
        if (!resizable)
            return true;
        foreach (var (size, expected) in new[] { (max + new Size(120, 120), max), (new Size(400, 300), min) })
        {
            window.Width = size.Width;
            window.Height = size.Height;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (!HasSize(expected))
                return false;
        }
        return true;
    }

    internal static async Task<bool> CheckDialogLayoutAsync(Window dialog, Size min, Size max)
    {
        if (!await CheckLimitsAsync(dialog, min, max))
            return false;
        if (!OperatingSystem.IsWindows())
            return true;
        var header = dialog.GetVisualDescendants().OfType<WindowHeader>().Single();
        var controls = header.GetVisualDescendants().ToArray();
        var captions = controls
            .OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("caption"))
            .ToArray();
        return header.Classes.Contains("dialog")
            && captions is [{ Name: "CloseWindow", IsEffectivelyEnabled: true }]
            && controls
                .OfType<TextBlock>()
                .Any(t =>
                    t.Name == "DialogTitle"
                    && t.IsEffectivelyVisible
                    && t.Bounds.Width > 0
                    && t.Text == dialog.Title
                );
    }

    internal static async Task<bool> CheckDialogAsync(Window owner, Task closed, Size min, Size max)
    {
        if (owner.OwnedWindows.SingleOrDefault() is not Window dialog)
            return false;
        try
        {
            return await CheckDialogLayoutAsync(dialog, min, max);
        }
        finally
        {
            dialog.Close();
            await closed;
        }
    }

    private static async Task<bool> CheckDialogsAsync(Window owner)
    {
        var dialogs = new EditorDialogs(owner);
        return await CheckAboutAsync(owner)
            && await CheckDialogAsync(
                owner,
                dialogs.AskUnsavedAsync(),
                new Size(420, 160),
                new Size(420, 240)
            )
            && await CheckDialogAsync(
                owner,
                dialogs.Confirm("Confirm", "Continue?"),
                new Size(500, 168),
                new Size(500, 460)
            )
            && await CheckDialogAsync(
                owner,
                dialogs.ShowMessage("Details", new string('x', 4000)),
                new Size(500, 168),
                new Size(500, 460)
            )
            && await CheckDialogAsync(
                owner,
                new StorePicker().ShowDialog(owner),
                new Size(580, 460),
                new Size(1040, 850)
            );
    }

    private static async Task<bool> CheckAboutAsync(Window owner)
    {
        var dialog = DesktopWindow.CreateAbout(owner);
        var brand = owner.FindControl<AppTitle>("Brand");
        var closed = dialog.ShowDialog(owner);
        try
        {
            if (!await CheckDialogLayoutAsync(dialog, new Size(420, 200), new Size(420, 320)))
                return false;
            var controls = dialog.GetVisualDescendants().ToArray();
            var visible = controls.OfType<Button>().Where(b => b.IsEffectivelyVisible);
            var buttons = visible.Where(b => b is not HyperlinkButton).ToArray();
            var links = visible.OfType<HyperlinkButton>().ToArray();
            var ok =
                dialog.WindowDecorations == WindowDecorations.None
                && !dialog.CanResize
                && buttons is [{ Name: "CloseWindow", IsEffectivelyEnabled: true }]
                && links is [{ IsEffectivelyEnabled: true, Content: "View on GitHub" } link]
                && link.NavigateUri?.AbsoluteUri == "https://github.com/Lizzaran/SteamShim"
                && brand?.Logo != null
                && controls.OfType<Image>().Any(image => image.Source == brand.Logo)
                && controls.OfType<TextBlock>().Any(label => label.Text == $"SteamShim {brand.AppName}")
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
                    // The updater materializes its release notes only after loading a release.
                    var ok = await verify();
                    var brand = main.FindControl<AppTitle>("Brand");
                    ok &=
                        brand is { Logo: not null, AppName: not null }
                        && main.Title?.StartsWith("SteamShim " + brand.AppName, StringComparison.Ordinal)
                            == true
                        && (
                            brand.AppName == "Updater"
                                ? main.GetVisualDescendants().OfType<SelectableTextBlock>().Any()
                                : main.GetVisualDescendants().OfType<TextBox>().Any()
                        );
                    if (OperatingSystem.IsWindows())
                    {
                        ok &=
                            main.WindowDecorations == WindowDecorations.None
                            && main.IsExtendedIntoWindowDecorations;
                        if (!instanceCheck)
                            ok &= await CheckDialogsAsync(main);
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
                            && main.MinWidth <= main.MaxWidth
                            && double.IsFinite(main.MaxWidth)
                            && main.MinHeight > 0
                            && main.MinHeight <= main.MaxHeight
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
