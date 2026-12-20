using Avalonia.Controls;
using Avalonia.Media;

namespace SteamShim.Shell.Desktop;

public partial class AppTitle : UserControl
{
    public AppTitle() => InitializeComponent();

    public string? AppName
    {
        get => AppLabel.Text;
        set => AppLabel.Text = value;
    }

    public IImage? Logo
    {
        get => AppIcon.Source;
        set => AppIcon.Source = value;
    }
}
