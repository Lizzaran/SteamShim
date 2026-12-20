using System.Diagnostics;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using SteamShim.Shell.Desktop;
using SteamShim.Updates;

namespace SteamShim.Updater;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var installation = new Installation(AppContext.BaseDirectory);
        if (args is ["--check"])
            return CheckAsync(installation).GetAwaiter().GetResult();

        string? error = null;
        if (args is not ["--ui-check"])
        {
            try
            {
                if (UpdateHandoff.Elevated)
                    throw new InvalidOperationException("Run the updater without administrator privileges.");
                if (args is ["--installation", var root, .. var rest])
                {
                    installation = new Installation(root);
                    args = rest;
                    if (!SameUpdater(installation))
                        throw new IOException("The installed updater has changed. Open it again.");
                }
                else if (!installation.IsDevelopment)
                {
                    StartWorkingCopy(installation, args);
                    return 0;
                }
            }
            catch (Exception e)
            {
                error = e.Message;
            }
        }
        return DesktopSession.Run(
            DesktopApplication
                .Configure(life => CreateWindow(life, installation, args, error))
                .UseWin32()
                .UseSkia()
                .UseHarfBuzz()
                .With(
                    new Win32PlatformOptions
                    {
                        RenderingMode = [Win32RenderingMode.Wgl, Win32RenderingMode.Software],
                    }
                ),
            args,
            DesktopBuildInfo.Version,
            DesktopBuildInfo.Id
        );
    }

    private static async Task<int> CheckAsync(Installation installation)
    {
        try
        {
            using var releases = new GitHubReleases();
            var latest = await releases.LatestAsync(default);
            return latest.Version > installation.InstalledVersion(Version.Parse(DesktopBuildInfo.Version))
                ? 1
                : 0;
        }
        catch
        {
            return 2;
        }
    }

    // Run the same verified executable outside the installation so it too can be replaced.
    private static void StartWorkingCopy(Installation installation, string[] args)
    {
        var cache = Path.Combine(SteamShimPaths.LocalRoot, "Updates");
        var copy = Path.Combine(cache, UpdatePackage.Updater);
        if (string.Equals(copy, installation.Updater, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Open SteamShim.Updater.exe in your installation folder.");
        var bytes = File.ReadAllBytes(Environment.ProcessPath!);
        if (!File.Exists(copy) || !File.ReadAllBytes(copy).AsSpan().SequenceEqual(bytes))
            AtomicFile.Write(copy, bytes);
        using var image = File.OpenRead(copy);
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(SHA256.HashData(bytes)))
            throw new IOException("Unable to verify the updater working copy.");
        var start = new ProcessStartInfo(copy)
        {
            WorkingDirectory = cache,
            UseShellExecute = false,
            ArgumentList = { "--installation", installation.Root },
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        Process.Start(start)?.Dispose();
    }

    internal static bool SameUpdater(Installation installation)
    {
        using var installed = File.OpenRead(installation.Updater);
        using var running = File.OpenRead(Environment.ProcessPath!);
        return SHA256.HashData(installed).AsSpan().SequenceEqual(SHA256.HashData(running));
    }

    private static Window CreateWindow(
        IClassicDesktopStyleApplicationLifetime life,
        Installation installation,
        string[] args,
        string? error
    )
    {
        var main = new MainWindow(installation, args, error);
        if (DesktopSession.IsCheck)
            DesktopSession.CheckWindow(life, main, main.VerifyWindowAsync);
        return main;
    }
}
