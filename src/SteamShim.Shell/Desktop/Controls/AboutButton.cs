using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace SteamShim.Shell.Desktop;

public sealed class AboutButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    public AboutButton()
    {
        Content = new PathIcon
        {
            Width = 17,
            Height = 17,
            Data = Geometry.Parse(
                "M12 1 A11 11 0 1 1 11.99 1 Z M12 3 A9 9 0 1 0 12.01 3 Z M11 10 H13 V18 H11 Z M11 6 H13 V8 H11 Z"
            ),
        };
        Classes.Add("flat");
        Padding = new Thickness(9);
        ToolTip.SetTip(this, "About SteamShim (F1)");
        Avalonia.Automation.AutomationProperties.SetName(this, "About SteamShim");
    }

    protected override void OnClick()
    {
        if (TopLevel.GetTopLevel(this) is Window window)
            DesktopWindow.About(window);
    }
}
