using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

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
            if (arg.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) && File.Exists(arg))
            {
                StartupIniPath = Path.GetFullPath(arg);
            }
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
