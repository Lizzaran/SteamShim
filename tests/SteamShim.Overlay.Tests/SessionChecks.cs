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

    // R2-O-02: the header now describes both halves of the contract. With no
    // active pipe, Initialize may open an overlay-owned session; with a host
    // pipe it only attaches and Stop only detaches.
    private static void CheckOwnedSessionContract()
    {
        var owned = new TestClient { Enabled = true };
        var ownedSession = new OverlaySession();
        Expect(ownedSession.Start(owned), OverlayResult.Ok);
        Expect(owned.Starts, 1);
        Expect(owned.CurrentPipe != 0, true);
        Expect(ownedSession.CheckOverlay(), OverlayResult.Enabled);
        Expect(ownedSession.Stop(), OverlayResult.Ok);
        Expect(owned.Stops, 1);
        Expect(owned.CurrentPipe, 0);

        var host = new TestClient { CurrentPipe = 42, Enabled = true };
        var hostSession = new OverlaySession();
        Expect(hostSession.Start(host), OverlayResult.Ok);
        Expect(host.Starts, 0);
        Expect(hostSession.CheckOverlay(), OverlayResult.Enabled);
        Expect(hostSession.Stop(), OverlayResult.Ok);
        Expect(host.Stops, 0);
        Expect(host.CurrentPipe, 42);
    }

    // R2-O-06: exception paths must release the freshly bound client.
    private static void CheckStartFailureDisposal()
    {
        var session = new OverlaySession();
        var unreadable = new TestClient { CurrentPipe = 5, ReadPipe = _ => throw new IOException("status") };
        try
        {
            session.Start(unreadable);
            throw new InvalidOperationException("Expected a status read error.");
        }
        catch (IOException) { }
        Expect(unreadable.Disposals, 1);
        Expect(unreadable.Starts, 0);
        Expect(session.CheckOverlay(), OverlayResult.NotInitialized);

        var failing = new TestClient { InitializeError = new InvalidOperationException("initialize") };
        try
        {
            session.Start(failing);
            throw new InvalidOperationException("Expected an initialize error.");
        }
        catch (InvalidOperationException error) when (error == failing.InitializeError) { }
        Expect(failing.Starts, 1);
        Expect(failing.Disposals, 1);
        Expect(session.CheckOverlay(), OverlayResult.NotInitialized);

        // A predecessor whose Shutdown throws must not leak the fresh binding
        // that was about to replace it.
        var predecessor = new TestClient
        {
            NewPipe = 6,
            ShutdownError = new InvalidOperationException("predecessor shutdown"),
        };
        Expect(session.Start(predecessor), OverlayResult.Ok);
        var replacement = new TestClient { NewPipe = 8 };
        try
        {
            session.Start(replacement);
            throw new InvalidOperationException("Expected a predecessor shutdown error.");
        }
        catch (InvalidOperationException error) when (error == predecessor.ShutdownError) { }
        Expect(predecessor.Stops, 1);
        Expect(predecessor.Disposals, 1);
        Expect(replacement.Disposals, 1);
        Expect(replacement.Starts, 0);
        Expect(session.CheckOverlay(), OverlayResult.NotInitialized);
    }

    // R2-O-06: replacing a predecessor must Shutdown a session we own before
    // disposing the predecessor binding.
    private static void CheckOwnedSessionPredecessor()
    {
        var session = new OverlaySession();
        var first = new TestClient { NewPipe = 4 };
        var second = new TestClient { NewPipe = 9 };
        Expect(session.Start(first), OverlayResult.Ok);
        Expect(first.Starts, 1);
        Expect(session.Start(second), OverlayResult.Ok);
        Expect(first.Stops, 1);
        Expect(first.Disposals, 1);
        Expect(second.Starts, 1);
        Expect(session.CheckOverlay(), OverlayResult.Ok);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(second.Stops, 1);

        var owned = new TestClient { NewPipe = 2 };
        var host = new TestClient { CurrentPipe = 11 };
        var replacement = new OverlaySession();
        Expect(replacement.Start(owned), OverlayResult.Ok);
        Expect(replacement.Start(host), OverlayResult.Ok);
        Expect(owned.Stops, 1);
        Expect(owned.Disposals, 1);
        Expect(replacement.Stop(), OverlayResult.Ok);
        Expect(host.Stops, 0);
        Expect(host.CurrentPipe, 11);
    }

    // R2-O-06: a Shutdown that re-enters Start must not leave a disposed
    // client installed; the replacement session stays usable.
    private static void CheckStopStartReentrancy()
    {
        var session = new OverlaySession();
        var client = new TestClient { NewPipe = 5 };
        bool reenter = true;
        client.OnShutdown = () =>
        {
            if (reenter)
            {
                reenter = false;
                Expect(session.Start(client), OverlayResult.Ok);
            }
        };
        Expect(session.Start(client), OverlayResult.Ok);
        Expect(client.Starts, 1);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(client.Stops, 1);
        Expect(client.Starts, 2);
        Expect(client.Disposals, 0);
        Expect(client.CurrentPipe, 5);
        Expect(session.CheckOverlay(), OverlayResult.Ok);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(client.Stops, 2);
        Expect(client.Disposals, 1);

        // A reentrant Start with a fresh client also survives the outer Stop.
        var first = new TestClient { NewPipe = 3 };
        var second = new TestClient { NewPipe = 7 };
        first.OnShutdown = () => Expect(session.Start(second), OverlayResult.Ok);
        Expect(session.Start(first), OverlayResult.Ok);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(first.Stops, 1);
        Expect(first.Disposals, 1);
        Expect(second.Starts, 1);
        Expect(second.Disposals, 0);
        Expect(session.CheckOverlay(), OverlayResult.Ok);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(second.Stops, 1);
    }

    // R2-O-06: a host discovery binding that throws before attachment is still
    // released by CheckOverlay.
    private static void CheckOverlayDiscoveryDisposal()
    {
        var session = new OverlaySession();
        var host = new TestClient { CurrentPipe = 7, ReadPipe = _ => throw new IOException("status") };
        try
        {
            session.CheckOverlay(() => host);
            throw new InvalidOperationException("Expected a status read error.");
        }
        catch (IOException) { }
        Expect(host.Disposals, 1);
        Expect(host.Starts, 0);
        Expect(session.CheckOverlay(), OverlayResult.NotInitialized);
    }
}
