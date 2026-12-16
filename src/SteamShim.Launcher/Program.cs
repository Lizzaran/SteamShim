using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Launcher.Views;
using SteamShim.Shell.Desktop;

namespace SteamShim.Launcher;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var instanceCheck = args is ["--ui-check-instance", _] && Guid.TryParseExact(args[1], "N", out _);
        using var owner = args is not ["--ui-check"]
            ? new LauncherInstance(instanceCheck ? "SteamShim.Test." + args[1] : "SteamShim.Desktop.Launcher")
            : null;
        if (owner is { IsPrimary: false })
            return instanceCheck ? 12 : 0;
        return DesktopSession.Run(
            DesktopApplication
                .Configure(life => CreateMainWindow(life, owner, instanceCheck))
                .UseWin32()
                .UseSkia()
                .UseHarfBuzz()
                .With(
                    new Win32PlatformOptions
                    {
                        RenderingMode = [Win32RenderingMode.Wgl, Win32RenderingMode.Software],
                    }
                ),
            args,
            DesktopBuildInfo.Version,
            DesktopBuildInfo.Id,
            instanceCheck
        );
    }

    private static Window CreateMainWindow(
        IClassicDesktopStyleApplicationLifetime life,
        LauncherInstance? instance,
        bool instanceCheck
    )
    {
        var temporary = DesktopSession.IsCheck ? GameLibrary.CreateTemporary() : null;
        var main = temporary != null ? new MainWindow(temporary) : new MainWindow();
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
        if (temporary != null)
            DesktopSession.CheckWindow(
                life,
                main,
                async () =>
                {
                    var model = (LauncherViewModel)main.DataContext!;
                    await model.InitialLoad;
                    var ok = !model.HasGames && !model.LoadFailed && model.Selected is null;
                    return ok && (instanceCheck || await WindowChecks.VerifyAsync(main, model, temporary));
                },
                instanceCheck
            );
        return main;
    }
}
