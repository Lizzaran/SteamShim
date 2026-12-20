using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SteamShim.Shell.Desktop;
using SteamShim.Shell.Views;
using SteamShim.Updates;

namespace SteamShim.Launcher.Views;

public partial class MainWindow
{
    private static readonly Version Installed = Version.Parse(DesktopBuildInfo.Version);
    private readonly Installation installation = new(AppContext.BaseDirectory);
    private readonly CancellationTokenSource updateStop = new();
    private UpdatePreferences preferences = new();
    private bool checking;
    private static string PreferencesPath => Path.Combine(SteamShimPaths.LocalRoot, "updates.json");

    internal void EnableUpdates(Task initialLoad)
    {
        try
        {
            preferences = UpdatePreferences.Load(PreferencesPath);
        }
        catch (Exception e)
        {
            DesktopInfo.Record("update-settings", e);
        }

        var review = new MenuItem { Header = "Review update" };
        var check = new MenuItem { Header = "Check for updates" };
        var open = new MenuItem { Header = "Open updater" };
        var automatic = new MenuItem
        {
            Header = "Check for updates on startup",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = preferences.CheckOnStartup,
        };
        var menu = new MenuFlyout();
        menu.Items.Add(review);
        menu.Items.Add(check);
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(automatic);
        UpdatesButton.Flyout = menu;
        menu.Opening += (_, _) =>
        {
            check.IsEnabled = open.IsEnabled = !checking;
            review.IsVisible = !checking && UpdatesButton.Classes.Contains("primary");
        };
        review.Click += async (_, _) =>
        {
            if (Version.TryParse(preferences.Available, out var latest) && latest > Installed)
                await ReviewAsync(latest);
        };
        check.Click += async (_, _) => await CheckAsync(manual: true);
        open.Click += async (_, _) => await StartUpdaterAsync(null);
        automatic.Click += (_, _) =>
        {
            preferences = preferences with { CheckOnStartup = automatic.IsChecked };
            SavePreferences();
        };
        Closed += (_, _) => updateStop.Cancel();
        Opened += async (_, _) =>
        {
            try
            {
                await initialLoad;
                if (
                    updateStop.IsCancellationRequested
                    || installation.IsDevelopment
                    || !File.Exists(installation.Updater)
                    || !preferences.CheckOnStartup
                )
                    return;
                if (
                    Version.TryParse(preferences.Available, out var cached)
                    && preferences.ShouldPrompt(Installed, cached, false)
                )
                    Indicate(cached);
                if (preferences.Due(DateTimeOffset.UtcNow))
                    await CheckAsync(manual: false);
            }
            catch (Exception e)
            {
                DesktopInfo.Record("update-startup", e);
            }
        };
    }

    private void SavePreferences()
    {
        try
        {
            preferences.Save(PreferencesPath);
        }
        catch (Exception e)
        {
            DesktopInfo.Record("update-settings-save", e);
            DesktopWindow.Notify(this, "Couldn't save the update preference.");
        }
    }

    private void Indicate(Version? newer)
    {
        UpdateLabel.Text = newer == null ? "Updates" : "Update available";
        ToolTip.SetTip(
            UpdatesButton,
            newer == null ? "Updates and startup preferences" : $"Review SteamShim {newer}"
        );
        UpdatesButton.Classes.Set("flat", newer == null);
        UpdatesButton.Classes.Set("primary", newer != null);
    }

    private async Task CheckAsync(bool manual)
    {
        if (checking)
            return;
        checking = true;
        var stop = updateStop.Token;
        try
        {
            if (manual)
                UpdateLabel.Text = "Checking…";
            using var releases = new GitHubReleases();
            var latest = await releases.LatestAsync(stop);
            if (stop.IsCancellationRequested || (!manual && !preferences.CheckOnStartup))
                return;
            var newer = latest.Version > Installed;
            preferences = preferences with
            {
                LastCheck = DateTimeOffset.UtcNow,
                Available = newer ? latest.Version.ToString() : null,
                HasManifest = newer && latest.HasManifest,
            };
            SavePreferences();
            Indicate(preferences.ShouldPrompt(Installed, latest.Version, false) ? latest.Version : null);
            if (!newer && manual)
                await new EditorDialogs(this).ShowMessage(
                    "SteamShim is up to date",
                    $"Installed version {Installed}"
                );
            if (
                !preferences.ShouldPrompt(Installed, latest.Version, manual)
                || !IsEnabled
                || !IsVisible
                || OwnedWindows.Count != 0
            )
                return;
            await ReviewAsync(latest.Version);
        }
        catch (Exception e)
        {
            Indicate(
                Version.TryParse(preferences.Available, out var prior)
                && preferences.ShouldPrompt(Installed, prior, false)
                    ? prior
                    : null
            );
            if (manual && !stop.IsCancellationRequested)
                await new EditorDialogs(this).ShowMessage("Could not check for updates", e.Message);
            else
                DesktopInfo.Record("update-check", e);
        }
        finally
        {
            checking = false;
        }
    }

    private async Task ReviewAsync(Version version)
    {
        var canInstall =
            preferences.HasManifest
            && UpdatePackage.PublicKey != null
            && !installation.IsDevelopment
            && File.Exists(installation.Updater);
        var choice = await AskUpdateAsync(this, version, canInstall);
        if (choice == UpdateChoice.Skip)
        {
            preferences = preferences with { Skipped = version.ToString() };
            SavePreferences();
            Indicate(null);
        }
        else if (choice == UpdateChoice.Update)
            await StartUpdaterAsync(version);
        else
            Indicate(version);
    }

    private async Task StartUpdaterAsync(Version? approval)
    {
        checking = true;
        try
        {
            if (
                await UpdateHandoff.StartAsync(installation, approval, updateStop.Token)
                && IsVisible
                && IsEnabled
                && OwnedWindows.Count == 0
            )
                Close(); // Run the same draft and library-write guards as a normal close.
        }
        catch (Exception e)
        {
            await DesktopInfo.ReportAsync(
                new EditorDialogs(this),
                "updater-start",
                "Could not open updater",
                e,
                updateStop.Token
            );
        }
        finally
        {
            checking = false;
        }
    }

    internal enum UpdateChoice
    {
        Later,
        Skip,
        Update,
    }

    internal static Task<UpdateChoice> AskUpdateAsync(Window owner, Version latest, bool canInstall)
    {
        var dialog = new Window
        {
            Title = "Update available",
            Width = 480,
            Icon = owner.Icon,
        };
        Button Option(string text, UpdateChoice choice)
        {
            var button = new Button { Content = text };
            button.Click += (_, _) => dialog.Close(choice);
            return button;
        }
        var update = Option("Update", UpdateChoice.Update);
        update.Classes.Add("primary");
        update.IsVisible = canInstall;
        var later = Option("Later", UpdateChoice.Later);
        later.IsCancel = true;
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = $"SteamShim {latest} is available", Classes = { "heading" } },
                new TextBlock
                {
                    Text = canInstall
                        ? $"You have version {Installed}. Download the update now? The launcher will close when the update is ready."
                        : $"You have version {Installed}. This update requires manual installation. See the release on GitHub for details.",
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 21,
                },
                new HyperlinkButton
                {
                    Content = canInstall ? "View release notes" : "View on GitHub",
                    Classes = { "external" },
                    NavigateUri = Release.Page(latest),
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 9,
                    Children = { Option("Skip this version", UpdateChoice.Skip), later, update },
                },
            },
        };
        dialog.Opened += (_, _) => later.Focus();
        WindowHeader.StyleDialog(dialog, 250, 380);
        return dialog.ShowDialog<UpdateChoice>(owner);
    }
}
