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
            ShowValues();
    }

    private void ShowValues()
    {
        updating = true;
        try
        {
            displayed = card?.Quick;
            Fields.IsVisible = displayed != null;
            Unavailable.IsVisible = displayed == null;
            if (displayed == null)
            {
                Unavailable.Text = card?.HasWarning == true ? "Settings unavailable." : "Loading settings…";
                return;
            }
            var choice = new Choice(displayed.Language);
            Languages.ItemsSource = options.Contains(choice) ? options : [.. options, choice];
            Languages.SelectedItem = choice;
            Overlay.IsChecked = displayed.Overlay;
            Arguments.Text = displayed.Arguments;
        }
        finally
        {
            updating = false;
        }
    }

    internal bool HasPendingArguments =>
        !updating && displayed != null && Arguments.Text != displayed.Arguments;

    internal async Task<bool> CommitAsync()
    {
        if (updating || displayed == null || card == null || Languages.SelectedItem is not Choice choice)
            return true;
        var args = HasPendingArguments ? Arguments.Text?.Trim() ?? "" : displayed.Arguments;
        var next = new QuickValues(choice.Code, Overlay.IsChecked == true, args);
        var before = displayed;
        if (next == before)
        {
            Arguments.Text = before.Arguments;
            return true;
        }
        if (TopLevel.GetTopLevel(this)?.DataContext is not LauncherViewModel model || model.IsLoading)
            return false;
        // Disabling the controls during a save also raises LostFocus.
        displayed = next;
        var saved = await model.SaveQuickAsync(card, before, next);
        if (!saved)
            ShowValues();
        return saved;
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
            Arguments.Text = displayed?.Arguments;
        }
    }
}
