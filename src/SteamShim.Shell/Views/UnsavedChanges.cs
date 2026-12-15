using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Shell.Views;

public static class UnsavedChanges
{
    public static Task<UnsavedChoice> AskAsync(Window owner)
    {
        var dialog = new Window
        {
            Title = "Unsaved changes",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            CanResize = false,
        };
        Button Option(string label, UnsavedChoice choice)
        {
            var button = new Button
            {
                Content = label,
                MinWidth = 90,
                HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            if (choice == UnsavedChoice.Save)
            {
                button.Classes.Add("primary");
            }
            button.Click += (_, _) => dialog.Close(choice);
            return button;
        }
        var cancel = Option("Cancel", UnsavedChoice.Cancel);
        cancel.IsCancel = true;
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = "Save your changes before continuing?" },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children =
                    {
                        cancel,
                        Option("Discard", UnsavedChoice.Discard),
                        Option("Save", UnsavedChoice.Save),
                    },
                },
            },
        };
        // Closing the prompt via the title bar returns the default choice, Cancel.
        WindowHeader.StyleDialog(dialog);
        return dialog.ShowDialog<UnsavedChoice>(owner);
    }

    public static void Guard(Window owner, Func<bool> isDirty, Func<Task<bool>> canLeave, Action close)
    {
        bool prompting = false;
        bool approved = false;
        owner.Closing += (_, args) =>
        {
            if (approved || !isDirty())
            {
                return;
            }
            args.Cancel = true;
            if (prompting)
            {
                return;
            }
            prompting = true;
            // Return from the synchronous closing event before showing a modal window.
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    if (await canLeave())
                    {
                        approved = true;
                        close();
                    }
                }
                finally
                {
                    approved = false;
                    prompting = false;
                }
            });
        };
    }
}
