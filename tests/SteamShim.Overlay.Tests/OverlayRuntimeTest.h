#pragma once
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include "SteamShim.Overlay.h"

// The release Overlay image hides its export names and resolves by ordinal.
// These test helpers load the DLL from the application folder and bind the
// seven API entries through their pinned ordinals; the function-pointer
// variable names keep the C test call sites unchanged.
static HMODULE overlayRuntimeModule;
static OverlayRuntime_CheckInstallationFn OverlayRuntime_CheckInstallation;
static OverlayRuntime_GetLastErrorFn OverlayRuntime_GetLastError;
static OverlayRuntime_InitializeFn OverlayRuntime_Initialize;
static OverlayRuntime_IsEnabledFn OverlayRuntime_IsEnabled;
static OverlayRuntime_SetAuthenticatedClientFn OverlayRuntime_SetAuthenticatedClient;
static OverlayRuntime_ShutdownFn OverlayRuntime_Shutdown;
static OverlayRuntime_StartRendererFn OverlayRuntime_StartRenderer;

static int OverlayRuntimeLoad(void)
{
    overlayRuntimeModule = LoadLibraryW(L"SteamShim.Overlay.dll");
    if (!overlayRuntimeModule)
        return 0;
#define OVERLAY_RUNTIME_RESOLVE(field, type, ordinal)                                          \
    do                                                                                         \
    {                                                                                          \
        field = (type)(void *)GetProcAddress(                                                  \
            overlayRuntimeModule, (LPCSTR)(uintptr_t)(ordinal)                                 \
        );                                                                                     \
        if (!field)                                                                            \
            return 0;                                                                          \
    } while (0)
    OVERLAY_RUNTIME_RESOLVE(
        OverlayRuntime_CheckInstallation,
        OverlayRuntime_CheckInstallationFn,
        OVERLAY_RUNTIME_ORDINAL_CHECK_INSTALLATION
    );
    OVERLAY_RUNTIME_RESOLVE(
        OverlayRuntime_GetLastError,
        OverlayRuntime_GetLastErrorFn,
        OVERLAY_RUNTIME_ORDINAL_GET_LAST_ERROR
    );
    OVERLAY_RUNTIME_RESOLVE(
        OverlayRuntime_Initialize,
        OverlayRuntime_InitializeFn,
        OVERLAY_RUNTIME_ORDINAL_INITIALIZE
    );
    OVERLAY_RUNTIME_RESOLVE(
        OverlayRuntime_IsEnabled,
        OverlayRuntime_IsEnabledFn,
        OVERLAY_RUNTIME_ORDINAL_IS_ENABLED
    );
    OVERLAY_RUNTIME_RESOLVE(
        OverlayRuntime_SetAuthenticatedClient,
        OverlayRuntime_SetAuthenticatedClientFn,
        OVERLAY_RUNTIME_ORDINAL_SET_AUTHENTICATED_CLIENT
    );
    OVERLAY_RUNTIME_RESOLVE(
        OverlayRuntime_Shutdown,
        OverlayRuntime_ShutdownFn,
        OVERLAY_RUNTIME_ORDINAL_SHUTDOWN
    );
    OVERLAY_RUNTIME_RESOLVE(
        OverlayRuntime_StartRenderer,
        OverlayRuntime_StartRendererFn,
        OVERLAY_RUNTIME_ORDINAL_START_RENDERER
    );
#undef OVERLAY_RUNTIME_RESOLVE
    return 1;
}
