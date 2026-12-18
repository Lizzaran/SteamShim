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
#define OVERLAY_RUNTIME_CALL __cdecl
#else
#define OVERLAY_RUNTIME_CALL
#endif

    // Release images expose this host API by ORDINAL ONLY: the PE export-name
    // table contains no overlay names. Resolve an entry from the loaded module
    // with GetProcAddress(module, (LPCSTR)OVERLAY_RUNTIME_ORDINAL_*) and cast it
    // to the matching OverlayRuntime_*Fn type below. tools/internal/
    // finalize_overlay.py removes the names and pins these ordinals; the raw
    // NativeAOT publish used by local tests keeps the neutral OverlayRuntime_*
    // entry names as well.
    #define OVERLAY_RUNTIME_ORDINAL_CHECK_INSTALLATION 1
    #define OVERLAY_RUNTIME_ORDINAL_GET_LAST_ERROR 2
    #define OVERLAY_RUNTIME_ORDINAL_INITIALIZE 3
    #define OVERLAY_RUNTIME_ORDINAL_IS_ENABLED 4
    #define OVERLAY_RUNTIME_ORDINAL_SET_AUTHENTICATED_CLIENT 5
    #define OVERLAY_RUNTIME_ORDINAL_SHUTDOWN 6
    #define OVERLAY_RUNTIME_ORDINAL_START_RENDERER 7

    enum OverlayRuntimeResult
    {
        OverlayRuntime_Ok = 0,
        OverlayRuntime_Enabled = 1,
        OverlayRuntime_SteamNotRunning = -1,
        OverlayRuntime_ClientPathMissing = -2,
        OverlayRuntime_ClientPathInvalid = -3,
        OverlayRuntime_RendererMissing = -4,
        OverlayRuntime_RegistryAccessDenied = -5,
        OverlayRuntime_ApiNotLoaded = -6,
        OverlayRuntime_IncompatibleApi = -7,
        OverlayRuntime_InitializationFailed = -8,
        OverlayRuntime_NotInitialized = -9,
        OverlayRuntime_UtilitiesUnavailable = -10,
        OverlayRuntime_UnexpectedError = -11
    };

    // Host-driven contract: loading the DLL does not start anything and no
    // export runs at load time. The host calls StartRenderer explicitly
    // (outside the Windows loader lock) to load the renderer; StartRenderer
    // never creates a Steam session.
    //
    // Initialize attaches to the game-owned Steam session when that session
    // already has an active pipe. If no active pipe exists it may open an
    // overlay-owned session through SteamAPI_InitFlat (or the legacy
    // SteamAPI_Init/InitSafe exports); OverlayRuntime_Shutdown then closes
    // that owned session, while a game-owned session is only detached.
    // Call Initialize only after the game owns a session when the overlay
    // must not initialize Steam itself.
    //
    // IsEnabled may attach to an already active game session for a status
    // read, but never initializes Steam.
    typedef int32_t (OVERLAY_RUNTIME_CALL *OverlayRuntime_StartRendererFn)(void);
    typedef int32_t (OVERLAY_RUNTIME_CALL *OverlayRuntime_CheckInstallationFn)(void);
    typedef int32_t (OVERLAY_RUNTIME_CALL *OverlayRuntime_InitializeFn)(void);
    // 1 = ready, 0 = unavailable or still starting, negative = error.
    typedef int32_t (OVERLAY_RUNTIME_CALL *OverlayRuntime_IsEnabledFn)(void);
    typedef int32_t (OVERLAY_RUNTIME_CALL *OverlayRuntime_ShutdownFn)(void);

    // Explicit in-process channel for the authenticated original-client path
    // that Native resolved and loaded. The path is UTF-8: length is the byte
    // count ( at most 98304 bytes ), no terminator is required, and a path
    // must be a drive-qualified local absolute path ( a leading \\?\ prefix is
    // accepted ). Passing a NULL path with length 0 clears the channel.
    // Returns OverlayRuntime_Ok on success or OverlayRuntime_ClientPathInvalid
    // for invalid input; a rejected update keeps the previous value.
    typedef int32_t (OVERLAY_RUNTIME_CALL *OverlayRuntime_SetAuthenticatedClientFn)(
        const char *path,
        int32_t length
    );

    // UTF-8 diagnostic for the calling thread's last operation. Returns the
    // required capacity INCLUDING the null terminator (1 when no error).
    // Use (NULL, 0) to query size. Short buffers receive a terminated, complete
    // UTF-8 prefix. Returns -1 for invalid arguments. Reading preserves the error.
    typedef int32_t (OVERLAY_RUNTIME_CALL *OverlayRuntime_GetLastErrorFn)(
        char *buffer,
        int32_t capacity
    );

#ifdef __cplusplus
}
#endif
