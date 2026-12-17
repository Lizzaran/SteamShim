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

    // Incremented whenever active changes. It lets an outer operation notice
    // that a native call re-entered the session and installed/replaced state.
    private long generation;
    private bool allowAutoAttach = true;

    internal OverlayResult Start(ISteamClient steam)
    {
        lock (gate)
        {
            int hostPipe;
            try
            {
                hostPipe = steam.CurrentPipe;
            }
            catch
            {
                // A freshly bound client must not leak its module reference
                // when the status query throws. Never dispose the binding that
                // is already installed as the active connection.
                ReleaseUnlessActive(steam);
                throw;
            }

            if (hostPipe == 0)
            {
                var result = StartOwnedSession(steam);
                if (result != OverlayResult.Ok)
                {
                    // StartOwnedSession already consumed the binding.
                    return result;
                }
            }
            // A repeated start must retain ownership of a session we already opened.
            else if (active?.Pipe != hostPipe)
            {
                var previous = active;
                active = null;
                generation++;
                if (previous is { } old && !ReferenceEquals(old.Client, steam))
                {
                    // Shut down a predecessor we own before replacing it.
                    try
                    {
                        Retire(old, shutDownOwned: true);
                    }
                    catch
                    {
                        // The predecessor's Shutdown failed; the fresh binding
                        // is still ours to release.
                        ReleaseUnlessActive(steam);
                        throw;
                    }
                    if (active is not null)
                    {
                        // A reentrant Start during Shutdown installed a
                        // replacement. Do not overwrite or dispose it.
                        ReleaseUnlessActive(steam);
                        allowAutoAttach = true;
                        return OverlayResult.Ok;
                    }
                }
                active = new Connection(steam, hostPipe, OwnsSession: false);
                generation++;
            }
            else if (active is { } current && !ReferenceEquals(current.Client, steam))
            {
                // The same pipe is already bound: keep the existing connection
                // and release the redundant binding deterministically.
                ReleaseUnlessActive(steam);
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
        generation++;
        if (previous is { } old && !ReferenceEquals(old.Client, steam))
        {
            try
            {
                Retire(old, shutDownOwned: true);
            }
            catch
            {
                ReleaseUnlessActive(steam);
                throw;
            }
            if (active is not null)
            {
                // A reentrant Start during the predecessor teardown won.
                ReleaseUnlessActive(steam);
                return OverlayResult.Ok;
            }
        }

        OverlayResult result;
        try
        {
            result = steam.Initialize();
        }
        catch
        {
            ReleaseUnlessActive(steam);
            throw;
        }
        if (result != OverlayResult.Ok)
        {
            ReleaseUnlessActive(steam);
            return result;
        }

        // If Initialize re-entered the overlay and installed another session,
        // balance our own initialization instead of replacing that session.
        if (active is { } existing)
        {
            if (!ReferenceEquals(existing.Client, steam))
            {
                ShutdownAndRelease(steam);
            }
            return OverlayResult.Ok;
        }

        int pipe;
        try
        {
            pipe = steam.CurrentPipe;
        }
        catch
        {
            // Balance a successful initialization even when the status query fails.
            ShutdownAndRelease(steam);
            throw;
        }
        if (pipe == 0)
        {
            ShutdownAndRelease(steam);
            return OverlayResult.InitializationFailed;
        }
        if (active is { } installed)
        {
            if (!ReferenceEquals(installed.Client, steam))
            {
                ShutdownAndRelease(steam);
            }
            return OverlayResult.Ok;
        }

        active = new Connection(steam, pipe, OwnsSession: true);
        generation++;
        return OverlayResult.Ok;
    }

    internal OverlayResult CheckOverlay(Func<ISteamClient?>? findHost = null)
    {
        lock (gate)
        {
            // The game owns SteamAPI_Init and the callback pump. A status read may
            // join an existing session, but must never create one on its own.
            if (active is null && allowAutoAttach && findHost is not null)
            {
                var before = generation;
                var host = findHost();
                if (host is not null)
                {
                    int pipe;
                    try
                    {
                        pipe = host.CurrentPipe;
                    }
                    catch
                    {
                        // A host binding that throws before attachment belongs
                        // to this call and must not keep its module reference.
                        ReleaseUnlessActive(host);
                        throw;
                    }

                    if (active is not null || generation != before)
                    {
                        // A reentrant call during discovery already established
                        // (or changed) the session; keep that result.
                        ReleaseUnlessActive(host);
                    }
                    else if (pipe != 0)
                    {
                        active = new Connection(host, pipe, OwnsSession: false);
                        generation++;
                    }
                    else
                    {
                        host.Dispose();
                    }
                }
            }

            if (active is not { IsCurrent: true } connection)
            {
                if (active is { } stale)
                {
                    active = null;
                    generation++;
                    // The connection was already known not current; a
                    // reentrant Start through Dispose may still adopt it.
                    ReleaseUnlessActive(stale.Client);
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
            generation++;
            if (previous is { } old)
            {
                Retire(old, shutDownOwned: true);
            }
            return OverlayResult.Ok;
        }
    }

    // Called under the gate with active already cleared. Shutdown a session the
    // overlay owns, then release the binding unless a reentrant Start adopted
    // the same client as the new active connection.
    private void Retire(Connection connection, bool shutDownOwned)
    {
        var before = generation;
        try
        {
            if (shutDownOwned && connection.OwnsSession)
            {
                bool stillOwned;
                try
                {
                    stillOwned = connection.IsCurrent;
                }
                catch
                {
                    // Status unknown: a failure to read the pipe must not skip
                    // the Shutdown that balances our own Initialize.
                    stillOwned = true;
                }

                // Do not shut down a session that a reentrant operation
                // installed while the status was being queried.
                if (stillOwned && generation == before)
                {
                    connection.Client.Shutdown();
                }
            }
        }
        finally
        {
            if (!ReferenceEquals(active?.Client, connection.Client))
            {
                connection.Client.Dispose();
            }
        }
    }

    private void ShutdownAndRelease(ISteamClient steam)
    {
        try
        {
            steam.Shutdown();
        }
        finally
        {
            ReleaseUnlessActive(steam);
        }
    }

    private void ReleaseUnlessActive(ISteamClient steam)
    {
        if (!ReferenceEquals(active?.Client, steam))
        {
            steam.Dispose();
        }
    }
}
