using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.ViewModels;

namespace SteamShim.Launcher.Views;

public partial class QuickSettings : UserControl
{
    private GameCardViewModel? card;
    private QuickValues? displayed;
    private bool updating;
    private bool saving;

    private sealed record Draft(string Original, string Text);

    private readonly Dictionary<(long Id, string Folder), Draft> drafts = [];

    private sealed record Choice(string Code)
    {
        public override string ToString() =>
            Code switch
            {
                "" => "Default",
                "latam" => "Spanish (Latin America)",
                "brazilian" => "Portuguese (Brazil)",
                "koreana" => "Korean",
                "schinese" => "Simplified Chinese",
                "tchinese" => "Traditional Chinese",
                _ => char.ToUpperInvariant(Code[0]) + Code[1..],
            };
    }

    private static readonly Choice[] options = ProfileEditorViewModel
        .Languages.Select(code => new Choice(code))
        .ToArray();

    public QuickSettings()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            RememberDraft();
            if (card != null)
                card.PropertyChanged -= DetailsChanged;
            card = DataContext as GameCardViewModel;
            if (card != null)
                card.PropertyChanged += DetailsChanged;
            ShowValues();
        };
    }

    private void DetailsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (
            e.PropertyName == nameof(GameCardViewModel.Quick)
            || e.PropertyName == nameof(GameCardViewModel.Warning) && displayed == null
        )
        {
            RememberDraft();
            ShowValues();
        }
    }

    // Reloading can briefly clear the selection or leave a standalone card waiting for its INI.
    private void RememberDraft()
    {
        if (updating || card == null || displayed == null)
            return;
        var key = (card.Record.Id, card.Record.Folder);
        if (HasPendingArguments)
            drafts[key] = new(
                drafts.GetValueOrDefault(key)?.Original ?? displayed.Arguments,
                Arguments.Text ?? ""
            );
        else
            drafts.Remove(key);
    }

    private void ShowValues()
    {
        updating = true;
        try
        {
            displayed = card?.Quick;
            Fields.IsVisible = displayed != null;
            Unavailable.IsVisible = displayed == null;
            ArgumentsConflict.IsVisible = false;
            if (displayed == null || card == null)
            {
                Unavailable.Text = card?.HasWarning == true ? "Settings unavailable." : "Loading settings…";
                return;
            }
            var choice = new Choice(displayed.Language);
            Languages.ItemsSource = options.Contains(choice) ? options : [.. options, choice];
            Languages.SelectedItem = choice;
            Overlay.IsChecked = displayed.Overlay;
            var key = (card.Record.Id, card.Record.Folder);
            if (drafts.TryGetValue(key, out var draft) && draft.Text != displayed.Arguments)
            {
                Arguments.Text = draft.Text;
                ArgumentsConflict.IsVisible = draft.Original != displayed.Arguments;
            }
            else
            {
                drafts.Remove(key);
                Arguments.Text = displayed.Arguments;
            }
        }
        finally
        {
            updating = false;
        }
    }

    internal bool HasPendingArguments =>
        !updating && displayed != null && Arguments.Text != displayed.Arguments;

    internal bool HasDrafts =>
        HasPendingArguments
        || drafts.Keys.Any(key =>
            card == null || displayed == null || key != (card.Record.Id, card.Record.Folder)
        );

    internal async Task<bool> CommitAsync()
    {
        if (updating || displayed == null || card == null || Languages.SelectedItem is not Choice choice)
            return true;
        if (saving)
            return false;
        RememberDraft();
        var key = (card.Record.Id, card.Record.Folder);
        if (drafts.TryGetValue(key, out var draft) && draft.Original != displayed.Arguments)
        {
            ShowValues();
            return false;
        }
        var args = HasPendingArguments ? Arguments.Text?.Trim() ?? "" : displayed.Arguments;
        var next = new QuickValues(choice.Code, Overlay.IsChecked == true, args);
        var before = displayed;
        if (next == before)
        {
            DiscardDraft();
            return true;
        }
        if (TopLevel.GetTopLevel(this)?.DataContext is not LauncherViewModel model || model.IsLoading)
            return false;
        // Disabling the controls during a save also raises LostFocus.
        saving = true;
        try
        {
            Arguments.Text = args;
            var saved = await model.SaveQuickAsync(card, before, next);
            if (!saved)
                ShowValues();
            else if (drafts.GetValueOrDefault(key)?.Text == args)
                // Standalone profiles can still be loading when the save completes.
                drafts.Remove(key);
            return saved;
        }
        finally
        {
            saving = false;
        }
    }

    private void DiscardDraft()
    {
        if (card != null)
            drafts.Remove((card.Record.Id, card.Record.Folder));
        ArgumentsConflict.IsVisible = false;
        Arguments.Text = displayed?.Arguments;
    }

    private async void LanguageChanged(object? sender, SelectionChangedEventArgs e) => await CommitAsync();

    private async void OverlayClicked(object? sender, RoutedEventArgs e) => await CommitAsync();

    private async void ArgumentsLostFocus(object? sender, FocusChangedEventArgs e)
    {
        if (HasPendingArguments)
            await CommitAsync();
    }

    private async void ArgumentsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DiscardDraft();
        }
    }
}
