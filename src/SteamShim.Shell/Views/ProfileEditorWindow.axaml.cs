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
        editor.AttachDialogs(new EditorDialogs(this));
        UnsavedChanges.Guard(this, () => editor.IsDirty, () => editor.CanLeaveAsync(), () => Close());
    }
}
