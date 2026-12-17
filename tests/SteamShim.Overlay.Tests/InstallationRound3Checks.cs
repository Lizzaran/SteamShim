using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using SteamShim.Overlay;

internal static partial class Program
{
    // R3-O-01: the native registry hook loads the real steamclient as a side
    // effect of the SteamClientDll* read. The witness must be sampled after
    // that read, so the cold-start case still selects the loaded installation
    // over the stale first registry view.
    private static void CheckColdStartWitnessOrdering()
    {
        const string old = @"C:\OldSteam";
        const string current = @"D:\CurrentSteam";
        const string oldClient = old + @"\steamclient64.dll";
        const string oldRenderer = old + @"\GameOverlayRenderer64.dll";
        const string currentClient = current + @"\steamclient64.dll";
        const string currentRenderer = current + @"\GameOverlayRenderer64.dll";

        var loads = new List<string>();
        bool Load(string path)
        {
            loads.Add(path);
            return true;
        }
        bool Exists(string path) =>
            path == oldClient || path == oldRenderer || path == currentClient || path == currentRenderer;

        // ActiveProcess points at the older installation. The registry reads
        // load the real client from the current one as a side effect.
        bool read = false;
        string? running = null;
        var result = OverlayInstallation.Inspect(
            Load,
            () =>
            {
                Expect(read, true);
                return running;
            },
            () =>
            {
                read = true;
                running = currentClient;
                return (true, oldClient, (string?)null);
            },
            view => view == RegistryView.Registry32 ? old : current,
            Exists
        );
        Expect(result, OverlayResult.Ok);
        Expect(loads.Single(), currentRenderer);

        // The same ordering for the redirected ( host-less ) cold start: both
        // readable client values resolve to the shim, so the InstallPath views
        // are the only registry source.
        loads.Clear();
        read = false;
        running = null;
        var redirected = OverlayInstallation.Inspect(
            Load,
            () =>
            {
                Expect(read, true);
                return running;
            },
            () =>
            {
                read = true;
                running = currentClient;
                return (true, @"C:\Injected\SteamShim.dll", (string?)null);
            },
            view => view == RegistryView.Registry32 ? old : current,
            Exists
        );
        Expect(redirected, OverlayResult.Ok);
        Expect(loads.Single(), currentRenderer);

        // Without an ActiveProcess key a loaded client validated by InstallPath
        // still counts; without any witness the result stays SteamNotRunning.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => currentClient,
                () => (false, (string?)null, (string?)null),
                _ => current,
                Exists
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), currentRenderer);
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => null,
                () => (false, (string?)null, (string?)null),
                _ => current,
                Exists
            ),
            OverlayResult.SteamNotRunning
        );
    }

    // R3-O-01: a module with the right base name is not a witness unless its
    // directory matches a validated registry resolution.
    private static void CheckForeignRunningClientWitness()
    {
        const string old = @"C:\OldSteam";
        const string foreign = @"C:\Game\ForeignSteam";
        const string oldClient = old + @"\steamclient64.dll";
        const string oldRenderer = old + @"\GameOverlayRenderer64.dll";
        const string foreignClient = foreign + @"\steamclient64.dll";

        var loads = new List<string>();
        bool Load(string path)
        {
            loads.Add(path);
            return true;
        }
        // The foreign module has a client file but no renderer. Its
        // RendererMissing must not suppress the valid installation.
        bool Exists(string path) => path == foreignClient || path == oldClient || path == oldRenderer;

        var result = OverlayInstallation.Inspect(
            Load,
            () => foreignClient,
            () => (true, oldClient, (string?)null),
            _ => old,
            Exists
        );
        Expect(result, OverlayResult.Ok);
        Expect(loads.Single(), oldRenderer);

        // Even a foreign module with its own renderer must not be selected.
        const string foreignRenderer = foreign + @"\GameOverlayRenderer64.dll";
        loads.Clear();
        bool ForeignWithRenderer(string path) =>
            path == foreignClient || path == foreignRenderer || path == oldClient || path == oldRenderer;
        var trusted = OverlayInstallation.Inspect(
            Load,
            () => foreignClient,
            () => (true, oldClient, (string?)null),
            _ => old,
            ForeignWithRenderer
        );
        Expect(trusted, OverlayResult.Ok);
        Expect(loads.Single(), oldRenderer);

        // The registered inspection path has the same trust rule.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectRegistered(oldClient, null, _ => old, Exists, Load, foreignClient),
            OverlayResult.Ok
        );
        Expect(loads.Single(), oldRenderer);
    }

    // R3-O-02: a renderer load exception in the first registry view must not
    // abort the two-view fallback.
    private static void CheckRendererLoadFailureFallback()
    {
        const string old = @"C:\OldSteam";
        const string current = @"C:\NewSteam";
        static string Client(string directory) => directory + @"\steamclient64.dll";
        static string Renderer(string directory) => directory + @"\GameOverlayRenderer64.dll";
        static bool Exists(string path) =>
            path == Client(old)
            || path == Renderer(old)
            || path == Client(current)
            || path == Renderer(current);

        var loads = new List<string>();
        bool Load(string path)
        {
            loads.Add(path);
            if (path == Renderer(old))
            {
                throw new Win32Exception(193);
            }
            return path == Renderer(current);
        }
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : current,
                Exists,
                Load
            ),
            OverlayResult.Ok
        );
        Expect(loads.Count, 2);
        Expect(loads[0], Renderer(old));
        Expect(loads[1], Renderer(current));

        // Through the registered path the first active source fails and the
        // second active source completes the installation.
        loads.Clear();
        bool RegisteredLoad(string path)
        {
            loads.Add(path);
            if (path == Renderer(old))
            {
                throw new Win32Exception(193);
            }
            return path == Renderer(current);
        }
        Expect(
            OverlayInstallation.InspectRegistered(
                Client(old),
                Client(current),
                view => view == RegistryView.Registry32 ? old : current,
                Exists,
                RegisteredLoad
            ),
            OverlayResult.Ok
        );
        Expect(loads.Count, 2);
        Expect(loads[1], Renderer(current));

        // Only when no view succeeds may the load error surface.
        loads.Clear();
        bool AlwaysThrow(string path)
        {
            loads.Add(path);
            throw new Win32Exception(126);
        }
        try
        {
            _ = OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : current,
                Exists,
                AlwaysThrow
            );
            throw new InvalidOperationException("Expected the renderer load error to surface.");
        }
        catch (Win32Exception failure)
        {
            Expect(failure.NativeErrorCode, 126);
        }
        Expect(loads.Count, 2);
    }

    // R3-O-03: idle status polls must not create a Toolhelp snapshot on every
    // call. This asserts the cached path deterministically ( no wall-clock
    // window race ) and keeps a generous wall-clock budget as a second net.
    private static void CheckIdleDiscoveryCache()
    {
        var module = SteamApiLocator.FindSteamApiModule();
        if (module != 0)
        {
            SteamApiLocator.ReleaseModule(module);
            return;
        }

        var previousWindow = SteamApiLocator.SnapshotRefreshMilliseconds;
        SteamApiLocator.SnapshotRefreshMilliseconds = 60000;
        try
        {
            SteamApiLocator.ResetDiscoveryCache();
            SteamApiLocator.ResetSnapshotCount();
            _ = CallExportIsEnabled();
            var scans = SteamApiLocator.SnapshotCount;
            Expect(scans, 1);
            for (int i = 0; i < 4096; i++)
            {
                _ = CallExportIsEnabled();
            }
            Expect(SteamApiLocator.SnapshotCount, scans);

            SteamApiLocator.ResetDiscoveryCache();
            _ = CallExportIsEnabled();
            Expect(SteamApiLocator.SnapshotCount, scans + 1);

            // The old uncached path spent about 0.95 ms per poll here.
            var before = Stopwatch.GetTimestamp();
            for (int i = 0; i < 20000; i++)
            {
                _ = CallExportIsEnabled();
            }
            Expect(Stopwatch.GetElapsedTime(before) < TimeSpan.FromSeconds(5), true);
        }
        finally
        {
            SteamApiLocator.SnapshotRefreshMilliseconds = previousWindow;
            SteamApiLocator.ResetDiscoveryCache();
        }
    }
}
