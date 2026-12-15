#include <windows.h>
#include <stdint.h>
#include <string.h>
struct Interface
{
    void **vtable;
};
__declspec(dllexport) void *CreateInterface(const char *version, int *code);
static unsigned char subscribed(void *self)
{
    (void)self;
    return 0;
}
static unsigned char original_bool(void *self)
{
    (void)self;
    return 1;
}
static unsigned char not_banned(void *self)
{
    (void)self;
    return 0;
}
static void *owner(void *self, uint64_t *result)
{
    (void)self;
    *result = 0x110000100001234ULL;
    return result;
}
static void *table[64];
static struct Interface apps = {table};
static uint64_t tracked;
static void track_usage(void *self, uint64_t *game, int event, const char *extra)
{
    (void)self;
    tracked = event == 7 && strcmp(extra, "hello") == 0 ? *game : 0;
    *game = 0;
}
static const char *persona(void *self)
{
    (void)self;
    return "Local mock user";
}
static void *generic(void *self, int user, int pipe, const char *version);
static void *client_table[64], *user_table[64], *friends_table[64];
static struct Interface client = {client_table}, user = {user_table}, friends = {friends_table};
static void *generic(void *self, int u, int p, const char *version)
{
    (void)self;
    if (u != 1 || p != 1)
        return 0;
    return CreateInterface(version, 0);
}
__declspec(dllexport) uint64_t MockTrackedValue(void)
{
    return tracked;
}
__declspec(dllexport) __declspec(noinline) int MockHookTarget(int value)
{
    volatile int n = value;
    return n * 3 + 13;
}
__declspec(dllexport) void *CreateInterface(const char *version, int *code)
{
    table[0] = (void *)subscribed;
    table[1] = (void *)original_bool;
    table[3] = (void *)not_banned;
    table[20] = (void *)owner;
    client_table[12] = (void *)generic;
    user_table[2] = (void *)owner;
    user_table[5] = (void *)track_usage;
    friends_table[0] = (void *)persona;
    if (strstr(version, "SteamClient"))
        return &client;
    if (strstr(version, "SteamUser"))
        return &user;
    if (strstr(version, "SteamFriends"))
        return &friends;
    if (strstr(version, "APPS") || strstr(version, "Apps"))
    {
        if (code)
            *code = 0;
        return &apps;
    }
    if (code)
        *code = 1;
    return 0;
}
__declspec(dllexport) unsigned char Steam_BConnected(int user, int pipe)
{
    return user == 17 && pipe == 23;
}
// Deliberately mixed register/stack parameters verify signature-transparent
// forwarding through the generated x64 export glue, independently of Steam.
__declspec(dllexport) uint64_t Breakpad_SteamMiniDumpInit(uint64_t a, double b, float c, uint64_t d,
                                                          uint64_t e, double f)
{
    return a + (uint64_t)(b * 100) + (uint64_t)(c * 100) + d + e + (uint64_t)(f * 100);
}
