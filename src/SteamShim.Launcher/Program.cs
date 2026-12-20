using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Launcher.Views;
using SteamShim.Shell.Desktop;
using SteamShim.Updates;

namespace SteamShim.Launcher;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (new Installation(AppContext.BaseDirectory).Interrupted)
        {
            LauncherCommand.ShowLaunchError(
                "An update is in progress or was interrupted. Finish it in SteamShim.Updater.exe before launching.",
                "SteamShim update"
            );
            return 1;
        }
        if (LauncherCommand.TryParsePlay(args, out var requestedGame))
            return RunPlayRequest(requestedGame);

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

    private static int RunPlayRequest(long gameId)
    {
        // A shortcut starts the game without opening a second launcher window.
        // An already open window owns the library and handles the request there.
        if (LauncherCommand.TrySendPlay(gameId))
            return 0;

        DesktopInfo.Initialize(DesktopBuildInfo.Version, DesktopBuildInfo.Id, check: false);
        using var library = new GameLibrary();
        try
        {
            _ = GameLauncher.Start(library, gameId);
            return 0;
        }
        catch (Exception error)
        {
            DesktopInfo.Record("shortcut-launch", error);
            LauncherCommand.ShowLaunchError(error.Message);
            return 1;
        }
    }

    private static Window CreateMainWindow(
        IClassicDesktopStyleApplicationLifetime life,
        LauncherInstance? instance,
        bool instanceCheck
    )
    {
        var temporary = DesktopSession.IsCheck ? GameLibrary.CreateTemporary() : null;
        var main = temporary != null ? new MainWindow(temporary) : new MainWindow();
        if (temporary == null && !instanceCheck && instance is { IsPrimary: true })
        {
            var model = (LauncherViewModel)main.DataContext!;
            main.EnableUpdates(model.InitialLoad);
            var listener = LauncherPlayListener.TryStart(id =>
                Dispatcher.UIThread.Post(() => model.RequestPlay(id))
            );
            if (listener != null)
                main.Closed += (_, _) => listener.Dispose();
        }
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
