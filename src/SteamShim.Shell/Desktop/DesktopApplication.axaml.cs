using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace SteamShim.Shell.Desktop;

internal sealed partial class DesktopApplication : Application
{
    internal required Func<IClassicDesktopStyleApplicationLifetime, Window> CreateMainWindow { get; init; }

    internal static AppBuilder Configure(
        Func<IClassicDesktopStyleApplicationLifetime, Window> createWindow
    ) => AppBuilder.Configure(() => new DesktopApplication { CreateMainWindow = createWindow });

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
            life.MainWindow = CreateMainWindow(life);
        base.OnFrameworkInitializationCompleted();
    }
}
