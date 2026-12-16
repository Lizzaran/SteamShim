public sealed partial class DemoTests
{
    private void CheckAccess(SteamData data, string license, string dlc, string scenario)
    {
        Check(data.LicenseStatus == license, $"{scenario}: expected {license}, got {data.LicenseStatus}");
        Check(data.DlcStatus == dlc, $"{scenario}: expected {dlc}, got {data.DlcStatus}");
        Check(data.DlcUnlocked == (dlc == "ready"), $"{scenario}: inconsistent DLC access");
    }

    [TestMethod]
    public void BaseLicenseIsRequiredForBothCourses()
    {
        CheckAccess(Game, "ready", "ready", "Licensed player");
        CheckAccess(Game with { AppId = 0 }, "wrongApp", "baseGameLocked", "Wrong app");
        CheckAccess(Game with { Subscribed = false }, "noLicense", "baseGameLocked", "No subscription");
        CheckAccess(Game with { AppLicensed = false }, "noLicense", "baseGameLocked", "No app license");
        CheckAccess(Game with { LoggedOn = false }, "ready", "ready", "Valid offline license");
        CheckAccess(
            Game with
            {
                FreeWeekend = true,
                AppLicensed = false,
            },
            "noLicense",
            "baseGameLocked",
            "A weekend flag alone does not grant access"
        );
    }

    [TestMethod]
    public void InvalidAccountCannotPlay()
    {
        foreach (var id in new[] { "", "0", "abc", "-1", "18446744073709551616" })
            CheckAccess(Game with { SteamId = id }, "invalidAccount", "baseGameLocked", $"SteamID '{id}'");
    }

    [TestMethod]
    public void BorrowedLicenseNeedsConfirmedOwnerAndSharing()
    {
        var borrowed = Game with { OwnLicense = false };
        CheckAccess(borrowed, "ownerMismatch", "baseGameLocked", "Sharing disabled");
        CheckAccess(borrowed with { FamilySharing = true }, "ready", "ready", "Family library");
        CheckAccess(Game with { OwnLicense = null }, "ownerMismatch", "baseGameLocked", "Unknown owner");
        CheckAccess(
            Game with
            {
                OwnLicense = null,
                FamilySharing = true,
            },
            "ownerMismatch",
            "baseGameLocked",
            "Unknown owner in family library"
        );
    }

    [TestMethod]
    public void TrialExpiresExactlyAtTheLimit()
    {
        CheckAccess(Game with { Trial = new(120, 119) }, "ready", "ready", "Last second");
        CheckAccess(Game with { Trial = new(120, 120) }, "trialExpired", "baseGameLocked", "Time reached");
        CheckAccess(Game with { Trial = new(120, 121) }, "trialExpired", "baseGameLocked", "Over time");
        CheckAccess(Game with { Trial = new(0, 0) }, "trialExpired", "baseGameLocked", "Zero duration");
    }

    [TestMethod]
    public void BonusCourseNeedsBothLicenseAndInstallation()
    {
        CheckAccess(Game with { DlcLicensed = false }, "ready", "notLicensed", "Installed only");
        CheckAccess(Game with { DlcInstalled = false }, "ready", "notInstalled", "Licensed only");
        CheckAccess(
            Game with
            {
                DlcInstalled = false,
                DlcLicensed = false,
            },
            "ready",
            "notLicensed",
            "Neither"
        );
        CheckAccess(Game with { DlcName = null, DlcCount = 0 }, "ready", "ready", "Metadata still loading");
    }
}
