using Avalonia.Controls;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Shell.Views;

public partial class ProfileEditorWindow : Window
{
    public ProfileEditorWindow()
    {
        InitializeComponent();
        // OnInitialized can run before XAML has assigned the minimum dimensions.
        _ = new DesktopWindow(this, "configurator");
    }

    public ProfileEditorWindow(ProfileEditorViewModel editor)
        : this()
    {
        DataContext = editor;
        var dialogs = new EditorDialogs(this);
        editor.AttachDialogs(dialogs);
        Closed += (_, _) => editor.DetachDialogs(dialogs);
        UnsavedChanges.Guard(this, () => editor.IsDirty, () => editor.CanLeaveAsync(), () => Close());
    }
}
