using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Threading;
using SteamShim.Shell.Desktop;
using SteamShim.Updates;

namespace SteamShim.Updater;

public partial class MainWindow : Window
{
    private readonly Installation installation;
    private readonly CancellationTokenSource stop = new();
    private Version installed = Version.Parse(DesktopBuildInfo.Version);
    private Release? release;
    private UpdatePackage? downloaded;
    private bool writing;
    private bool recovering;

    public MainWindow()
        : this(new Installation(AppContext.BaseDirectory), [], null) { }

    internal MainWindow(Installation installation, string[] args, string? error)
    {
        this.installation = installation;
        InitializeComponent();
        _ = new DesktopWindow(this, "updater");
        Location.Text = installation.Root;
        ToolTip.SetTip(Location, Location.Text);
        OpenFolder.Click += async (_, _) =>
            await DesktopWindow.PathAction(this, installation.Root, copy: false);
        Installed.Text = installed.ToString();
        Restart.IsChecked = !args.Contains("--repair") || args.Contains("--restart");
        Dismiss.Click += (_, _) => Close();
        Refresh.Click += async (_, _) => await CheckAsync(null);
        ActionButton.Click += async (_, _) =>
        {
            if (recovering)
                await RecoverAsync();
            else
                await ApplyAsync(null);
        };
        Closing += (_, e) => e.Cancel = writing;
        Closed += (_, _) => stop.Cancel();
        if (DesktopSession.IsCheck)
            return;
        Opened += async (_, _) =>
        {
            if (error != null)
            {
                ShowState("Unable to start updates", error, "ProfileWarningIcon");
                Ready(false);
                Refresh.IsEnabled = false;
                return;
            }
            await CheckAsync(args is ["--launcher", var id] ? id : null);
        };
    }

    private void ShowState(string title, string message, string icon)
    {
        Heading.Text = title;
        SetStatus(message);
        Grid.SetRowSpan(Overview, Details.IsVisible ? 1 : 2);
        var (background, foreground) = icon switch
        {
            "SuccessIcon" => ("#163931", "#72E9BB"),
            "ProfileWarningIcon" => ("#3B3027", "#FFD18D"),
            _ => ("#302B4C", "#BAB3FF"),
        };
        StateTile.Background = Brush.Parse(background);
        StateIcon.Foreground = Brush.Parse(foreground);
        StateIcon.Data = (Geometry)this.FindResource(icon)!;
    }

    private void SetStatus(string text)
    {
        Status.Text = text;
        ToolTip.SetTip(Status, text);
    }

    private void Busy(string title, string message)
    {
        ShowState(title, message, "RefreshIcon");
        Progress.IsVisible = true;
        Progress.IsIndeterminate = true;
        Refresh.IsEnabled = ActionButton.IsEnabled = false;
        Restart.IsVisible = release != null && !recovering;
        ActionButton.IsVisible = false;
        Dismiss.Content = "Cancel";
    }

    private void Ready(bool canApply)
    {
        writing = false;
        Dismiss.IsEnabled = true;
        Dismiss.Content = "Close";
        Progress.IsVisible = false;
        Refresh.IsEnabled = true;
        Restart.IsVisible = canApply && !recovering;
        ActionButton.IsVisible = ActionButton.IsEnabled = canApply;
    }

    private async Task CheckAsync(string? id)
    {
        downloaded = null;
        release = null;
        Details.IsVisible = false;
        Busy("Checking for updates…", "Contacting GitHub Releases…");
        try
        {
            using var handoff = id == null ? null : await UpdateHandoff.ConnectAsync(id, stop.Token);
            recovering = installation.Interrupted;
            if (recovering)
            {
                ShowState(
                    "An update was interrupted",
                    "Restore the previous files before checking for another update.",
                    "ProfileWarningIcon"
                );
                ActionButton.Content = "Restore files";
                Ready(true);
                return;
            }
            installed = installation.InstalledVersion(Version.Parse(DesktopBuildInfo.Version));
            Installed.Text = installed.ToString();
            using var github = new GitHubReleases();
            var latest = await github.LatestAsync(stop.Token);
            if (stop.IsCancellationRequested)
                return;
            ShowRelease(latest);
            var reason =
                installation.IsDevelopment ? "Updates are disabled in development folders."
                : latest.Version < installed ? "Your installation is newer than the latest stable release."
                : !latest.HasManifest
                    ? "This release has no signed package. Update and repair are unavailable."
                : UpdatePackage.PublicKey == null
                    ? "This build can check releases only. It has no verification key."
                : null;
            if (reason != null)
                SetStatus(reason);
            Ready(reason == null);
            if (
                reason == null
                && handoff != null
                && handoff.Approved == latest.Version
                && latest.Version > installed
            )
                await ApplyAsync(handoff);
        }
        catch (Exception e)
        {
            Failed("Could not check for updates", e);
        }
    }

    private void ShowRelease(Release latest)
    {
        release = latest;
        var newer = latest.Version > installed;
        Details.IsVisible = true;
        ReleaseLink.NavigateUri = Release.Page(latest.Version);
        NotesScroll.Offset = default;
        ReleaseNotes.Display(Notes, latest.Notes);
        Latest.Text = latest.Version.ToString();
        SizeLabel.Text = $"{latest.Size / 1048576d:N1} MiB";
        ActionButton.Content = newer ? "Update now" : "Verify & repair";
        ShowState(
            newer ? "A new version is available" : "SteamShim is up to date",
            newer
                ? "Update all components and keep your profiles and settings."
                : "Verify & repair downloads this version to restore missing or changed files.",
            newer ? "DownloadIcon" : "SuccessIcon"
        );
        Latest.Foreground = StateIcon.Foreground;
    }

    private void Failed(string title, Exception error, bool retryDownload = false)
    {
        if (stop.IsCancellationRequested)
            return;
        DesktopInfo.Record("updater", error);
        ShowState(
            title,
            error switch
            {
                TimeoutException => "Close the launcher, then retry the installation.",
                OperationCanceledException => "The request timed out. Check your connection and try again.",
                HttpRequestException => "Could not reach GitHub. Check your connection and try again.",
                _ => error.Message,
            },
            "ProfileWarningIcon"
        );
        recovering = installation.Interrupted;
        if (recovering)
            ActionButton.Content = "Restore files";
        else if (retryDownload)
            ActionButton.Content = "Retry download";
        Ready(recovering || downloaded != null || retryDownload);
    }

    private void BeginWriting(string title)
    {
        Busy(title, "Please wait while SteamShim verifies the installed files.");
        writing = true;
        Dismiss.IsEnabled = false;
    }

    private async Task RecoverAsync()
    {
        try
        {
            BeginWriting("Restoring files…");
            await Task.Run(installation.Recover);
            Ready(false);
            recovering = false;
            ShowState(
                "Previous installation restored",
                "Reopen the updater to check for updates.",
                "SuccessIcon"
            );
            Refresh.IsEnabled = false;
        }
        catch (Exception e)
        {
            Failed("Recovery stopped", e);
        }
    }

    private async Task ApplyAsync(UpdateHandoff? handoff)
    {
        if (release is not { } latest)
            return;
        try
        {
            if (downloaded == null)
            {
                Busy("Downloading and verifying…", "Checking the release signature…");
                Progress.Value = 0;
                var progress = new Progress<double>(value =>
                {
                    if (downloaded != null || !Progress.IsVisible)
                        return;
                    Progress.IsIndeterminate = false;
                    Progress.Value = value;
                    SetStatus(
                        value == 100
                            ? "Verifying the downloaded files…"
                            : $"Downloading {latest.Asset}.zip   ·   {value}%"
                    );
                });
                using var github = new GitHubReleases();
                downloaded = await github.DownloadAsync(latest, progress, stop.Token);
            }
            stop.Token.ThrowIfCancellationRequested();
            ActionButton.Content = "Retry installation";
            if (handoff != null)
            {
                Busy(
                    "Waiting for the launcher…",
                    "Finish any unsaved edits and close the launcher to continue."
                );
                await handoff.RequestCloseAsync(stop.Token);
            }
            stop.Token.ThrowIfCancellationRequested();
            BeginWriting("Installing SteamShim…");
            var count = await Task.Run(() =>
            {
                if (!Program.SameUpdater(installation))
                    throw new IOException("The installed updater changed. Reopen it before installing.");
                return installation.Install(downloaded, installed);
            });
            Installed.Text = latest.Version.ToString();
            Ready(false);
            Refresh.IsEnabled = false;
            ShowState(
                count == 0 ? "All files verified" : "Installation complete",
                count == 0
                    ? "No repairs were needed."
                    : $"Updated {count} {(count == 1 ? "file" : "files")}. Your settings were preserved.",
                "SuccessIcon"
            );
            Latest.Foreground = StateIcon.Foreground;
            downloaded = null;
            if (Restart.IsChecked == true)
            {
                try
                {
                    Process
                        .Start(
                            new ProcessStartInfo(installation.Launcher)
                            {
                                UseShellExecute = false,
                                WorkingDirectory = installation.Root,
                            }
                        )
                        ?.Dispose();
                    Close();
                }
                catch (Exception e)
                {
                    SetStatus($"Open SteamShim.Launcher.exe manually. {e.Message}");
                }
            }
        }
        catch (Exception e)
        {
            Failed(
                "Update stopped",
                e,
                retryDownload: downloaded == null && e is HttpRequestException or OperationCanceledException
            );
        }
    }

    internal async Task<bool> VerifyWindowAsync()
    {
        ShowRelease(
            new(new Version(99, 0, 0), "### Highlights\n- **New** release for `Windows`.", 1048576, true)
        );
        Ready(true);
        await Dispatcher.UIThread.InvokeAsync(UpdateLayout, DispatcherPriority.Background);
        var ok =
            (string?)ActionButton.Content == "Update now"
            && ActionButton.IsEffectivelyVisible
            && Restart.IsEffectivelyVisible
            && StateIcon.Data != null
            && Notes.Inlines?.OfType<Run>().Any(r => r.Text == "New" && r.FontWeight == FontWeight.SemiBold)
                == true
            && Notes.Inlines.OfType<Run>().Any(r => r.Text == "Windows")
            && NotesScroll.Bounds.Height > 0
            && await DesktopSession.CheckLayoutAsync(this, new Size(580, 540), new Size(920, 840));
        ShowRelease(new(installed, "Test repair", 1048576, true));
        ok &=
            (string?)ActionButton.Content == "Verify & repair"
            && !Progress.IsVisible
            && Notes.Inlines is [Run { Text: "Test repair" }];
        Ready(false);
        ok &= !ActionButton.IsVisible && !Restart.IsVisible && Refresh.IsEnabled;
        Busy("Verifying…", "Please wait");
        ok &= Progress.IsVisible && !ActionButton.IsVisible && !Refresh.IsEnabled;
        Failed("Check stopped", new HttpRequestException(), retryDownload: true);
        return ok && ActionButton.Content as string == "Retry download" && !Progress.IsVisible;
    }
}
