/* Local Steamworks-shaped fixture. It never loads Steam or uses the network. */
#include <stdint.h>

static int current_pipe = 17;

__declspec(dllexport) int SteamAPI_GetHSteamPipe(void)
{
    return current_pipe;
}

__declspec(dllexport) void Fixture_SetPipe(int pipe)
{
    current_pipe = pipe;
}

#ifndef OMIT_UTILITIES
__declspec(dllexport) void *SteamAPI_SteamUtils_v011(void)
{
    return (void *)(uintptr_t)0x1234;
}

__declspec(dllexport) unsigned char SteamAPI_ISteamUtils_IsOverlayEnabled(void *self)
{
    return self == (void *)(uintptr_t)0x1234;
}
#endif
