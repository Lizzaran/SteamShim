using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Store;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Shell.Views;

public partial class ProfileEditorView
{
    private async void OnFindApp(object? sender, RoutedEventArgs args) => await FindAsync(StoreTarget.AppId);

    private async void OnFindFakeApp(object? sender, RoutedEventArgs args) =>
        await FindAsync(StoreTarget.FakeAppId);

    private async void OnFindDlc(object? sender, RoutedEventArgs args) => await FindAsync(StoreTarget.Dlc);

    private void OnAddManualDlc(object? sender, RoutedEventArgs args)
    {
        // The command appends the editable row after the Click event.
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () =>
            {
                if (DlcRows.ItemCount > 0)
                    DlcRows.ScrollIntoView(DlcRows.ItemCount - 1);
            },
            Avalonia.Threading.DispatcherPriority.Loaded
        );
    }

    private async void OnAddAllDlc(object? sender, RoutedEventArgs args)
    {
        if (DataContext is ProfileEditorViewModel editor)
            await editor.AddOns.ImportAllDlcAsync(StoreSearch.Default);
    }

    private async void OnClearDlc(object? sender, RoutedEventArgs args)
    {
        if (
            DataContext is not ProfileEditorViewModel { AddOns.CanClearDlc: true } editor
            || TopLevel.GetTopLevel(this) is not Window owner
        )
            return;
        var rows = editor.Dlcs;
        var count = rows.Count;
        var message =
            count == 1
                ? "Remove the only DLC entry from this profile?"
                : $"Remove all {count} DLC entries from this profile?";
        var confirmed = await editor.ReadDraftDialogAsync(
            () =>
                new EditorDialogs(owner).Confirm(
                    "Clear all DLC",
                    message + "\n\nChoose Undo to restore this list before saving or editing it again.",
                    "Clear all",
                    "Cancel"
                ),
            false,
            "Could not confirm removal"
        );
        if (confirmed && host == owner && DataContext == editor && editor.Dlcs == rows && rows.Count == count)
            editor.ClearDlc();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is ProfileEditorViewModel editor)
            editor.AddOns.CancelDlcImport();
        DetachEditor();
        base.OnDetachedFromVisualTree(e);
    }

    private async Task FindAsync(StoreTarget target)
    {
        if (
            DataContext is not ProfileEditorViewModel editor
            || TopLevel.GetTopLevel(this) is not Window owner
        )
            return;
        var picker = new StorePicker(target, editor, StoreSearch.Default);
        var results = await editor.ReadDraftDialogAsync(
            () => picker.ShowDialog<StoreItem[]?>(owner),
            null,
            "Could not open search"
        );
        if (host == owner && DataContext == editor)
            picker.ApplySelection(editor, results);
    }
}
