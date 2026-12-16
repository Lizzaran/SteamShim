using System.Runtime.InteropServices;

namespace SteamShim.Demo;

// Steamworks SDK 1.65 flat API on Windows x86/x64. C++ bool is one byte.
internal static partial class SteamApi
{
#if DEMO_X86
    internal const string Library = "steam_api.dll";
#else
    internal const string Library = "steam_api64.dll";
#endif

    // Load the checked file by its full path. The import resolver lives for the process lifetime.
    private static readonly Lazy<nint> Handle = new(() =>
    {
        var handle = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, Library));
        NativeLibrary.SetDllImportResolver(typeof(SteamApi).Assembly, (name, _, _) =>
            name == Library ? handle : 0
        );
        return handle;
    });

    internal static void Bind() => _ = Handle.Value;

    [StructLayout(LayoutKind.Sequential)]
    internal struct CallbackMessage
    {
        public int User;
        public int Id;
        public nint Data;
        public int Size;
    }

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_RestartAppIfNecessary(uint appId);

    [LibraryImport(Library)]
    internal static partial int SteamAPI_InitFlat(Span<byte> error);

    [LibraryImport(Library)]
    internal static partial void SteamAPI_Shutdown();

    [LibraryImport(Library)]
    internal static partial void SteamAPI_ManualDispatch_Init();

    [LibraryImport(Library)]
    internal static partial int SteamAPI_GetHSteamPipe();

    [LibraryImport(Library)]
    internal static partial void SteamAPI_ManualDispatch_RunFrame(int pipe);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ManualDispatch_GetNextCallback(
        int pipe,
        out CallbackMessage message
    );

    [LibraryImport(Library)]
    internal static partial void SteamAPI_ManualDispatch_FreeLastCallback(int pipe);

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_SteamApps_v009();

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_SteamUser_v023();

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_SteamFriends_v018();

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_SteamUtils_v011();

    [LibraryImport(Library)]
    internal static partial uint SteamAPI_ISteamUtils_GetAppID(nint utils);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamUtils_IsOverlayEnabled(nint utils);

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamUser_GetSteamID(nint user);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamUser_BLoggedOn(nint user);

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_ISteamFriends_GetPersonaName(nint friends);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void SteamAPI_ISteamFriends_ActivateGameOverlay(nint friends, string dialog);

    [LibraryImport(Library)]
    internal static partial int SteamAPI_ISteamApps_GetAppBuildId(nint apps);

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamApps_GetAppOwner(nint apps);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamApps_BIsTimedTrial(
        nint apps,
        out uint allowed,
        out uint played
    );

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_ISteamApps_GetCurrentGameLanguage(nint apps);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamApps_BIsSubscribed(nint apps);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamApps_BIsSubscribedApp(nint apps, uint appId);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamApps_BIsSubscribedFromFamilySharing(nint apps);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamApps_BIsSubscribedFromFreeWeekend(nint apps);

    [LibraryImport(Library)]
    internal static partial int SteamAPI_ISteamApps_GetDLCCount(nint apps);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamApps_BGetDLCDataByIndex(
        nint apps,
        int index,
        out uint id,
        out byte available,
        Span<byte> name,
        int capacity
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamApps_BIsDlcInstalled(nint apps, uint appId);

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_SteamRemoteStorage_v016();

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamRemoteStorage_FileWrite(
        nint self,
        string file,
        nint data,
        int length
    );

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SteamAPI_ISteamRemoteStorage_FileRead(
        nint self,
        string file,
        nint buffer,
        int length
    );

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong SteamAPI_ISteamRemoteStorage_FileWriteAsync(
        nint self,
        string file,
        nint data,
        uint length
    );

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong SteamAPI_ISteamRemoteStorage_FileReadAsync(
        nint self,
        string file,
        uint offset,
        uint length
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamRemoteStorage_FileReadAsyncComplete(
        nint self,
        ulong handle,
        nint buffer,
        uint length
    );

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamRemoteStorage_FileExists(nint self, string file);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamRemoteStorage_FilePersisted(nint self, string file);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamRemoteStorage_FileDelete(nint self, string file);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong SteamAPI_ISteamRemoteStorage_FileWriteStreamOpen(nint self, string file);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamRemoteStorage_FileWriteStreamWriteChunk(
        nint self,
        ulong handle,
        nint data,
        int length
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamRemoteStorage_FileWriteStreamClose(nint self, ulong handle);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SteamAPI_ISteamRemoteStorage_GetFileSize(nint self, string file);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial long SteamAPI_ISteamRemoteStorage_GetFileTimestamp(nint self, string file);

    [LibraryImport(Library)]
    internal static partial int SteamAPI_ISteamRemoteStorage_GetFileCount(nint self);

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_ISteamRemoteStorage_GetFileNameAndSize(
        nint self,
        int index,
        out int size
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamRemoteStorage_GetQuota(
        nint self,
        out ulong total,
        out ulong available
    );

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_SteamUserStats_v013();

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamUserStats_GetStatInt32(nint self, string name, out int data);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamUserStats_GetStatFloat(
        nint self,
        string name,
        out float data
    );

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamUserStats_SetStatInt32(nint self, string name, int data);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamUserStats_SetStatFloat(nint self, string name, float data);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamUserStats_GetAchievement(
        nint self,
        string name,
        out byte achieved
    );

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamUserStats_SetAchievement(nint self, string name);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamUserStats_ClearAchievement(nint self, string name);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamUserStats_GetAchievementAndUnlockTime(
        nint self,
        string name,
        out byte achieved,
        out uint unlockTime
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamUserStats_StoreStats(nint self);

    [LibraryImport(Library)]
    internal static partial uint SteamAPI_ISteamUserStats_GetNumAchievements(nint self);

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_ISteamUserStats_GetAchievementName(nint self, uint index);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint SteamAPI_ISteamUserStats_GetAchievementDisplayAttribute(
        nint self,
        string name,
        string key
    );

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong SteamAPI_ISteamUserStats_FindOrCreateLeaderboard(
        nint self,
        string name,
        int sortMethod,
        int displayType
    );

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong SteamAPI_ISteamUserStats_FindLeaderboard(nint self, string name);

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_ISteamUserStats_GetLeaderboardName(nint self, ulong leaderboard);

    [LibraryImport(Library)]
    internal static partial int SteamAPI_ISteamUserStats_GetLeaderboardSortMethod(
        nint self,
        ulong leaderboard
    );

    [LibraryImport(Library)]
    internal static partial int SteamAPI_ISteamUserStats_GetLeaderboardDisplayType(
        nint self,
        ulong leaderboard
    );

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamUserStats_DownloadLeaderboardEntries(
        nint self,
        ulong leaderboard,
        int request,
        int rangeStart,
        int rangeEnd
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamUserStats_GetDownloadedLeaderboardEntry(
        nint self,
        ulong entries,
        int index,
        nint entry,
        nint details,
        int maxDetails
    );

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamUserStats_UploadLeaderboardScore(
        nint self,
        ulong leaderboard,
        int method,
        int score,
        nint details,
        int detailCount
    );

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamUserStats_AttachLeaderboardUGC(
        nint self,
        ulong leaderboard,
        ulong ugc
    );

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamUserStats_RequestUserStats(nint self, ulong steamId);

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_SteamUGC_v021();

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamUGC_CreateQueryAllUGCRequestPage(
        nint self,
        int queryType,
        int matchingType,
        uint creatorAppId,
        uint consumerAppId,
        uint page
    );

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamUGC_CreateQueryUGCDetailsRequest(
        nint self,
        nint ids,
        uint count
    );

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamUGC_SendQueryUGCRequest(nint self, ulong handle);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamUGC_GetQueryUGCResult(
        nint self,
        ulong handle,
        uint index,
        nint details
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamUGC_ReleaseQueryUGCRequest(nint self, ulong handle);

    [LibraryImport(Library)]
    internal static partial uint SteamAPI_ISteamUGC_GetNumSubscribedItems(
        nint self,
        byte includeLocallyDisabled
    );

    [LibraryImport(Library)]
    internal static partial uint SteamAPI_ISteamUGC_GetSubscribedItems(
        nint self,
        nint ids,
        uint maxEntries,
        byte includeLocallyDisabled
    );

    [LibraryImport(Library)]
    internal static partial uint SteamAPI_ISteamUGC_GetItemState(nint self, ulong fileId);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamUGC_GetItemInstallInfo(
        nint self,
        ulong fileId,
        nint sizeOnDisk,
        nint folder,
        uint folderSize,
        nint timestamp
    );

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamUGC_RequestUGCDetails(
        nint self,
        ulong fileId,
        uint maxAgeSeconds
    );

    [LibraryImport(Library)]
    internal static partial nint SteamAPI_SteamInventory_v003();

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamInventory_GetItemDefinitionIDs(
        nint self,
        nint ids,
        nint count
    );

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamInventory_GetItemDefinitionProperty(
        nint self,
        int definitionId,
        string property,
        nint value,
        nint size
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamInventory_GetAllItems(nint self, out int resultHandle);

    [LibraryImport(Library)]
    internal static partial int SteamAPI_ISteamInventory_GetResultStatus(nint self, int resultHandle);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamInventory_GetResultItems(
        nint self,
        int resultHandle,
        nint items,
        nint count
    );

    [LibraryImport(Library)]
    internal static partial uint SteamAPI_ISteamInventory_GetResultTimestamp(nint self, int resultHandle);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamInventory_CheckResultSteamID(
        nint self,
        int resultHandle,
        ulong steamId
    );

    [LibraryImport(Library)]
    internal static partial void SteamAPI_ISteamInventory_DestroyResult(nint self, int resultHandle);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamInventory_SerializeResult(
        nint self,
        int resultHandle,
        nint buffer,
        nint size
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamInventory_DeserializeResult(
        nint self,
        out int resultHandle,
        nint buffer,
        uint size,
        byte reserved
    );

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamInventory_StartUpdateProperties(nint self);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte SteamAPI_ISteamInventory_SetPropertyString(
        nint self,
        ulong handle,
        ulong itemId,
        string propertyName,
        string propertyValue
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamInventory_SubmitUpdateProperties(
        nint self,
        ulong handle,
        out int resultHandle
    );

    [LibraryImport(Library)]
    internal static partial uint SteamAPI_ISteamInventory_GetNumItemsWithPrices(nint self);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamInventory_GetItemPrice(
        nint self,
        int definitionId,
        out ulong currentPrice,
        out ulong basePrice
    );

    [LibraryImport(Library)]
    internal static partial ulong SteamAPI_ISteamInventory_RequestPrices(nint self);

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ISteamUtils_IsAPICallCompleted(
        nint utils,
        ulong handle,
        out byte failed
    );

    [LibraryImport(Library)]
    internal static partial byte SteamAPI_ManualDispatch_GetAPICallResult(
        int pipe,
        ulong handle,
        nint buffer,
        int size,
        int expected,
        out byte failed
    );

    [LibraryImport(Library)]
    internal static partial uint SteamAPI_ISteamUser_GetAuthSessionTicket(
        nint user,
        nint ticket,
        int maxTicket,
        out uint size,
        nint identity
    );

    [LibraryImport(Library)]
    internal static partial void SteamAPI_ISteamUser_CancelAuthTicket(nint user, uint handle);
}
