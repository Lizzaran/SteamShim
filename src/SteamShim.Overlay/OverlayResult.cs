namespace SteamShim.Overlay;

// Keep the values synchronized with the public C header.
internal enum OverlayResult
{
    Ok = 0,
    Enabled = 1,
    SteamNotRunning = -1,
    ClientPathMissing = -2,
    ClientPathInvalid = -3,
    RendererMissing = -4,
    RegistryAccessDenied = -5,
    ApiNotLoaded = -6,
    IncompatibleApi = -7,
    InitializationFailed = -8,
    NotInitialized = -9,
    UtilitiesUnavailable = -10,
    UnexpectedError = -11,
}
