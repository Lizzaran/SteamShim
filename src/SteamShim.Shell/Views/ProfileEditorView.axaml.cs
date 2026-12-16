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
        new("Language   ·   General", 0, "FieldLanguage"),
        new("Build ID   ·   General", 0, "FieldBuildId"),
        new("Installation directory   ·   General", 0, "FieldInstallDir"),
        new("Data directory   ·   General", 0, "FieldDataDirectory"),
        new("Game executable   ·   Game & Loader", 1, "FieldExecutable"),
        new("Game arguments   ·   Game & Loader", 1, "FieldArguments"),
        new("Working directory   ·   Game & Loader", 1, "FieldWorkingFolder"),
        new("Steam App ID   ·   Steam Fix", 3, "FieldAppId"),
        new("Fake App ID   ·   Steam Fix", 3, "FieldFakeAppId"),
        new("Find App ID   ·   Steam Fix", 3, "FindApp"),
        new("Find Fake App ID   ·   Steam Fix", 3, "FindFakeApp"),
        new("Steam overlay preference   ·   Steam Fix", 3, "FieldOverlay"),
        new("Unlock all DLC   ·   Steam Fix", 3, "FieldUnlockAllDlc"),
        new("DLL cloaking   ·   Steam Fix", 3, "FieldHideModule"),
        new("Photon integration   ·   Steam Fix", 3, "FieldPhotonIntegration"),
        new("Strict interfaces   ·   Steam Fix", 3, "FieldStrictInterfaces"),
        new("Injection method   ·   Injection & Stealth", 2, "FieldMethod"),
        new("Log file   ·   Injection & Stealth", 2, "FieldLog"),
        new("DLL(s) to inject   ·   Injection & Stealth", 2, "FieldDlls"),
        new("Inject child processes   ·   Injection & Stealth", 2, "FieldInject"),
        new("Bootstrap export   ·   Injection & Stealth", 2, "FieldBootstrap"),
        new("Parent process spoof   ·   Injection & Stealth", 2, "FieldSpoofParent"),
        new("Watch interval   ·   Injection & Stealth", 2, "FieldPollMs"),
        new("Linger after exit   ·   Injection & Stealth", 2, "FieldLinger"),
        new("Verify injection   ·   Injection & Stealth", 2, "FieldVerify"),
        new("Debug follow   ·   Injection & Stealth", 2, "FieldDebug"),
        new("Hide console window   ·   Injection & Stealth", 2, "FieldHidden"),
        new("Start minimized   ·   Injection & Stealth", 2, "FieldMinimize"),
        new("Exit after launch   ·   Injection & Stealth", 2, "FieldNoWait"),
        new("Verbose output   ·   Injection & Stealth", 2, "FieldVerbose"),
        new("Quiet output   ·   Injection & Stealth", 2, "FieldQuiet"),
        new("steam_appid.txt handling   ·   Injection & Stealth", 2, "FieldRemoveSteamAppId"),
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
        string path = key switch
        {
            nameof(model.InstallDir) => model.InstallDir,
            nameof(model.WorkingFolder) => model.WorkingFolder,
            nameof(model.DataDirectory) => model.DataDirectory,
            nameof(model.Executable) => model.Executable,
            _ => "",
        };
        return DesktopWindow.PathAction(host, copy ? path : model.ExplorerPath(path), copy);
    }
}
