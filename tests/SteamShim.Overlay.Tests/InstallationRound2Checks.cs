using Microsoft.Win32;
using SteamShim.Overlay;

internal static partial class Program
{
    // R2-O-04: redirect detection must resolve canonical names and use the
    // loaded shim identity instead of trusting the bare "SteamShim.dll" text.
    private static void CheckShimRedirectDetection()
    {
        const string shortShim = @"C:\PROGRA~1\Steam\STEAMSH~1.DLL";
        const string longShim = @"C:\Program Files\Steam\SteamShim.dll";
        const string renamedShim = @"C:\Injected\renamed-host.dll";
        static string? Identity(string path) => path;

        Expect(OverlayInstallation.IsShimRedirect(null), false);
        Expect(OverlayInstallation.IsShimRedirect("  "), false);
        Expect(OverlayInstallation.IsShimRedirect("steamclient64.dll"), false);
        Expect(OverlayInstallation.IsShimRedirect(@"C:\Games\Steam\SteamShim.dll"), true);
        Expect(OverlayInstallation.IsShimRedirect(@"C:\Games\Steam\SteamShim.DLL"), true);
        Expect(OverlayInstallation.IsShimRedirect(@"C:\Games\Steam\steamclient64.dll"), false);
        Expect(OverlayInstallation.IsShimRedirect(@"C:\Games\Steam\steam_api64.dll"), false);

        // An 8.3 name is only recognized after it resolves to the long name.
        Expect(
            OverlayInstallation.IsShimRedirect(shortShim, path => path == shortShim ? longShim : path),
            true
        );
        Expect(OverlayInstallation.IsShimRedirect(shortShim, Identity), false);
        Expect(
            OverlayInstallation.IsShimRedirect(
                @"C:\PROGRA~1\Steam\STEAMCL~1.DLL",
                path =>
                    path == @"C:\PROGRA~1\Steam\STEAMCL~1.DLL"
                        ? @"C:\Program Files\Steam\steamclient64.dll"
                        : path,
                _ => false
            ),
            false
        );

        // A renamed shim is recognized through the loaded module's export,
        // not through its file name.
        Expect(OverlayInstallation.IsShimRedirect(renamedShim, Identity, path => path == renamedShim), true);
        Expect(OverlayInstallation.IsShimRedirect(renamedShim, Identity, _ => false), false);

        // Invalid paths never reach the loaded-module probe.
        Expect(
            OverlayInstallation.IsShimRedirect(@"\\?\C:\Steam\SteamShim.dll", Identity, _ =>
                throw new InvalidOperationException("unexpected probe")
            ),
            false
        );
    }

    // R2-O-04: both registry views are candidates. A stale view must not hide
    // a complete installation, while an actually loaded client is authoritative.
    private static void CheckInstallDirectoryCandidates()
    {
        const string old = @"C:\OldSteam";
        const string current = @"C:\NewSteam";
        static string Client(string directory) => directory + @"\steamclient64.dll";
        static string Renderer(string directory) => directory + @"\GameOverlayRenderer64.dll";

        // The first view has the client but no renderer; the second is complete.
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : current,
                path => path == Client(old) || path == Client(current) || path == Renderer(current)
            ),
            OverlayResult.Ok
        );

        var loads = new List<string>();
        bool Load(string path)
        {
            loads.Add(path);
            return true;
        }
        bool Exists(string path) =>
            path == Client(old)
            || path == Renderer(old)
            || path == Client(current)
            || path == Renderer(current);

        // With both views complete and no running client, the registry order
        // remains the tie-breaker.
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : current,
                Exists,
                Load
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));

        // A client module loaded from the second view wins over that order.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : current,
                Exists,
                Load,
                Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // A loaded client with a missing renderer must not be mixed with an
        // older, complete installation.
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : current,
                path => path == Client(current) || path == Client(old) || path == Renderer(old),
                null,
                Client(current)
            ),
            OverlayResult.RendererMissing
        );
    }

    // R2-O-04: 8.3 and short root paths resolve to the same canonical client
    // and renderer before any file probe or renderer load.
    private static void CheckInstallationShortPaths()
    {
        const string shortRoot = @"C:\PROGRA~1\Steam";
        const string longRoot = @"C:\Program Files\Steam";
        const string shortClient = shortRoot + @"\STEAMCL~1.DLL";
        const string longClient = longRoot + @"\steamclient64.dll";
        const string shortClientLong = shortRoot + @"\steamclient64.dll";
        const string longRenderer = longRoot + @"\GameOverlayRenderer64.dll";
        const string shortRenderer = shortRoot + @"\GameOverlayRenderer64.dll";

        string? Long(string path) =>
            path switch
            {
                shortClient => longClient,
                shortClientLong => longClient,
                _ => path,
            };

        bool Exists(string path) =>
            path == longClient || path == longRenderer || path == shortClientLong || path == shortRenderer;

        Expect(
            OverlayInstallation.InspectInstallation(shortClient, longRoot, Exists, null, Long),
            OverlayResult.Ok
        );
        Expect(
            OverlayInstallation.InspectInstallation(longClient, shortRoot, Exists, null, Long),
            OverlayResult.Ok
        );

        // A short name that resolves to a different client file is invalid and
        // must not trigger a file probe.
        static bool Unexpected(string path) => throw new InvalidOperationException(path);
        Expect(
            OverlayInstallation.InspectInstallation(
                shortRoot + @"\OTHER~1.DLL",
                longRoot + @"\Other",
                Unexpected,
                null,
                path => path == shortRoot + @"\OTHER~1.DLL" ? longRoot + @"\steamclient.dll" : path
            ),
            OverlayResult.ClientPathInvalid
        );
    }

    // R2-O-04 / R3-O-01: the loaded client is the witness for the active
    // installation, but only when its directory matches a registry resolution.
    private static void CheckRegisteredRunningClient()
    {
        const string old = @"C:\OldSteam";
        const string current = @"D:\CurrentSteam";
        const string runningClient = current + @"\steamclient64.dll";
        const string runningRenderer = current + @"\GameOverlayRenderer64.dll";
        const string oldClient = old + @"\steamclient64.dll";
        const string oldRenderer = old + @"\GameOverlayRenderer64.dll";

        var loads = new List<string>();
        bool Load(string path)
        {
            loads.Add(path);
            return true;
        }
        bool Both(string path) =>
            path == runningClient || path == runningRenderer || path == oldClient || path == oldRenderer;

        // The witness matches the installation in the second registry view and
        // wins over the stale registry order.
        Expect(
            OverlayInstallation.InspectRegistered(oldClient, null, _ => current, Both, Load, runningClient),
            OverlayResult.Ok
        );
        Expect(loads.Single(), runningRenderer);

        // The witness also matches the ActiveProcess resolution while the
        // installed view is stale.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectRegistered(runningClient, null, _ => old, Both, Load, runningClient),
            OverlayResult.Ok
        );
        Expect(loads.Single(), runningRenderer);

        // An unverifiable module does not suppress the registry fallback, even
        // when its own renderer is missing.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectRegistered(
                oldClient,
                null,
                _ => old,
                path => path == runningClient || path == oldClient || path == oldRenderer,
                Load,
                runningClient
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), oldRenderer);

        // A verified running client with a missing renderer stays authoritative.
        Expect(
            OverlayInstallation.InspectRegistered(
                oldClient,
                null,
                _ => current,
                path => path == runningClient || path == oldClient || path == oldRenderer,
                null,
                runningClient
            ),
            OverlayResult.RendererMissing
        );

        // Without a loaded client the registered installation rules apply.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectRegistered(oldClient, null, _ => old, Both, Load),
            OverlayResult.Ok
        );
        Expect(loads.Single(), oldRenderer);
    }
}
