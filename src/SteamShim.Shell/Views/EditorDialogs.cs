using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Shell.Views;

/// <summary>File pickers and modal prompts for an editor or library window.</summary>
public sealed class EditorDialogs(Window owner) : IDialogs
{
    public Task<UnsavedChoice> AskUnsavedAsync() => UnsavedChanges.AskAsync(owner);

    public async Task<string?> PickOpenFile(string title, string patternName, params string[] patterns)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(patternName) { Patterns = patterns }],
            }
        );
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickSaveFile(
        string title,
        string suggestedName,
        string patternName,
        params string[] patterns
    )
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = suggestedName,
                FileTypeChoices = [new FilePickerFileType(patternName) { Patterns = patterns }],
            }
        );
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickDirectory(string title)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = title, AllowMultiple = false }
        );
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public Task ShowError(string title, string message) => ShowMessage(title, message);

    public Task ShowMessage(string title, string message) => Prompt(title, message, "OK", null);

    public Task<bool> Confirm(string title, string message, string confirm = "Yes", string cancel = "No") =>
        Prompt(title, message, confirm, cancel);

    private async Task<bool> Prompt(string title, string message, string confirm, string? cancel)
    {
        var action = new Button
        {
            Content = confirm,
            MinWidth = 90,
            Classes = { "primary" },
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var box = new Window
        {
            Title = title,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Spacing = 16,
                Children =
                {
                    new ScrollViewer
                    {
                        MaxHeight = 280,
                        Content = new TextBlock
                        {
                            Text = message,
                            TextWrapping = TextWrapping.Wrap,
                            LineHeight = 20,
                        },
                    },
                    buttons,
                },
            },
        };
        if (cancel != null)
        {
            var dismiss = new Button
            {
                Content = cancel,
                MinWidth = 90,
                IsCancel = true,
            };
            dismiss.Click += (_, _) => box.Close(false);
            buttons.Children.Add(dismiss);
        }
        else
            action.IsCancel = true;
        buttons.Children.Add(action);
        action.Click += (_, _) => box.Close(true);
        box.Opened += (_, _) => buttons.Children[0].Focus();
        WindowHeader.StyleDialog(box);
        return await box.ShowDialog<bool?>(owner) == true;
    }
}
