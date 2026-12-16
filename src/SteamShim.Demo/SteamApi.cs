using System.Runtime.InteropServices;

namespace SteamShim.Demo;

// Steamworks SDK 1.65 flat API on Windows x64. C++ bool is one byte.
internal static partial class SteamApi
{
    const string Library = "steam_api64.dll";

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
}
