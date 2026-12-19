using System.Runtime.InteropServices;
using System.Text;
using static SteamShim.Demo.SteamApi;

namespace SteamShim.Demo;

internal sealed record TimedTrial(uint AllowedSeconds, uint PlayedSeconds)
{
    public bool Expired => PlayedSeconds >= AllowedSeconds;
}

internal sealed record SteamData(
    uint AppId,
    int BuildId,
    string Language,
    string Player,
    string SteamId,
    bool LoggedOn,
    bool Subscribed,
    bool AppLicensed,
    bool? OwnLicense,
    TimedTrial? Trial,
    bool FamilySharing,
    bool FreeWeekend,
    bool OverlayEnabled,
    int DlcCount,
    string? DlcName,
    bool DlcLicensed,
    bool DlcInstalled
)
{
    public string LicenseStatus =>
        AppId != Product.AppId ? "wrongApp"
        : !SteamAccount.IsPlayer(SteamId) ? "invalidAccount"
        : !Subscribed || !AppLicensed ? "noLicense"
        : Trial?.Expired == true ? "trialExpired"
        : OwnLicense is null || (!OwnLicense.Value && !FamilySharing) ? "ownerMismatch"
        : "ready";
    public string DlcStatus =>
        LicenseStatus != "ready" ? "baseGameLocked"
        : !DlcLicensed ? "notLicensed"
        : !DlcInstalled ? "notInstalled"
        : "ready";
    public bool DlcUnlocked => DlcStatus == "ready";
}

internal sealed class SteamSession : IDisposable
{
    private bool initialized;
    private int pipe;
    private nint apps,
        user,
        friends,
        utils;
    private readonly LicenseMonitor licenses = new();
    private FileStream? appFile;
    private string status = "notStarted";
    public string Launch { get; private set; } = "notChecked";
    public string? Error { get; private set; }
    public SteamData? Data => licenses.Data;
    public int LicenseChecks => licenses.Checks;
    public int LicenseEvents => licenses.Events;
    public bool OverlayRequested { get; private set; }
    public bool OverlayActive { get; private set; }
    public int OverlayEvents { get; private set; }
    public string Status => licenses.Failure ?? Data?.LicenseStatus ?? status;
    public bool Playable => Status == "ready";
    public bool DlcUnlocked => Data?.DlcUnlocked == true;
    internal bool SteamReady =>
        initialized && pipe != 0 && apps != 0 && user != 0 && friends != 0 && utils != 0;
    internal int Pipe => pipe;
    internal nint Apps => apps;
    internal nint User => user;
    internal nint Friends => friends;
    internal nint Utils => utils;

    // Test seam: lets native probe fixtures supply real interface wrappers
    // without starting Steam. Production code never calls this.
    internal void SetInterfacesForTesting(nint apps, nint user, nint friends, nint utils)
    {
        this.apps = apps;
        this.user = user;
        this.friends = friends;
        this.utils = utils;
    }

    public void Start(Integrity integrity, bool probe)
    {
        if (!integrity.Passed)
        {
            status = "integrityFailed";
            return;
        }

        // Never relaunch Spacewar by mistake, or allow the test file in a partner build.
        bool sample = Product.AppId == 480;
        if (!ValidateAppFile(sample))
        {
            status = "invalidAppFile";
            return;
        }

        try
        {
            SteamApi.Bind();
            if (probe && !sample)
                Launch = "probeNoRestart";
            else if (SteamAPI_RestartAppIfNecessary(Product.AppId) != 0)
            {
                Launch = "restartRequested";
                status = "restartRequested";
                return;
            }
            else
                Launch = sample ? "developmentFile" : "steam";

            Span<byte> message = stackalloc byte[1024];
            int result = SteamAPI_InitFlat(message);
            if (result != 0)
            {
                status = "steamUnavailable";
                Error = $"{result} {ReadUtf8(message)}".Trim();
                return;
            }

            initialized = true;
            SteamAPI_ManualDispatch_Init();
            pipe = SteamAPI_GetHSteamPipe();
            apps = SteamAPI_SteamApps_v009();
            user = SteamAPI_SteamUser_v023();
            friends = SteamAPI_SteamFriends_v018();
            utils = SteamAPI_SteamUtils_v011();
            if (pipe == 0 || apps == 0 || user == 0 || friends == 0 || utils == 0)
            {
                licenses.Stop("apiLoadFailed");
                Error = "Steamworks interface unavailable";
                return;
            }
            Update();
            // Steam often populates DLC metadata shortly after initialization.
            if (probe && Data is { DlcCount: 0 })
            {
                var until = Environment.TickCount64 + 1100;
                while (Environment.TickCount64 < until && Data is { DlcCount: 0 })
                {
                    Thread.Sleep(25);
                    Update();
                }
            }
        }
        catch (Exception ex)
            when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            licenses.Stop("apiLoadFailed");
            Error = ex.Message;
        }
    }

    public void Update()
    {
        if (!initialized || licenses.Failure != null)
            return;

        SteamAPI_ManualDispatch_RunFrame(pipe);
        while (SteamAPI_ManualDispatch_GetNextCallback(pipe, out var callback) != 0)
        {
            try
            {
                if (callback.Id == 331 && callback.Size >= 1 && callback.Data != 0) // GameOverlayActivated_t
                {
                    OverlayActive = Marshal.ReadByte(callback.Data) != 0;
                    OverlayEvents++;
                }
                licenses.OnCallback(callback.Id);
                if (licenses.Failure != null)
                {
                    OverlayActive = false;
                    return;
                }
            }
            finally
            {
                SteamAPI_ManualDispatch_FreeLastCallback(pipe);
            }
        }
        long now = Environment.TickCount64;
        if (!licenses.Due(now))
            return;

        licenses.Refresh(ReadLicense(), now);
        if (licenses.Failure != null)
            OverlayActive = false;
    }

    public void HaltIntegrity() => licenses.Stop("integrityFailed");

    private SteamData ReadLicense()
    {
        int count = SteamAPI_ISteamApps_GetDLCCount(apps);
        Span<byte> name = stackalloc byte[256];
        string? dlcName = null;
        for (int i = 0; i < count; i++)
        {
            if (
                SteamAPI_ISteamApps_BGetDLCDataByIndex(apps, i, out uint id, out _, name, name.Length) != 0
                && id == Product.DlcId
            )
            {
                dlcName = ReadUtf8(name);
                break;
            }
        }

        ulong account = SteamAPI_ISteamUser_GetSteamID(user);
        ulong owner = SteamAPI_ISteamApps_GetAppOwner(apps);
        bool timed = SteamAPI_ISteamApps_BIsTimedTrial(apps, out uint allowed, out uint played) != 0;
        return new(
            SteamAPI_ISteamUtils_GetAppID(utils),
            SteamAPI_ISteamApps_GetAppBuildId(apps),
            Marshal.PtrToStringUTF8(SteamAPI_ISteamApps_GetCurrentGameLanguage(apps)) ?? "",
            Marshal.PtrToStringUTF8(SteamAPI_ISteamFriends_GetPersonaName(friends)) ?? "",
            account.ToString(),
            SteamAPI_ISteamUser_BLoggedOn(user) != 0,
            SteamAPI_ISteamApps_BIsSubscribed(apps) != 0,
            SteamAPI_ISteamApps_BIsSubscribedApp(apps, Product.AppId) != 0,
            SteamAccount.IsOwner(account, owner),
            timed ? new TimedTrial(allowed, played) : null,
            SteamAPI_ISteamApps_BIsSubscribedFromFamilySharing(apps) != 0,
            SteamAPI_ISteamApps_BIsSubscribedFromFreeWeekend(apps) != 0,
            SteamAPI_ISteamUtils_IsOverlayEnabled(utils) != 0,
            count,
            dlcName,
            SteamAPI_ISteamApps_BIsSubscribedApp(apps, Product.DlcId) != 0,
            SteamAPI_ISteamApps_BIsDlcInstalled(apps, Product.DlcId) != 0
        );
    }

    private bool ValidateAppFile(bool sample)
    {
        try
        {
            appFile = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "steam_appid.txt"));
            if (!sample || appFile.Length is < 3 or > 5)
                return false;
            // Validate the same bytes the native client reads, without BOM or encoding conversion.
            Span<byte> bytes = stackalloc byte[(int)appFile.Length];
            appFile.ReadExactly(bytes);
            return bytes.SequenceEqual("480"u8)
                || bytes.SequenceEqual("480\n"u8)
                || bytes.SequenceEqual("480\r\n"u8);
        }
        catch (FileNotFoundException)
        {
            return !sample;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
            return false;
        }
    }

    public void OpenFriends()
    {
        if (Data?.OverlayEnabled == true && !OverlayActive)
        {
            SteamAPI_ISteamFriends_ActivateGameOverlay(friends, "Friends");
            OverlayRequested = true;
        }
    }

    static string ReadUtf8(ReadOnlySpan<byte> buffer)
    {
        int end = buffer.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? buffer : buffer[..end]);
    }

    public void Dispose()
    {
        if (initialized)
            SteamAPI_Shutdown();
        appFile?.Dispose();
    }
}
