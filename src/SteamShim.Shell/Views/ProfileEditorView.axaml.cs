using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Profiles;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Shell.Views;

public partial class ProfileEditorView : UserControl
{
    public ProfileEditorView() => InitializeComponent();

    private sealed record Setting(string Label, int Tab, string Name)
    {
        public override string ToString() => Label;
    }

    private static readonly Setting[] Choices =
    [
        new("Game executable   ·   Launch", 0, "FieldExecutable"),
        new("Game arguments   ·   Launch", 0, "FieldArguments"),
        new("Working directory   ·   Launch", 0, "FieldWorkingFolder"),
        new("Start minimized   ·   Launch", 0, "FieldMinimize"),
        new("Show console window   ·   Launch", 0, "FieldShowConsole"),
        new("Exit after launch   ·   Launch", 0, "FieldNoWait"),
        new("Language   ·   Emulation", 1, "FieldLanguage"),
        new("Build ID   ·   Emulation", 1, "FieldBuildId"),
        new("Installation directory   ·   Emulation", 1, "FieldInstallDir"),
        new("Data directory   ·   Emulation", 1, "FieldDataDirectory"),
        new("Steam App ID   ·   Emulation", 1, "FieldAppId"),
        new("Fake App ID   ·   Emulation", 1, "FieldFakeAppId"),
        new("Find App ID   ·   Emulation", 1, "FindApp"),
        new("Find Fake App ID   ·   Emulation", 1, "FindFakeApp"),
        new("Steam overlay preference   ·   Emulation", 1, "FieldOverlay"),
        new("Unlock all DLC   ·   Emulation", 1, "FieldUnlockAllDlc"),
        new("Photon integration   ·   Emulation", 1, "FieldPhotonIntegration"),
        new("DLL cloaking   ·   Stealth", 2, "FieldHideModule"),
        new("Parent process spoof   ·   Stealth", 2, "FieldSpoofParent"),
        new("steam_appid.txt handling   ·   Stealth", 2, "FieldRemoveSteamAppId"),
        new("Injection method   ·   Injection", 3, "FieldMethod"),
        new("DLL(s) to inject   ·   Injection", 3, "FieldDlls"),
        new("Inject child processes   ·   Injection", 3, "FieldInject"),
        new("Bootstrap export   ·   Advanced", 3, "FieldBootstrap"),
        new("Log file   ·   Advanced", 3, "FieldLog"),
        new("Watch interval   ·   Advanced", 3, "FieldPollMs"),
        new("Linger after exit   ·   Advanced", 3, "FieldLinger"),
        new("Verify injection   ·   Advanced", 3, "FieldVerify"),
        new("Debug follow   ·   Advanced", 3, "FieldDebug"),
        new("Verbose output   ·   Advanced", 3, "FieldVerbose"),
        new("Quiet output   ·   Advanced", 3, "FieldQuiet"),
        new("All interfaces   ·   Interfaces", 4, "ToggleAllInterfaces"),
        .. Profile.InterfaceNames.Select(name => new Setting(name + "   ·   Interfaces", 4, name)),
        new("Add manually   ·   DLC", 5, "AddManualDlc"),
        new("Find DLC   ·   DLC", 5, "FindDlc"),
        new("Add all DLC   ·   DLC", 5, "AddAllDlc"),
        new("Clear all   ·   DLC", 5, "ClearDlc"),
    ];
    private Window? host;
    private ProfileEditorViewModel? attached;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        host = TopLevel.GetTopLevel(this) as Window;
        host?.AddHandler(KeyDownEvent, WindowKey, RoutingStrategies.Tunnel);
        host?.AddHandler(PointerPressedEvent, WindowPressed, RoutingStrategies.Tunnel);
        attached = DataContext as ProfileEditorViewModel;
        if (attached != null)
            attached.SavedSuccessfully += Saved;
    }

    private void DetachEditor()
    {
        host?.RemoveHandler(KeyDownEvent, WindowKey);
        host?.RemoveHandler(PointerPressedEvent, WindowPressed);
        if (attached != null)
            attached.SavedSuccessfully -= Saved;
        attached = null;
        host = null;
    }

    private void Saved()
    {
        if (host != null)
            DesktopWindow.Notify(host, "Profile saved");
    }

    private void DismissSearch()
    {
        ResultsBox.IsVisible = false;
        FieldQuery.Clear();
    }

    private void ClearSearch(object? sender, RoutedEventArgs e)
    {
        DismissSearch();
        FieldQuery.Focus();
    }

    private void WindowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ResultsBox.IsVisible && !SearchBox.IsPointerOver && !ResultsBox.IsPointerOver)
            DismissSearch();
    }

    private void WindowKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            FieldQuery.Focus();
            FieldQuery.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && (ResultsBox.IsVisible || FieldQuery.IsFocused))
        {
            DismissSearch();
            Sections.ContainerFromIndex(Sections.SelectedIndex)?.Focus(NavigationMethod.Tab);
            e.Handled = true;
        }
        else if (ResultsBox.IsVisible && e.Key == Key.Tab)
            DismissSearch();
        else if (
            ResultsBox.IsVisible
            && FieldQuery.IsFocused
            && e.Key is Key.Down or Key.Up
            && FieldHits.ItemCount > 0
        )
        {
            var delta = e.Key == Key.Down ? 1 : -1;
            FieldHits.SelectedIndex = Math.Clamp(FieldHits.SelectedIndex + delta, 0, FieldHits.ItemCount - 1);
            FieldHits.ScrollIntoView(FieldHits.SelectedIndex);
            e.Handled = true;
        }
    }

    private void SearchEdited(object? sender, TextChangedEventArgs e)
    {
        var words = (FieldQuery.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        ResultsBox.IsVisible = words.Length != 0;
        if (!ResultsBox.IsVisible)
            return;
        var rows = Choices
            .Where(choice =>
                words.All(term =>
                    choice.Label.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || choice.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                )
            )
            .ToArray();
        FieldHits.ItemsSource = rows;
        EmptyFields.IsVisible = rows.Length == 0;
        FieldHits.IsVisible = rows.Length != 0;
        FieldHits.SelectedIndex = rows.Length == 0 ? -1 : 0;
    }

    private void SearchKey(object? sender, KeyEventArgs e)
    {
        if (!ResultsBox.IsVisible)
            return;
        if (e.Key == Key.Enter)
        {
            Navigate();
            e.Handled = true;
        }
    }

    private void PickHit(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual visual && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null)
            Navigate();
    }

    private void Navigate()
    {
        if (FieldHits.SelectedItem is not Setting choice)
            return;
        Sections.SelectedIndex = choice.Tab;
        DismissSearch();
        Dispatcher.UIThread.Post(
            () =>
            {
                if (host == null)
                    return;
                var target = this.GetVisualDescendants()
                    .OfType<Control>()
                    .FirstOrDefault(c =>
                        c.Name == choice.Name
                        || c is ToggleSwitch { DataContext: InterfaceChoice option }
                            && option.Name == choice.Name
                    );
                target?.BringIntoView();
                target?.Focus(NavigationMethod.Tab);
            },
            DispatcherPriority.Loaded
        );
    }

    private async void CopyField(object? sender, RoutedEventArgs e) => await FieldAction(sender, true);

    private async void ExploreField(object? sender, RoutedEventArgs e) => await FieldAction(sender, false);

    private Task FieldAction(object? sender, bool copy)
    {
        if (
            host == null
            || DataContext is not ProfileEditorViewModel model
            || sender is not Button { Tag: string key }
        )
            return Task.CompletedTask;
        if (key == nameof(model.DataDirectory))
            return DesktopWindow.PathAction(
                host,
                copy && model.DataDirectory.Length > 0 ? model.DataDirectory : model.DataPath,
                copy
            );
        string path = key switch
        {
            nameof(model.InstallDir) => model.InstallDir,
            nameof(model.WorkingFolder) => model.WorkingFolder,
            nameof(model.Executable) => model.Executable,
            _ => "",
        };
        return DesktopWindow.PathAction(host, copy ? path : model.ExplorerPath(path), copy);
    }
}
