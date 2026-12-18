#include "SteamShim.Overlay.h"
#include <stdio.h>
#include <string.h>
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

// Raw C consumer of the overlay ABI, run in a clean process without a
// Steamworks session. The overlay is HOST-DRIVEN: the host ( SteamShim's
// OverlayHost ) calls the exports explicitly after loading - the historical
// load-time self-start of the original drop-in library was removed together
// with the C++ startup object and the stable ordinals.
int main(void)
{
    HMODULE overlay = GetModuleHandleW(L"SteamShim.Overlay.dll");
    const char *names[] = {"SteamShimOverlay_CheckInstallation", "SteamShimOverlay_Initialize",
                           "SteamShimOverlay_IsEnabled", "SteamShimOverlay_Shutdown",
                           "SteamShimOverlay_StartRenderer",
                           "SteamShimOverlay_SetAuthenticatedClient",
                           "SteamShimOverlay_GetLastError"};
    if (!overlay)
        return 5;
    for (WORD i = 0; i < ARRAYSIZE(names); ++i)
    {
        if (!GetProcAddress(overlay, names[i]))
            return 6;
    }

    static const char probeClientPath[] = "C:\\Steam\\steamclient64.dll";
    if (SteamShimOverlay_SetAuthenticatedClient(
            probeClientPath, (int32_t)(sizeof(probeClientPath) - 1)) != SteamShimOverlay_Ok)
        return 12;
    if (SteamShimOverlay_SetAuthenticatedClient(NULL, 1) != SteamShimOverlay_ClientPathInvalid)
        return 13;
    if (SteamShimOverlay_SetAuthenticatedClient(NULL, 0) != SteamShimOverlay_Ok)
        return 14;

    const int initial = SteamShimOverlay_IsEnabled();
    const int installation = SteamShimOverlay_CheckInstallation();
    const int renderer = SteamShimOverlay_StartRenderer();
    const int initialized = SteamShimOverlay_Initialize();
    char diagnostic[256];
    const int needed = SteamShimOverlay_GetLastError(NULL, 0);
    if (needed <= 1 || SteamShimOverlay_GetLastError(diagnostic, sizeof(diagnostic)) != needed ||
        !strstr(diagnostic, "Initialize"))
        return 11;
    const int after = SteamShimOverlay_IsEnabled();
    const int shutdown = SteamShimOverlay_Shutdown();
    const int repeated = SteamShimOverlay_Shutdown();

    printf("initial=%d installation=%d renderer=%d initialize=%d after=%d shutdown=%d repeated=%d\n",
           initial, installation, renderer, initialized, after, shutdown, repeated);
    if (initial != SteamShimOverlay_NotInitialized || after != SteamShimOverlay_NotInitialized)
        return 1;
    if (installation < SteamShimOverlay_RegistryAccessDenied || installation > SteamShimOverlay_Ok)
        return 2;
    if (initialized != SteamShimOverlay_ApiNotLoaded)
        return 3;
    if (shutdown != SteamShimOverlay_Ok || repeated != SteamShimOverlay_Ok)
        return 4;

    if (installation == SteamShimOverlay_Ok)
    {
        HMODULE loaded = GetModuleHandleW(L"GameOverlayRenderer64.dll");
        if (!loaded)
            return 7;
        if (renderer != SteamShimOverlay_Ok ||
            SteamShimOverlay_StartRenderer() != SteamShimOverlay_Ok ||
            loaded != GetModuleHandleW(L"GameOverlayRenderer64.dll"))
            return 8;
        puts("PASS: explicit renderer load, repeated starts");
    }
    else
        puts("SKIP: renderer unavailable");
    puts("PASS: native Windows x64 API (host-driven, name resolution)");
    return 0;
}
