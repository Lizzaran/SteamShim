#pragma once
#include <stdint.h>

#ifdef __cplusplus
extern "C"
{
#endif

    // Every export uses the C calling convention ( cdecl ) on both
    // architectures. State it explicitly so a consumer built with a different
    // default convention ( e.g. /Gz ) still calls the exports correctly.
#if defined(_MSC_VER)
#define STEAMSHIM_OVERLAY_CALL __cdecl
#else
#define STEAMSHIM_OVERLAY_CALL
#endif

    enum SteamShimOverlayResult
    {
        SteamShimOverlay_Ok = 0,
        SteamShimOverlay_Enabled = 1,
        SteamShimOverlay_SteamNotRunning = -1,
        SteamShimOverlay_ClientPathMissing = -2,
        SteamShimOverlay_ClientPathInvalid = -3,
        SteamShimOverlay_RendererMissing = -4,
        SteamShimOverlay_RegistryAccessDenied = -5,
        SteamShimOverlay_ApiNotLoaded = -6,
        SteamShimOverlay_IncompatibleApi = -7,
        SteamShimOverlay_InitializationFailed = -8,
        SteamShimOverlay_NotInitialized = -9,
        SteamShimOverlay_UtilitiesUnavailable = -10,
        SteamShimOverlay_UnexpectedError = -11
    };

    // Host-driven contract: loading the DLL does not start anything and no
    // export runs at load time. The host calls StartRenderer explicitly
    // (outside the Windows loader lock) to load the renderer; StartRenderer
    // never creates a Steam session.
    //
    // Initialize attaches to the game-owned Steam session when that session
    // already has an active pipe. If no active pipe exists it may open an
    // overlay-owned session through SteamAPI_InitFlat (or the legacy
    // SteamAPI_Init/InitSafe exports); SteamShimOverlay_Shutdown then closes
    // that owned session, while a game-owned session is only detached.
    // Call Initialize only after the game owns a session when the overlay
    // must not initialize Steam itself.
    //
    // IsEnabled may attach to an already active game session for a status
    // read, but never initializes Steam.
    int32_t STEAMSHIM_OVERLAY_CALL SteamShimOverlay_StartRenderer(void);
    int32_t STEAMSHIM_OVERLAY_CALL SteamShimOverlay_CheckInstallation(void);
    int32_t STEAMSHIM_OVERLAY_CALL SteamShimOverlay_Initialize(void);
    // 1 = ready, 0 = unavailable or still starting, negative = error.
    int32_t STEAMSHIM_OVERLAY_CALL SteamShimOverlay_IsEnabled(void);
    int32_t STEAMSHIM_OVERLAY_CALL SteamShimOverlay_Shutdown(void);

    // Explicit in-process channel for the authenticated original-client path
    // that Native resolved and loaded. The path is UTF-8: length is the byte
    // count ( at most 98304 bytes ), no terminator is required, and a path
    // must be a drive-qualified local absolute path ( a leading \\?\ prefix is
    // accepted ). Passing a NULL path with length 0 clears the channel.
    // Returns SteamShimOverlay_Ok on success or SteamShimOverlay_ClientPathInvalid
    // for invalid input; a rejected update keeps the previous value.
    int32_t STEAMSHIM_OVERLAY_CALL SteamShimOverlay_SetAuthenticatedClient(const char *path, int32_t length);

    // UTF-8 diagnostic for the calling thread's last operation. Returns the
    // required capacity INCLUDING the null terminator (1 when no error).
    // Use (NULL, 0) to query size. Short buffers receive a terminated, complete
    // UTF-8 prefix. Returns -1 for invalid arguments. Reading preserves the error.
    int32_t STEAMSHIM_OVERLAY_CALL SteamShimOverlay_GetLastError(char *buffer, int32_t capacity);

#ifdef __cplusplus
}
#endif
