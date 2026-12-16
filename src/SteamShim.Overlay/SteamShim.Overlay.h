#pragma once
#include <stdint.h>

#ifdef __cplusplus
extern "C"
{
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

    // Loading the DLL schedules the renderer automatically. This optional call
    // returns the result synchronously and can retry a failed start.
    int32_t SteamShimOverlay_StartRenderer(void);
    int32_t SteamShimOverlay_CheckInstallation(void);
    int32_t SteamShimOverlay_Initialize(void);
    // 1 = ready, 0 = unavailable or still starting, negative = error.
    int32_t SteamShimOverlay_IsEnabled(void);
    int32_t SteamShimOverlay_Shutdown(void);

    // UTF-8 diagnostic for the calling thread's last operation. Returns the
    // required capacity INCLUDING the null terminator (1 when no error).
    // Use (NULL, 0) to query size. Short buffers receive a terminated, complete
    // UTF-8 prefix. Returns -1 for invalid arguments. Reading preserves the error.
    int32_t SteamShimOverlay_GetLastError(char *buffer, int32_t capacity);

#ifdef __cplusplus
}
#endif
