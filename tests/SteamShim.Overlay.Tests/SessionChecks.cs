using SteamShim.Overlay;

internal static partial class Program
{
    private static void CheckSessionRecovery()
    {
        var session = new OverlaySession();
        var client = new TestClient { UtilitiesAvailable = false };
        Expect(session.Start(client), OverlayResult.Ok);
        Expect(session.CheckOverlay(), OverlayResult.UtilitiesUnavailable);
        client.UtilitiesAvailable = true;
        client.Enabled = true;
        Expect(session.CheckOverlay(), OverlayResult.Enabled);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(client.Starts, 1);
        Expect(client.Stops, 1);
    }

    private static void CheckOwnedSession()
    {
        var session = new OverlaySession();
        var steam = new TestClient();
        Expect(session.CheckOverlay(), OverlayResult.NotInitialized);
        Expect(session.Start(steam), OverlayResult.Ok);
        Expect(session.Start(steam), OverlayResult.Ok);
        Expect(steam.Starts, 1);
        Expect(session.CheckOverlay(), OverlayResult.Ok);
        steam.Enabled = true;
        Expect(session.CheckOverlay(), OverlayResult.Enabled);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(steam.Stops, 1);
        Expect(session.CheckOverlay(), OverlayResult.NotInitialized);
    }

    private static void CheckHostSession()
    {
        var steam = new TestClient { CurrentPipe = 72, Enabled = true };
        var session = new OverlaySession();
        Expect(session.Start(steam), OverlayResult.Ok);
        Expect(session.CheckOverlay(), OverlayResult.Enabled);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(steam.Starts, 0);
        Expect(steam.Stops, 0);
        Expect(steam.CurrentPipe, 72);
    }

    private static void CheckFailedStarts()
    {
        var steam = new TestClient { StartupResult = OverlayResult.SteamNotRunning };
        var session = new OverlaySession();
        Expect(session.Start(steam), OverlayResult.SteamNotRunning);
        Expect(session.CheckOverlay(), OverlayResult.NotInitialized);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(steam.Stops, 0);

        steam.StartupResult = OverlayResult.Ok;
        steam.NewPipe = 0;
        Expect(session.Start(steam), OverlayResult.InitializationFailed);
        Expect(steam.Stops, 1);
        steam.NewPipe = 9;
        Expect(session.Start(steam), OverlayResult.Ok);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(steam.Stops, 2);
    }

    private static void CheckSessionReplacement()
    {
        var session = new OverlaySession();
        var steam = new TestClient();
        Expect(session.Start(steam), OverlayResult.Ok);
        steam.CurrentPipe = 99;
        Expect(session.CheckOverlay(), OverlayResult.NotInitialized);
        Expect(session.Start(steam), OverlayResult.Ok);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(steam.Stops, 0);

        steam.CurrentPipe = 0;
        Expect(session.Start(steam), OverlayResult.Ok);
        steam.CurrentPipe = 100;
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(steam.Stops, 0);
    }

    private static void CheckRestartAfterStop()
    {
        foreach (bool owned in new[] { false, true })
        {
            var session = new OverlaySession();
            var host = new TestClient { CurrentPipe = 72, Enabled = true };
            Expect(session.Start(host), OverlayResult.Ok);
            Expect(session.Stop(), OverlayResult.Ok);

            var failed = new TestClient { StartupResult = OverlayResult.SteamNotRunning };
            Expect(session.Start(failed), OverlayResult.SteamNotRunning);
            Expect(session.CheckOverlay(() => host), OverlayResult.NotInitialized);

            var restarted = new TestClient { CurrentPipe = owned ? 0 : 73, Enabled = true };
            Expect(session.Start(restarted), OverlayResult.Ok);
            Expect(session.CheckOverlay(), OverlayResult.Enabled);
            restarted.CurrentPipe = 0;
            Expect(session.CheckOverlay(() => host), OverlayResult.NotInitialized);
            Expect(session.CheckOverlay(() => host), OverlayResult.Enabled);
            Expect(session.Stop(), OverlayResult.Ok);
            Expect(session.CheckOverlay(() => host), OverlayResult.NotInitialized);
            Expect(restarted.Stops, 0);
            Expect(host.Stops, 0);
        }
    }

    private static void CheckRepeatedCalls()
    {
        var session = new OverlaySession();
        var steam = new TestClient();
        Parallel.For(0, 64, _ => Expect(session.Start(steam), OverlayResult.Ok));
        Parallel.For(0, 64, _ => Expect(session.Stop(), OverlayResult.Ok));
        Expect(steam.Starts, 1);
        Expect(steam.Stops, 1);
    }

    private static void CheckSamePipeBinding()
    {
        var session = new OverlaySession();
        var original = new TestClient { Enabled = true };
        var second = new TestClient { CurrentPipe = original.NewPipe };
        Expect(session.Start(original), OverlayResult.Ok);
        Expect(session.Start(second), OverlayResult.Ok);
        Expect(session.CheckOverlay(), OverlayResult.Enabled);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(original.Stops, 1);
        Expect(second.Stops, 0);
        Expect(second.Disposals, 1);
        Expect(original.Disposals, 1);
    }

    private static void CheckShutdownAfterFailure()
    {
        var session = new OverlaySession();
        var client = new TestClient { ShutdownError = new InvalidOperationException("test shutdown") };
        Expect(session.Start(client), OverlayResult.Ok);
        try
        {
            session.Stop();
            throw new InvalidOperationException("Missing shutdown failure");
        }
        catch (InvalidOperationException failure) when (failure == client.ShutdownError)
        {
            Expect(session.CheckOverlay(), OverlayResult.NotInitialized);
            Expect(session.Stop(), OverlayResult.Ok);
            Expect(client.Stops, 1);
        }
    }
}
