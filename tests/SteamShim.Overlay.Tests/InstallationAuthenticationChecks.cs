using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using SteamShim.Overlay;

internal static partial class Program
{
    // the Native client-path channel authenticates the loaded client
    // so it wins over complete registry views that still point at an older
    // installation. Without authentication the registry keeps precedence, and
    // a foreign module with its own renderer is never a witness.
    private static void CheckAuthenticatedClientWitness()
    {
        const string old = @"C:\OldSteam";
        const string other = @"C:\OtherSteam";
        const string current = @"D:\CurrentSteam";
        const string foreign = @"C:\Game\ForeignSteam";
        static string Client(string directory) => directory + @"\steamclient64.dll";
        static string Renderer(string directory) => directory + @"\GameOverlayRenderer64.dll";

        static (bool Found, string? Active64, string? Active32) Denied() =>
            throw new UnauthorizedAccessException("ActiveProcess denied");

        var loads = new List<string>();
        bool Load(string path)
        {
            loads.Add(path);
            return true;
        }
        bool All(string path) =>
            path == Client(old)
            || path == Renderer(old)
            || path == Client(other)
            || path == Renderer(other)
            || path == Client(current)
            || path == Renderer(current)
            || path == Client(foreign)
            || path == Renderer(foreign);

        // Redirected ActiveProcess reads answer with the shim while both HKLM
        // views still agree on a complete old installation. The authenticated
        // current client with its renderer wins.
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(current),
                () => (true, @"C:\Injected\SteamShim.dll", (string?)null),
                _ => old,
                All,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // The same when ActiveProcess and both HKLM views all point at the old
        // installation.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(current),
                () => (true, Client(old), (string?)null),
                _ => old,
                All,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // Even without an ActiveProcess key the authenticated client wins over
        // the complete old views.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(current),
                () => (false, (string?)null, (string?)null),
                _ => old,
                All,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // The same inputs without the channel: the complete registry views win
        // and the unauthenticated loaded client is ignored.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(_ => old, All, Load, Client(current)),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));

        // A channel for a different client path does not authenticate the
        // loaded module; the registry wins.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => old,
                All,
                Load,
                Client(foreign),
                null,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));

        // An authenticated client without its renderer is authoritative:
        // RendererMissing instead of loading the old registry renderer.
        bool CurrentClientOnly(string path) =>
            path == Client(old) || path == Renderer(old) || path == Client(current);
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => old,
                CurrentClientOnly,
                Load,
                Client(current),
                null,
                () => Client(current)
            ),
            OverlayResult.RendererMissing
        );
        Expect(loads.Count, 0);

        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(current),
                () => (true, @"C:\Injected\SteamShim.dll", (string?)null),
                _ => old,
                CurrentClientOnly,
                () => Client(current)
            ),
            OverlayResult.RendererMissing
        );
        Expect(loads.Count, 0);

        // a foreign module with its own renderer is not a witness when
        // the HKLM views are missing and no channel authenticates it.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(_ => null, All, Load, Client(foreign)),
            OverlayResult.ClientPathMissing
        );
        Expect(loads.Count, 0);

        // A channel for a different client does not make the foreign module
        // acceptable either.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => null,
                All,
                Load,
                Client(foreign),
                null,
                () => Client(current)
            ),
            OverlayResult.ClientPathMissing
        );
        Expect(loads.Count, 0);

        // Incomplete views fall back to the registry result, not the foreign
        // module.
        loads.Clear();
        bool OldClientAndForeign(string path) =>
            path == Client(old) || path == Client(foreign) || path == Renderer(foreign);
        Expect(
            OverlayInstallation.InspectInstallDirectory(_ => old, OldClientAndForeign, Load, Client(foreign)),
            OverlayResult.RendererMissing
        );
        Expect(loads.Count, 0);

        // Disagreeing complete views fall back to the registry, not the foreign
        // module.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : other,
                All,
                Load,
                Client(foreign)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));

        // One complete view and one missing view: the registry still wins over
        // the foreign module.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? old : null,
                All,
                Load,
                Client(foreign)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));

        // The authenticated current client is accepted when both views are
        // missing.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => null,
                All,
                Load,
                Client(current),
                null,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // A non-local channel value does not authenticate the loaded client.
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => null,
                All,
                Load,
                Client(current),
                null,
                () => "steamclient64.dll"
            ),
            OverlayResult.ClientPathMissing
        );
        Expect(loads.Count, 0);

        // remains: a denied ActiveProcess read still samples an
        // authenticated witness, even while the views are complete and old.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                () => Client(current),
                Denied,
                _ => old,
                All,
                () => Client(current)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));

        // A denied ActiveProcess read with missing views and a foreign module
        // stays denied; the foreign renderer is never loaded.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(Load, () => Client(foreign), Denied, _ => null, All),
            OverlayResult.RegistryAccessDenied
        );
        Expect(loads.Count, 0);
    }

    // Native passes the authenticated client path through the explicit
    // in-process export. No environment variable is read or written; the
    // channel enforces UTF-8, bounds and a local absolute path, and a rejected
    // update keeps the previous accepted path.
    private static void CheckClientPathChannel()
    {
        var previous = Environment.GetEnvironmentVariable("STEAMSHIM_CLIENT_PATH");
        try
        {
            Environment.SetEnvironmentVariable("STEAMSHIM_CLIENT_PATH", null);
            Expect(OverlayClientChannel.TrySet(0, 0), true, "clear authenticated client path");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), null);

            static bool SetBytes(byte[] bytes)
            {
                if (bytes.Length == 0)
                {
                    return OverlayClientChannel.TrySet(0, 0);
                }
                var pointer = Marshal.AllocHGlobal(bytes.Length);
                try
                {
                    Marshal.Copy(bytes, 0, pointer, bytes.Length);
                    return OverlayClientChannel.TrySet(pointer, bytes.Length);
                }
                finally
                {
                    Marshal.FreeHGlobal(pointer);
                }
            }

            static bool SetText(string text) => SetBytes(Encoding.UTF8.GetBytes(text));

            const string client = @"D:\CurrentSteam\steamclient64.dll";
            Expect(SetText(client), true, "explicit client path");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), client);

            Expect(SetText(@"D:/CurrentSteam/steamclient64.dll"), true, "forward-slash path");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), client);

            Expect(SetText(@"D:\OldSteam\..\CurrentSteam\steamclient64.dll"), true, "normalized path");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), client);

            Expect(SetText(@"\\?\D:\CurrentSteam\steamclient64.dll"), true, "extended local path");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), client);

            const string accented = @"D:\Steam Café\steamclient64.dll";
            Expect(SetText(accented), true, "UTF-8 local path");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), accented);

            // A rejected update keeps the previous accepted path and never
            // marks the caller's buffer.
            var retained = OverlayInstallation.ReadAuthenticatedClientPath();
            Expect(OverlayClientChannel.TrySet(0, 1), false, "null non-empty buffer rejected");
            Expect(OverlayClientChannel.TrySet(0, -1), false, "negative length rejected");
            Expect(
                OverlayClientChannel.TrySet(0, OverlayClientChannel.MaxPathBytes + 1),
                false,
                "oversized buffer rejected"
            );
            Expect(SetBytes([0xC3, 0x28]), false, "invalid UTF-8 rejected");
            Expect(SetText("D:\\bad\0path"), false, "embedded NUL rejected");
            Expect(SetText(@"\\server\share\steamclient64.dll"), false, "UNCs rejected");
            Expect(SetText(@".\steamclient64.dll"), false, "relative path rejected");
            Expect(SetText("steamclient64.dll"), false, "bare name rejected");
            Expect(SetText("C:steamclient64.dll"), false, "drive-relative path rejected");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), retained);

            // The old environment variable has no influence on the channel.
            Environment.SetEnvironmentVariable("STEAMSHIM_CLIENT_PATH", $"{Environment.ProcessId}|{client}");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), retained);
            Expect(OverlayClientChannel.TrySet(0, 0), true, "clear authenticated client path");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), null);
        }
        finally
        {
            OverlayClientChannel.TrySet(0, 0);
            Environment.SetEnvironmentVariable("STEAMSHIM_CLIENT_PATH", previous);
        }
    }

    // The authenticated path names the client module the Native side actually
    // loaded. It must be resolved by that exact path: when another loaded
    // module shares the client file name, the base-name lookup may return that
    // module and must not hide the authentic client.
    private static void CheckAuthenticatedModuleResolution()
    {
        const string old = @"C:\OldSteam";
        const string current = @"D:\CurrentSteam";
        const string foreign = @"C:\Game\ForeignSteam";
        static string Client(string directory) => directory + @"\steamclient64.dll";
        static string Renderer(string directory) => directory + @"\GameOverlayRenderer64.dll";
        static (bool Found, string? Active64, string? Active32) Denied() =>
            throw new UnauthorizedAccessException("ActiveProcess denied");

        bool All(string path) =>
            path == Client(old)
            || path == Renderer(old)
            || path == Client(current)
            || path == Renderer(current)
            || path == Client(foreign)
            || path == Renderer(foreign);

        var loads = new List<string>();
        bool Load(string path)
        {
            loads.Add(path);
            return true;
        }
        string? ResolveCurrent(string path) =>
            path.Equals(Client(current), StringComparison.OrdinalIgnoreCase) ? Client(current) : null;
        var lookups = 0;
        string? FindForeign()
        {
            lookups++;
            return Client(foreign);
        }

        // The base-name lookup would return the foreign module. The channel
        // names the current module, which is loaded at its exact path. The
        // authentic current renderer wins over complete old views, and the
        // base-name lookup is not consulted.
        loads.Clear();
        lookups = 0;
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                () => (true, @"C:\Injected\SteamShim.dll", (string?)null),
                _ => old,
                All,
                () => Client(current),
                ResolveCurrent
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));
        Expect(lookups, 0);

        // The same when ActiveProcess still points at the old client.
        loads.Clear();
        lookups = 0;
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                () => (true, Client(old), (string?)null),
                _ => old,
                All,
                () => Client(current),
                ResolveCurrent
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));
        Expect(lookups, 0);

        // Without an ActiveProcess key the authenticated module is still the
        // witness and wins over the complete old views.
        loads.Clear();
        lookups = 0;
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                () => (false, (string?)null, (string?)null),
                _ => old,
                All,
                () => Client(current),
                ResolveCurrent
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));
        Expect(lookups, 0);

        // A denied ActiveProcess read still resolves and accepts the
        // authenticated module.
        loads.Clear();
        lookups = 0;
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                Denied,
                _ => old,
                All,
                () => Client(current),
                ResolveCurrent
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));
        Expect(lookups, 0);

        // A missing renderer in the authentic client must not fall back to the
        // old registry renderer.
        bool CurrentClientOnly(string path) => path == Client(current);
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                () => (true, Client(old), (string?)null),
                _ => old,
                CurrentClientOnly,
                () => Client(current),
                ResolveCurrent
            ),
            OverlayResult.RendererMissing
        );
        Expect(loads.Count, 0);

        // Without a channel, a foreign module is never a witness even when its
        // own renderer is present.
        loads.Clear();
        lookups = 0;
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                () => (true, @"C:\Injected\SteamShim.dll", (string?)null),
                _ => old,
                All
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));
        Expect(lookups, 1);

        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                () => (true, @"C:\Injected\SteamShim.dll", (string?)null),
                _ => null,
                All
            ),
            OverlayResult.ClientPathMissing
        );
        Expect(loads.Count, 0);

        // The authenticated path may only resolve to the module at that exact
        // path. A resolver that returns the foreign module is rejected, and the
        // base-name lookup falls back to the registry.
        loads.Clear();
        lookups = 0;
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                () => (true, @"C:\Injected\SteamShim.dll", (string?)null),
                _ => old,
                All,
                () => Client(current),
                _ => Client(foreign)
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));
        Expect(lookups, 1);

        // The same when the channel names a path that is not a loaded module.
        loads.Clear();
        lookups = 0;
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                () => (true, @"C:\Injected\SteamShim.dll", (string?)null),
                _ => old,
                All,
                () => Client(current),
                _ => null
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(old));
        Expect(lookups, 1);

        // The resolved authentic module works without any registry view.
        loads.Clear();
        Expect(
            OverlayInstallation.Inspect(
                Load,
                FindForeign,
                () => (true, @"C:\Injected\SteamShim.dll", (string?)null),
                _ => null,
                All,
                () => Client(current),
                ResolveCurrent
            ),
            OverlayResult.Ok
        );
        Expect(loads.Single(), Renderer(current));
    }
}
