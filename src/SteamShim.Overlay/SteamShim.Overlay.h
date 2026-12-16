#pragma once
#include <stdint.h>

#ifdef __cplusplus
extern "C"
{
#endif

    enum SteamOverlayResult
    {
        SteamOverlay_Ok = 0,
        SteamOverlay_Enabled = 1,
        SteamOverlay_SteamNotRunning = -1,
        SteamOverlay_ClientPathMissing = -2,
        SteamOverlay_ClientPathInvalid = -3,
        SteamOverlay_RendererMissing = -4,
        SteamOverlay_RegistryAccessDenied = -5,
        SteamOverlay_ApiNotLoaded = -6,
        SteamOverlay_IncompatibleApi = -7,
        SteamOverlay_InitializationFailed = -8,
        SteamOverlay_NotInitialized = -9,
        SteamOverlay_UtilitiesUnavailable = -10,
        SteamOverlay_UnexpectedError = -11
    };

    // Loading the DLL schedules the renderer automatically. This optional call
    // returns the result synchronously and can retry a failed start.
    int32_t SteamOverlay_StartRenderer(void);
    int32_t SteamOverlay_CheckInstallation(void);
    int32_t SteamOverlay_Initialize(void);
    // 1 = ready, 0 = unavailable or still starting, negative = error.
    int32_t SteamOverlay_IsEnabled(void);
    int32_t SteamOverlay_Shutdown(void);

    // UTF-8 diagnostic for the calling thread's last operation. Returns the
    // required capacity INCLUDING the null terminator (1 when no error).
    // Use (NULL, 0) to query size. Short buffers receive a terminated, complete
    // UTF-8 prefix. Returns -1 for invalid arguments. Reading preserves the error.
    int32_t SteamOverlay_GetLastError(char *buffer, int32_t capacity);

#ifdef __cplusplus
}
#endif
