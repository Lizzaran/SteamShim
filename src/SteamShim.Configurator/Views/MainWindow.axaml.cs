using Avalonia.Controls;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.Configurator.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(ConfigEditorViewModel editor)
        : this()
    {
        DataContext = editor;
        editor.AttachDialogs(new EditorDialogs(this));
        UnsavedChanges.Guard(this, () => editor.IsDirty, () => editor.CanLeaveAsync(), () => Close());
    }
}
