using System.Security;
using Microsoft.Win32;
using SteamShim.Overlay;

internal static partial class Program
{
    // R4-O-01 ( extended by R5-O-01 / R5-O-02 ): the Native client-path channel
    // authenticates a loaded client as a witness even when both HKLM InstallPath
    // views are missing, stale or disagree. Without that channel a module is
    // not a witness, and the registry keeps precedence while its usable views
    // agree on a complete installation ( R3-O-01 ).
    private static void CheckLoadedClientWitnessFallback()
    {
        const string old = @"C:\OldSteam";
        const string other = @"C:\OtherSteam";
        const string current = @"D:\CurrentSteam";
        const string foreign = @"C:\Game\ForeignSteam";
        static string Client(string directory) => directory + @"\steamclient64.dll";
        static string Renderer(string directory) => directory + @"\GameOverlayRenderer64.dll";

        var loads = new List<string>();
        bool Load(string path)
        {
            loads.Add(path);
            return true;
        }
        static bool OnlyCurrent(string path) => path == Client(current) || path == Renderer(current);

        // Redirect cold start with both HKLM views missing: the loaded client
        // is the only witness and owns the renderer.
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(current),
                () => (true, @"C:\Injected\SteamShim.dll", (string?)null),
                _ => null,
                OnlyCurrent,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // Both HKLM views are stale ( the same old directory without files )
        // and the directory path also accepts the loaded witness.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => old,
                OnlyCurrent,
                Load,
                Client(current),
                null,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // A view with the client but without the renderer is incomplete and
        // must not hide the loaded witness either.
        loads.Clear();
        bool OldClientOnly(string path) =>
            path == Client(old) || path == Client(current) || path == Renderer(current);
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => old,
                OldClientOnly,
                Load,
                Client(current),
                null,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // The views disagree while both point at complete installations. The
        // loaded client from a third directory is still the active witness.
        loads.Clear();
        bool All(string path) =>
            path == Client(old)
            || path == Renderer(old)
            || path == Client(other)
            || path == Renderer(other)
            || path == Client(current)
            || path == Renderer(current);
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : other,
                All,
                Load,
                Client(current),
                null,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // Both views agree on a complete installation and the loaded client
        // has no channel authentication: the registry wins ( R3-O-01, R5-O-01 ).
        loads.Clear();
        bool OldAndCurrent(string path) =>
            path == Client(old)
            || path == Renderer(old)
            || path == Client(current)
            || path == Renderer(current);
        Expect(
            OverlayInstallation.InspectInstallDirectory(_ => old, OldAndCurrent, Load, Client(current)),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));

        // The Native channel authenticates the loaded client, so it wins even
        // though both views still agree on a complete older installation.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => old,
                OldAndCurrent,
                Load,
                Client(current),
                null,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // A foreign module with its own renderer must not displace a
        // consistent complete registry installation.
        loads.Clear();
        bool OldAndForeign(string path) =>
            path == Client(old)
            || path == Renderer(old)
            || path == Client(foreign)
            || path == Renderer(foreign);
        Expect(
            OverlayInstallation.InspectInstallDirectory(_ => old, OldAndForeign, Load, Client(foreign)),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));

        // A single complete HKLM view still wins over a foreign module when
        // the other view is missing.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : null,
                OldAndForeign,
                Load,
                Client(foreign)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));

        // The registered path keeps the same trust rule for the R3 case.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(foreign),
                () => (true, Client(old), (string?)null),
                _ => old,
                OldAndForeign
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));

        // Without a matching client-path channel an unmatched witness is no
        // witness at all.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => null,
                path => path == Client(current),
                Load,
                Client(current)
            ),
            OverlayResult.ClientPathMissing
        );
        Expect(loads.Count, 0);
    }

    // R4-O-02: a denied HKCU read must not hide a loaded valid client, but it
    // must also not fall back to a registry installation without a witness.
    private static void CheckActiveProcessReadDeniedWitness()
    {
        const string old = @"C:\OldSteam";
        const string current = @"D:\CurrentSteam";
        static string Client(string directory) => directory + @"\steamclient64.dll";
        static string Renderer(string directory) => directory + @"\GameOverlayRenderer64.dll";

        var loads = new List<string>();
        bool Load(string path)
        {
            loads.Add(path);
            return true;
        }
        static bool CurrentExists(string path) => path == Client(current) || path == Renderer(current);
        static (bool Found, string? Active64, string? Active32) Denied() =>
            throw new UnauthorizedAccessException("ActiveProcess denied");
        static (bool Found, string? Active64, string? Active32) SecurityDenied() =>
            throw new SecurityException("ActiveProcess denied");

        // A matching loaded witness still succeeds when the ActiveProcess read
        // is denied by ACLs or the security policy.
        Expect(
            OverlayInstallation.Inspect(Load, () => Client(current), Denied, _ => current, CurrentExists),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(current),
                SecurityDenied,
                _ => current,
                CurrentExists
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // Even denied HKLM views must not hide an authenticated loaded witness.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(current),
                Denied,
                _ => throw new UnauthorizedAccessException("InstallPath denied"),
                CurrentExists,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // The authenticated witness also stands on its own when both HKLM
        // views are missing.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(current),
                Denied,
                _ => null,
                CurrentExists,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // Without a loaded client the denied read stays RegistryAccessDenied,
        // even when an installation is registered in HKLM.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(Load, () => null, Denied, _ => current, _ => true),
            OverlayResult.RegistryAccessDenied
        );
        Expect(loads.Count, 0);

        // A foreign module with its own renderer must not override a complete
        // consistent registry installation, even when HKCU is denied.
        const string foreign = @"C:\Game\ForeignSteam";
        loads.Clear();
        bool All(string path) =>
            path == Client(old)
            || path == Renderer(old)
            || path == Client(foreign)
            || path == Renderer(foreign);
        Expect(
            OverlayInstallation.Inspect(Load, () => Client(foreign), Denied, _ => old, All),
            OverlayResult.RegistryAccessDenied
        );
        Expect(loads.Count, 0);
    }
}
