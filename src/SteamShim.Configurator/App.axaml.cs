using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using SteamShim.Configurator.Views;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Configurator;

public class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Fault tolerance: an unhandled exception on a UI thread must never
        // kill the configurator silently - it is logged and surfaced instead.
        Dispatcher.UIThread.UnhandledException += (_, args) =>
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "steamshim-configurator-error.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {args.Exception}\r\n"
                );
            }
            catch
            {
                // Logging is best effort.
            }

            args.Handled = true;
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = new ConfigEditorViewModel();
            var window = new MainWindow(viewModel);
            if (Program.StartupIniPath is string path)
            {
                // The window must be visible before it can own a load error dialog.
                window.Opened += async (_, _) => await viewModel.OpenAsync(path);
            }

            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
