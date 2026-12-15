using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SteamShim.DesktopUI;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Shell.Views;

public partial class ConfigEditorView
{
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
        new("Steam overlay preference   ·   Steam Fix", 3, "FieldOverlay"),
        new("All interfaces   ·   Interfaces", 4, "ToggleAllInterfaces"),
        .. Profile.InterfaceNames.Select(name => new Setting(name + "   ·   Interfaces", 4, name)),
        new("Add manually   ·   DLC", 5, "AddManualDlc"),
        new("Find DLC   ·   DLC", 5, "FindDlc"),
        new("Add all DLC   ·   DLC", 5, "AddAllDlc"),
        new("Clear all   ·   DLC", 5, "ClearDlc"),
    ];
    private Window? host;
    private ConfigEditorViewModel? attached;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        host = TopLevel.GetTopLevel(this) as Window;
        host?.AddHandler(KeyDownEvent, WindowKey, RoutingStrategies.Tunnel);
        attached = DataContext as ConfigEditorViewModel;
        if (attached != null)
            attached.SavedSuccessfully += Saved;
    }

    private void DetachEditor()
    {
        host?.RemoveHandler(KeyDownEvent, WindowKey);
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
            FieldQuery.Clear();
            ResultsBox.IsVisible = false;
            Sections.Focus();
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
        if (e.Key == Key.Down && sender == FieldQuery && FieldHits.ItemCount > 0)
        {
            FieldHits.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Navigate();
            e.Handled = true;
        }
    }

    private void PickHit(object? sender, TappedEventArgs e) => Navigate();

    private void Navigate()
    {
        if (FieldHits.SelectedItem is not Setting choice)
            return;
        Sections.SelectedIndex = choice.Tab;
        FieldQuery.Clear();
        ResultsBox.IsVisible = false;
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
            || DataContext is not ConfigEditorViewModel model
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
        if (
            !copy
            && path.Length != 0
            && !Path.IsPathRooted(path)
            && Path.IsPathFullyQualified(model.InstallDir)
        )
            path = Path.Combine(model.InstallDir, path);
        return DesktopWindow.PathAction(host, path, copy);
    }
}
