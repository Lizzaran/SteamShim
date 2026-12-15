using SteamShim.DesktopUI;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Configurator.Views;

public partial class MainWindow
{
    protected override void OnInitialized()
    {
        base.OnInitialized();
        _ = new DesktopWindow(this, "configurator");
        Closed += (_, _) => (DataContext as ConfigEditorViewModel)?.CancelDlcImport();
    }
}
