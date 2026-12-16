// Compile only with MSVC /Zs /I<SDK/public/steam> for x86 and x64 (UGC021).
#include <stddef.h>
#include "isteaminventory.h"
#include "isteamuserstats.h"
#include "isteamugc.h"

// CSteamID is declared inside its own pack(1) region.
static_assert(alignof(CSteamID) == 1);
static_assert(sizeof(SteamInventoryEligiblePromoItemDefIDs_t) == 20);
static_assert(offsetof(SteamInventoryEligiblePromoItemDefIDs_t, m_steamID) == 4);
static_assert(offsetof(SteamInventoryEligiblePromoItemDefIDs_t, m_numEligiblePromoItemDefs) == 12);
static_assert(offsetof(SteamInventoryEligiblePromoItemDefIDs_t, m_bCachedData) == 16);
static_assert(sizeof(UserStatsReceived_t) == 24);
static_assert(offsetof(UserStatsReceived_t, m_steamIDUser) == 12);

static_assert(sizeof(SteamUGCDetails_t) == 0x2638);
static_assert(offsetof(SteamUGCDetails_t, m_eFileType) == 12);
static_assert(offsetof(SteamUGCDetails_t, m_nCreatorAppID) == 0x10);
static_assert(offsetof(SteamUGCDetails_t, m_nConsumerAppID) == 0x14);
static_assert(offsetof(SteamUGCDetails_t, m_ulTotalFilesSize) == 0x2630);
static_assert(sizeof(SteamUGCRequestUGCDetailsResult_t) == 0x2640);
static_assert(offsetof(SteamUGCRequestUGCDetailsResult_t, m_bCachedData) == 0x2638);
static_assert(sizeof(CallbackMsg_t) == (sizeof(void*) == 8 ? 24 : 16));
