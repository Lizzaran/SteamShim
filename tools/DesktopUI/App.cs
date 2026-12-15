using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SteamShim.Shell.ViewModels;

namespace SteamShim.DesktopUI;

public sealed partial class GuiApplication : Application
{
    static bool check;
#if !CONFIGURATOR
    private static LauncherInstance? instance;
    private static bool instanceCheck;
#endif

    [STAThread]
    public static int Main(string[] args)
    {
        check = args is ["--ui-check"];
#if !CONFIGURATOR
        instanceCheck = args is ["--ui-check-instance", _] && Guid.TryParseExact(args[1], "N", out _);
        check |= instanceCheck;
        using var owner =
            !check || instanceCheck
                ? new LauncherInstance(
                    instanceCheck ? "SteamShim.Test." + args[1] : "SteamShim.Desktop.Launcher"
                )
                : null;
        if (owner is { IsPrimary: false })
            return instanceCheck ? 12 : 0;
        instance = owner;
#endif
        DesktopInfo.LogToDisk = !check;
        if (check && Environment.GetEnvironmentVariable("STEAMSHIM_TEST_BUILD") is { } expected)
        {
            if (!string.Equals(expected, DesktopInfo.BuildId, StringComparison.Ordinal))
                return 43;
        }
        return AppBuilder
            .Configure<GuiApplication>()
            .UsePlatformDetect()
            .WithInterFont()
            .StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
        {
#if CONFIGURATOR
            var model = new ConfigEditorViewModel();
            var main = new SteamShim.Configurator.Views.MainWindow(model);
#else
            var main = check
                ? new SteamShim.Launcher.Views.MainWindow(
                    SteamShim.Shell.Library.GameLibrary.CreateTemporary()
                )
                : new SteamShim.Launcher.Views.MainWindow();
            main.Opened += (_, _) =>
                instance?.OnActivation(() =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (instanceCheck)
                        {
                            life.Shutdown(0);
                            return;
                        }
                        if (!main.IsVisible)
                            return;
                        if (main.WindowState == WindowState.Minimized)
                            main.WindowState = WindowState.Normal;
                        var target = life.Windows.LastOrDefault(w => w.IsVisible && w.IsEnabled) ?? main;
                        target.Activate();
                    })
                );
#endif
            if (check)
            {
                main.ShowInTaskbar = false;
                main.Opacity = 0;
                main.ShowActivated = false;
                main.Opened += (_, _) =>
                    Dispatcher.UIThread.Post(
#if CONFIGURATOR
                        () =>
#else
                        async () =>
#endif
                        {
                            bool ok =
                                main.Bounds.Width > 400
                                && main.GetVisualDescendants().OfType<TextBox>().Any();
#if CONFIGURATOR
                            ok &= main.GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Any(x => x.Text == "Game preferences");
                            ok &=
                                main.GetVisualDescendants()
                                    .OfType<TabControl>()
                                    .SingleOrDefault()
                                    ?.Items.Count == 6;
                            model.Language = "german";
                            ok &= model.IsDirty;
                            model.Language = "english";
#else
                            var model = (SteamShim.Launcher.ViewModels.LauncherViewModel)main.DataContext!;
                            await model.InitialLoad;
                            ok &= !model.HasGames && !model.LoadFailed && model.Selected is null;
#endif
                            if (OperatingSystem.IsWindows())
                            {
                                ok &= main.IsExtendedIntoWindowDecorations;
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
                                    && main.MinWidth < main.MaxWidth
                                    && double.IsFinite(main.MaxWidth)
                                    && main.MinHeight < main.MaxHeight
                                    && double.IsFinite(main.MaxHeight);
                            }
#if !CONFIGURATOR
                            if (instanceCheck && ok)
                            {
                                DispatcherTimer.RunOnce(() => life.Shutdown(42), TimeSpan.FromSeconds(25));
                                return;
                            }
#endif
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
            life.MainWindow = main;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
