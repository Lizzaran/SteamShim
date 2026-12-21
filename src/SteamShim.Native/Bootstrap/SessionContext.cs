namespace SteamShim;

public static unsafe partial class Native
{
    // Pipe/user context of the last connection ( the ConnectToGlobalUser stub
    // sets both ). The CreateInterface factory of the real client does NOT
    // serve sub-interfaces ( SteamFriends017, SteamInput006, ... ) - they live
    // per pipe/user. Our CreateInterface fallback resolves such requests
    // through the already connected user and serves the wrapped result.
    private static int lastSteamPipe;
    private static int lastSteamUser;

    internal static int LastSteamPipe
    {
        get => Volatile.Read(ref lastSteamPipe);
        set => Volatile.Write(ref lastSteamPipe, value);
    }

    // The generated ConnectToGlobalUser adapter sets LastSteamPipe and then
    // LastSteamUser. Observing the user-handle assignment therefore sees the
    // complete handshake with both handles; the decision lives in Core.
    internal static int LastSteamUser
    {
        get => Volatile.Read(ref lastSteamUser);
        set
        {
            Volatile.Write(ref lastSteamUser, value);
            var runtime = Runtime;
            if (runtime != null)
            {
                runtime.Connection.Observe("ConnectToGlobalUser", LastSteamPipe, value);
            }
        }
    }

    // Steam_Shutdown drops the session context; that reset is not a failed
    // connection attempt and must not raise the connection-failure event.
    internal static void ClearSteamConnection()
    {
        Volatile.Write(ref lastSteamPipe, 0);
        Volatile.Write(ref lastSteamUser, 0);
    }

    // The most recently wrapped catalog client ( ISteamClient023 family ): its
    // table carries the GetISteam* wrap chain through which the fallback
    // resolves.
    internal static nint LastWrappedClient;
}
