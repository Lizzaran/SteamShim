namespace SteamShim;

public static unsafe partial class Native
{
    // Pipe/user context of the last connection ( the ConnectToGlobalUser stub
    // sets both ). The CreateInterface factory of the real client does NOT
    // serve sub-interfaces ( SteamFriends017, SteamInput006, ... ) - they live
    // per pipe/user. Our CreateInterface fallback resolves such requests
    // through the already connected user and serves the wrapped result.
    internal static int LastSteamPipe;
    internal static int LastSteamUser;

    // The most recently wrapped catalog client ( ISteamClient023 family ): its
    // table carries the GetISteam* wrap chain through which the fallback
    // resolves.
    internal static nint LastWrappedClient;
}
