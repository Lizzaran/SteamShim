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
    const char *names[] = {"SteamOverlay_CheckInstallation", "SteamOverlay_Initialize",
                           "SteamOverlay_IsEnabled", "SteamOverlay_Shutdown",
                           "SteamOverlay_StartRenderer", "SteamOverlay_GetLastError"};
    if (!overlay)
        return 5;
    for (WORD i = 0; i < ARRAYSIZE(names); ++i)
    {
        if (!GetProcAddress(overlay, names[i]))
            return 6;
    }

    const int initial = SteamOverlay_IsEnabled();
    const int installation = SteamOverlay_CheckInstallation();
    const int renderer = SteamOverlay_StartRenderer();
    const int initialized = SteamOverlay_Initialize();
    char diagnostic[256];
    const int needed = SteamOverlay_GetLastError(NULL, 0);
    if (needed <= 1 || SteamOverlay_GetLastError(diagnostic, sizeof(diagnostic)) != needed ||
        !strstr(diagnostic, "Initialize"))
        return 11;
    const int after = SteamOverlay_IsEnabled();
    const int shutdown = SteamOverlay_Shutdown();
    const int repeated = SteamOverlay_Shutdown();

    printf("initial=%d installation=%d renderer=%d initialize=%d after=%d shutdown=%d repeated=%d\n",
           initial, installation, renderer, initialized, after, shutdown, repeated);
    if (initial != SteamOverlay_NotInitialized || after != SteamOverlay_NotInitialized)
        return 1;
    if (installation < SteamOverlay_RegistryAccessDenied || installation > SteamOverlay_Ok)
        return 2;
    if (initialized != SteamOverlay_ApiNotLoaded)
        return 3;
    if (shutdown != SteamOverlay_Ok || repeated != SteamOverlay_Ok)
        return 4;

    if (installation == SteamOverlay_Ok)
    {
        HMODULE loaded = GetModuleHandleW(L"GameOverlayRenderer64.dll");
        if (!loaded)
            return 7;
        if (renderer != SteamOverlay_Ok ||
            SteamOverlay_StartRenderer() != SteamOverlay_Ok ||
            loaded != GetModuleHandleW(L"GameOverlayRenderer64.dll"))
            return 8;
        puts("PASS: explicit renderer load, repeated starts");
    }
    else
        puts("SKIP: renderer unavailable");
    puts("PASS: native Windows x64 API (host-driven, name resolution)");
    return 0;
}
