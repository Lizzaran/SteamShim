using Microsoft.Win32;
using SteamShim.Overlay;

internal static partial class Program
{
    // R5-O-01: the Native client-path channel authenticates the loaded client
    // so it wins over complete registry views that still point at an older
    // installation. Without authentication the registry keeps precedence, and
    // a foreign module with its own renderer is never a witness ( R5-O-02 ).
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

        // R5-O-02: a foreign module with its own renderer is not a witness when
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

        // A channel carrying another process id does not authenticate.
        var wrongProcess = Environment.ProcessId == int.MaxValue ? 1 : Environment.ProcessId + 1;
        loads.Clear();
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => null,
                All,
                Load,
                Client(current),
                null,
                () =>
                    OverlayInstallation.ReadAuthenticatedClientPath(
                        _ => $"{wrongProcess}|{Client(current)}",
                        Environment.ProcessId
                    )
            ),
            OverlayResult.ClientPathMissing
        );
        Expect(loads.Count, 0);

        // R4-O-02 remains: a denied ActiveProcess read still samples an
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

    // R5-O-01 / R5-O-02: Native publishes "<process id>|<full client path>" in
    // STEAMSHIM_CLIENT_PATH. Only a value for this process with an absolute
    // local path is usable; the path is normalized.
    private static void CheckClientPathChannel()
    {
        var processId = Environment.ProcessId;
        const string client = @"D:\CurrentSteam\steamclient64.dll";
        static Func<string, string?> Source(string? value) =>
            name => name == "STEAMSHIM_CLIENT_PATH" ? value : null;

        Expect(
            OverlayInstallation.ReadAuthenticatedClientPath(Source($"{processId}|{client}"), processId),
            client
        );
        Expect(
            OverlayInstallation.ReadAuthenticatedClientPath(
                Source($"{processId}|D:\\OldSteam\\..\\CurrentSteam\\steamclient64.dll"),
                processId
            ),
            client
        );
        Expect(
            OverlayInstallation.ReadAuthenticatedClientPath(
                Source($"{processId}|D:/CurrentSteam/steamclient64.dll"),
                processId
            ),
            client
        );

        // A channel for another process or under another variable name is not
        // accepted.
        Expect(
            OverlayInstallation.ReadAuthenticatedClientPath(Source($"{processId + 1}|{client}"), processId),
            null
        );
        Expect(
            OverlayInstallation.ReadAuthenticatedClientPath(
                name => name == "OTHER" ? $"{processId}|{client}" : null,
                processId
            ),
            null
        );

        string?[] malformed =
        [
            null,
            "",
            "   ",
            client,
            processId.ToString(),
            $"{processId}|",
            $"|{client}",
            $"x{processId}|{client}",
            $"{processId} |{client}",
            $" {processId}|{client}",
            $"{-1}|{client}",
            $"{processId}|steamclient64.dll",
            $"{processId}|.\\steamclient64.dll",
            $"{processId}|C:steamclient64.dll",
            $"{processId}|\\\\server\\share\\steamclient64.dll",
            $"{processId}|\\\\?\\D:\\CurrentSteam\\steamclient64.dll",
            $"{processId}|D:\\CurrentSteam\\bad|name.dll",
        ];
        foreach (var value in malformed)
        {
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(Source(value), processId), null);
        }

        // The production helper reads the real process environment variable.
        var previous = Environment.GetEnvironmentVariable("STEAMSHIM_CLIENT_PATH");
        try
        {
            Environment.SetEnvironmentVariable("STEAMSHIM_CLIENT_PATH", $"{processId}|{client}");
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), client);
            Environment.SetEnvironmentVariable("STEAMSHIM_CLIENT_PATH", null);
            Expect(OverlayInstallation.ReadAuthenticatedClientPath(), null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("STEAMSHIM_CLIENT_PATH", previous);
        }
    }
}
