namespace SteamShim.Overlay;

internal interface ISteamClient : IDisposable
{
    // Zero indicates that there is no active Steamworks session.
    int CurrentPipe { get; }

    OverlayResult Initialize();
    OverlayResult CheckOverlay();
    void Shutdown();
}
