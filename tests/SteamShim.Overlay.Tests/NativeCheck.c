#include "OverlayRuntimeTest.h"
#include <stdio.h>
#include <string.h>

// Raw C consumer of the overlay ABI, run in a clean process without a
// Steamworks session. The overlay is HOST-DRIVEN: the host ( SteamShim's
// OverlayHost ) calls the exports explicitly after loading - the historical
// load-time self-start of the original drop-in library was removed together
// with the C++ startup object and the stable ordinals.
int main(void)
{
    if (!OverlayRuntimeLoad())
        return 6;

    static const char probeClientPath[] = "C:\\Steam\\steamclient64.dll";
    if (OverlayRuntime_SetAuthenticatedClient(
            probeClientPath, (int32_t)(sizeof(probeClientPath) - 1)) != OverlayRuntime_Ok)
        return 12;
    if (OverlayRuntime_SetAuthenticatedClient(NULL, 1) != OverlayRuntime_ClientPathInvalid)
        return 13;
    if (OverlayRuntime_SetAuthenticatedClient(NULL, 0) != OverlayRuntime_Ok)
        return 14;

    const int initial = OverlayRuntime_IsEnabled();
    const int installation = OverlayRuntime_CheckInstallation();
    const int renderer = OverlayRuntime_StartRenderer();
    const int initialized = OverlayRuntime_Initialize();
    char diagnostic[256];
    const int needed = OverlayRuntime_GetLastError(NULL, 0);
    if (needed <= 1 || OverlayRuntime_GetLastError(diagnostic, sizeof(diagnostic)) != needed ||
        !strstr(diagnostic, "Initialize"))
        return 11;
    const int after = OverlayRuntime_IsEnabled();
    const int shutdown = OverlayRuntime_Shutdown();
    const int repeated = OverlayRuntime_Shutdown();

    printf("initial=%d installation=%d renderer=%d initialize=%d after=%d shutdown=%d repeated=%d\n",
           initial, installation, renderer, initialized, after, shutdown, repeated);
    if (initial != OverlayRuntime_NotInitialized || after != OverlayRuntime_NotInitialized)
        return 1;
    if (installation < OverlayRuntime_RegistryAccessDenied || installation > OverlayRuntime_Ok)
        return 2;
    if (initialized != OverlayRuntime_ApiNotLoaded)
        return 3;
    if (shutdown != OverlayRuntime_Ok || repeated != OverlayRuntime_Ok)
        return 4;

    if (installation == OverlayRuntime_Ok)
    {
        HMODULE loaded = GetModuleHandleW(L"GameOverlayRenderer64.dll");
        if (!loaded)
            return 7;
        if (renderer != OverlayRuntime_Ok ||
            OverlayRuntime_StartRenderer() != OverlayRuntime_Ok ||
            loaded != GetModuleHandleW(L"GameOverlayRenderer64.dll"))
            return 8;
        puts("PASS: explicit renderer load, repeated starts");
    }
    else
        puts("SKIP: renderer unavailable");
    puts("PASS: native Windows x64 API (host-driven, name resolution)");
    return 0;
}
