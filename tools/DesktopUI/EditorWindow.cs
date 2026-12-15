using SteamShim.DesktopUI;

namespace SteamShim.Configurator.Views;

public partial class MainWindow
{
    protected override void OnInitialized()
    {
        base.OnInitialized();
        _ = new DesktopWindow(this, "configurator");
    }
}
