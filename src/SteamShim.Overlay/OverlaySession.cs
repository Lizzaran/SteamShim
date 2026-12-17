namespace SteamShim.Overlay;

internal sealed class OverlaySession
{
    // A nonzero pipe identifies the session. Only the client that started it may shut it down.
    private readonly record struct Connection(ISteamClient Client, int Pipe, bool OwnsSession)
    {
        internal bool IsCurrent => Client.CurrentPipe == Pipe;
    }

    private readonly Lock gate = new();
    private Connection? active;
    private bool allowAutoAttach = true;

    internal OverlayResult Start(ISteamClient steam)
    {
        lock (gate)
        {
            var hostPipe = steam.CurrentPipe;
            if (hostPipe == 0)
            {
                var result = StartOwnedSession(steam);
                if (result != OverlayResult.Ok)
                {
                    steam.Dispose();
                    return result;
                }
            }
            // A repeated start must retain ownership of a session we already opened.
            else if (active?.Pipe != hostPipe)
            {
                if (active is { } previous && !ReferenceEquals(previous.Client, steam))
                {
                    previous.Client.Dispose();
                }
                active = new Connection(steam, hostPipe, OwnsSession: false);
            }
            else if (active is { } current && !ReferenceEquals(current.Client, steam))
            {
                // The same pipe is already bound: keep the existing connection
                // and release the redundant binding deterministically.
                steam.Dispose();
            }

            // Stop suppresses automatic discovery until an explicit start succeeds.
            allowAutoAttach = true;
            return OverlayResult.Ok;
        }
    }

    private OverlayResult StartOwnedSession(ISteamClient steam)
    {
        var previous = active;
        active = null;
        if (previous is { } old && !ReferenceEquals(old.Client, steam))
        {
            old.Client.Dispose();
        }
        var result = steam.Initialize();
        if (result != OverlayResult.Ok)
        {
            return result;
        }

        int pipe;
        try
        {
            pipe = steam.CurrentPipe;
        }
        catch
        {
            // Balance a successful initialization even when the status query fails.
            steam.Shutdown();
            throw;
        }
        if (pipe == 0)
        {
            steam.Shutdown();
            return OverlayResult.InitializationFailed;
        }

        active = new Connection(steam, pipe, OwnsSession: true);
        return OverlayResult.Ok;
    }

    internal OverlayResult CheckOverlay(Func<ISteamClient?>? findHost = null)
    {
        lock (gate)
        {
            // The game owns SteamAPI_Init and the callback pump. A status read may
            // join an existing session, but must never create one on its own.
            if (active is null && allowAutoAttach && findHost?.Invoke() is { } host)
            {
                var pipe = host.CurrentPipe;
                if (pipe != 0)
                {
                    active = new Connection(host, pipe, OwnsSession: false);
                }
                else
                {
                    host.Dispose();
                }
            }

            if (active is not { IsCurrent: true } connection)
            {
                if (active is { } stale)
                {
                    stale.Client.Dispose();
                }
                active = null;
                return OverlayResult.NotInitialized;
            }

            // The overlay can become available several frames after initialization.
            return connection.Client.CheckOverlay();
        }
    }

    internal OverlayResult Stop()
    {
        lock (gate)
        {
            var previous = active;
            allowAutoAttach = false;
            // Clear state before either external call. Both can fail or re-enter.
            active = null;
            if (previous is { } old)
            {
                try
                {
                    if (old.OwnsSession && old.IsCurrent)
                    {
                        old.Client.Shutdown();
                    }
                }
                finally
                {
                    old.Client.Dispose();
                }
            }
            return OverlayResult.Ok;
        }
    }
}
