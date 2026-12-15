using Avalonia;

namespace SteamShim.Configurator;

internal static class Program
{
    /// <summary>INI passed as a command-line argument - opened directly at startup.</summary>
    internal static string? StartupIniPath;

    [STAThread]
    public static void Main(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            {
                StartupIniPath = arg;
            }
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
