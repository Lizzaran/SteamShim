using Avalonia.Controls;

namespace SteamShim.Launcher.Views;

// The bound value changes only after confirmation and a successful save.
public sealed class ModeOption : RadioButton
{
    protected override Type StyleKeyOverride => typeof(RadioButton);

    protected override void Toggle() { }
}
