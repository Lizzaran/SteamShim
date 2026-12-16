using SteamShim.Overlay;

internal static partial class Program
{
    private static void CheckRendererPaths()
    {
        const string active = @"C:\Program Files (x86)\Steam\steamclient.dll";
        const string installed = @"C:\Program Files (x86)\Steam";
        const string renderer = installed + @"\GameOverlayRenderer64.dll";

        static bool Unexpected(string path) => throw new InvalidOperationException(path);

        foreach (
            var invalid in new[] { @"\\share\Steam", @"E:\Games\Steam", @"C:Steam", @"\\?\E:\Games\Steam" }
        )
        {
            Expect(
                OverlayInstallation.InspectInstallation(active, invalid, Unexpected, Unexpected),
                OverlayResult.ClientPathInvalid
            );
            Expect(
                OverlayInstallation.InspectInstallation(
                    invalid + @"\steamclient.dll",
                    installed,
                    Unexpected,
                    Unexpected
                ),
                OverlayResult.ClientPathInvalid
            );
        }

        Expect(
            OverlayInstallation.InspectInstallation(null, installed, Unexpected, Unexpected),
            OverlayResult.ClientPathMissing
        );
        Expect(
            OverlayInstallation.InspectInstallation(active, null, Unexpected, Unexpected),
            OverlayResult.ClientPathMissing
        );
        Expect(
            OverlayInstallation.InspectInstallation(active, installed, path => path == active, Unexpected),
            OverlayResult.RendererMissing
        );
        Expect(
            OverlayInstallation.InspectInstallation(active, installed, _ => true, _ => false),
            OverlayResult.InitializationFailed
        );
        Expect(
            OverlayInstallation.InspectInstallation(
                active.ToUpperInvariant(),
                installed + "\\",
                path => path == renderer || path.Equals(active, StringComparison.OrdinalIgnoreCase),
                path => path == renderer
            ),
            OverlayResult.Ok
        );
    }

    private static void CheckUpdatedRenderer()
    {
        const string directory = @"C:\Program Files (x86)\Steam";
        const string active = directory + @"\steamclient64.dll";
        const string renderer = directory + @"\GameOverlayRenderer64.dll";
        Expect(
            OverlayInstallation.InspectInstallation(active, directory, path =>
                path == renderer || path == active
            ),
            OverlayResult.Ok
        );
        Expect(
            OverlayInstallation.InspectInstallation(
                active,
                directory,
                path => path == renderer || path == active,
                path => path == renderer
            ),
            OverlayResult.Ok
        );
        Expect(
            OverlayInstallation.InspectInstallation(
                active,
                @"C:\Program Files (x86)\OldSteam",
                _ => true,
                _ => throw new InvalidOperationException()
            ),
            OverlayResult.ClientPathInvalid
        );
    }

    private static void CheckAutomaticSession()
    {
        var session = new OverlaySession();
        var client = new TestClient { Enabled = true };
        Expect(session.CheckOverlay(() => null), OverlayResult.NotInitialized);
        Expect(session.CheckOverlay(() => client), OverlayResult.NotInitialized);
        client.CurrentPipe = 72;
        Parallel.For(0, 64, _ => Expect(session.CheckOverlay(() => client), OverlayResult.Enabled));
        Expect(client.Starts, 0);
        client.CurrentPipe = 83;
        Expect(session.CheckOverlay(() => client), OverlayResult.NotInitialized);
        Expect(session.CheckOverlay(() => client), OverlayResult.Enabled);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(session.CheckOverlay(() => client), OverlayResult.NotInitialized);
        Expect(session.Start(client), OverlayResult.Ok);
        Expect(session.CheckOverlay(), OverlayResult.Enabled);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(client.Starts, 0);
        Expect(client.Stops, 0);
    }
}
