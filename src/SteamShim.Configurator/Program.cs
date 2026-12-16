using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Configurator;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) =>
        DesktopSession.Run(
            DesktopApplication
                .Configure(CreateMainWindow)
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
            DesktopBuildInfo.Id
        );

    private static Window CreateMainWindow(IClassicDesktopStyleApplicationLifetime life)
    {
        var model = new ProfileEditorViewModel();
        var main = new ProfileEditorWindow(model);
        if (DesktopSession.IsCheck)
            DesktopSession.CheckWindow(life, main, () => WindowChecks.VerifyAsync(main, model));
        return main;
    }
}
